//! Updates and transition publications share one retained occurrence store.
//! A control row per consumer isolates page and stream pause barriers.
use super::{Application, Binding, Json, PostgresApplication, Result, Worker, database, infra};
use crate::plan::{application::overlaps, query::tables::stored_text, valid_id};
use infra::{Freshness, Maintenance, Stream, StreamStore};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::Arc,
    time::Duration,
};

/// Command ID → subscribed event ID → exact revision, resolved at admission.
pub(super) type Subscriptions = BTreeMap<String, BTreeMap<String, u64>>;

#[derive(Clone, Copy)]
pub(super) enum Consumer {
    Pages,
    Stream(usize),
}

#[derive(Clone, Copy)]
pub(super) enum Control {
    Read(usize),
    Replay(usize),
    Pause(Consumer),
    Resume(Consumer),
}

impl Binding {
    pub(super) fn streams(&self) -> &[StreamStore] {
        &self.stores
    }
}

/// Bind each collection to the exact store. Controls and public GETs share
/// route admission with publication, imports and ordinary application APIs.
pub(super) fn link(app: &Application, b: &mut Binding) -> Result<()> {
    use Control::*;
    let i = &b.infrastructure;
    let mut routes = BTreeMap::new();
    let mut add = |path: String, op| -> Result<()> {
        if !path
            .strip_prefix('/')
            .is_some_and(|s| s.split('/').all(valid_id))
            || i.page_publication
                .as_ref()
                .is_some_and(|p| path == p.control)
            || app.routes.iter().any(|r| overlaps(&r.path, &path, true))
            || b.backfill
                .as_ref()
                .is_some_and(|job| job.paths.iter().any(|r| overlaps(r, &path, true)))
            || routes.insert(path, op).is_some()
        {
            return Err("invalid or overlapping consumer route".into());
        }
        Ok(())
    };
    if let Some(policy) = &i.incremental_pages {
        if i.page_publication.is_none() {
            return Err("incremental refresh requires page publication".into());
        }
        if let Some(path) = &policy.control {
            add(format!("{path}/pause"), Pause(Consumer::Pages))?;
            add(format!("{path}/resume"), Resume(Consumer::Pages))?;
        }
    }
    if i.stream_stores.as_ref().is_some_and(Vec::is_empty)
        || !b.streams().is_empty()
            && (i.resources.len() != 1 || b.primary.durability != infra::Durability::Synchronous)
    {
        return Err("expected nonempty streams on one synchronous coordinator".into());
    }
    let mut ids = BTreeSet::new();
    let mut sources = BTreeMap::new();
    let mut outbox = Subscriptions::new();
    for (slot, store) in b.streams().iter().enumerate() {
        let s = &store.view.stream;
        let id = s.id();
        if !s.valid_target()
            || id.contains('\0')
            || !store.view.valid_subscription()
            || !ids.insert(store.view.subscriber())
            || sources.insert(id, s).is_some_and(|other| other != s)
            || store.view.maintenance != Maintenance::Asynchronous(Freshness::Eventual)
        {
            return Err(format!("{id}: invalid stream identity or delivery policy"));
        }
        match s {
            Stream::Published(event, producer) => {
                let mut publishers = app.publishers(event, producer.as_ref()).peekable();
                if publishers.peek().is_none() {
                    return Err(format!(
                        "{id}: no matching named event contract and producer"
                    ));
                }
                for (op, revision) in publishers {
                    outbox
                        .entry(op.to_owned())
                        .or_default()
                        .insert(id.to_owned(), revision);
                }
            }
            Stream::Updates(s) => {
                if !i
                    .read_tables
                    .iter()
                    .flatten()
                    .any(|t| t.subject == s.subject)
                {
                    return Err(format!("{id}: invalid change source"));
                }
                let stored = |field: &str| {
                    app.queries()
                        .any(|(_, q)| stored_text(q, &s.subject, field))
                };
                let mut labels = BTreeSet::from(["id"]);
                if !stored(&s.changed)
                    || s.columns.is_empty()
                    || s.columns.iter().any(|c| {
                        !valid_id(&c.label) || !labels.insert(&c.label) || !stored(&c.field)
                    })
                {
                    return Err(format!(
                        "{id}: invalid update selector or occurrence projection"
                    ));
                }
            }
        }
        if let Some(path) = &store.control {
            add(format!("{path}/pause"), Pause(Consumer::Stream(slot)))?;
            add(format!("{path}/resume"), Resume(Consumer::Stream(slot)))?;
            add(format!("{path}/replay"), Replay(slot))?;
        }
    }
    let mut names = BTreeSet::new();
    for get in b.stream_gets.iter().flatten() {
        if !valid_id(&get.name)
            || !names.insert(&get.name)
            || app.routes.iter().any(|r| r.name == get.name)
        {
            return Err("invalid or duplicate stream GET".into());
        }
        let slot = b
            .streams()
            .iter()
            .position(|s| s.view.target() == &get.target)
            .ok_or("missing exact stream store")?;
        if b.destinations.contains_key(&slot) {
            return Err("private flow cannot back a stream GET".into());
        }
        add(get.path.clone(), Read(slot))?;
    }
    b.outbox = outbox;
    b.controls = routes;
    Ok(())
}

impl PostgresApplication {
    fn streams(&self) -> &[StreamStore] {
        self.deployment.as_ref().map_or(&[], Binding::streams)
    }

    /// The receipt insert has won its fence. Attach all subscribed emission
    /// positions in one statement on that same transaction. A losing writer or
    /// replay never enters here. Any outbox failure aborts the whole write.
    pub(super) async fn append_events(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
        req: &super::Request<'_>,
        decision: &Json,
    ) -> Result<()> {
        let Some(routes) = self
            .deployment
            .as_ref()
            .and_then(|b| b.outbox.get(req.operation))
        else {
            return Ok(());
        };
        if decision["applied"] != true {
            return Ok(());
        }
        sqlx::query(
            "WITH emitted AS (
               INSERT INTO cohesive.stream_events(stream,payload,instance,step,ordinal)
               SELECT fact->>'type',fact,$1,$2,pos
               FROM jsonb_array_elements($3::jsonb) WITH ORDINALITY AS e(fact,pos)
               WHERE $4::jsonb->(fact->>'type') = fact->'revision'
               ORDER BY pos RETURNING stream,id
             ) INSERT INTO cohesive.stream_pending(stream,id,subscriber)
                SELECT stream,id,subscriber FROM emitted,cohesive.subscribers(stream) subscriber",
        )
        .bind(req.occurrence.instance)
        .bind(req.occurrence.step)
        .bind(&decision["emissions"])
        .bind(sqlx::types::Json(routes))
        .execute(&mut **tx)
        .await
        .map_err(database)?;
        Ok(())
    }

    fn subscriber_id(&self, slot: usize) -> &str {
        self.streams()[slot].view.subscriber()
    }

    fn consumer_name(&self, consumer: Consumer) -> String {
        match consumer {
            Consumer::Pages => "pages".into(),
            Consumer::Stream(slot) => format!("stream:{}", self.subscriber_id(slot)),
        }
    }

    /// Hold until commit, including any remote acknowledgements.
    pub(super) async fn acquire_consumer(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
        consumer: Consumer,
    ) -> Result<bool> {
        sqlx::query_scalar(
            "SELECT NOT paused FROM cohesive.consumer_control WHERE consumer=$1 FOR UPDATE",
        )
        .bind(self.consumer_name(consumer))
        .fetch_one(&mut **tx)
        .await
        .map_err(database)
    }

    pub(super) fn start_streams(self: &Arc<Self>) {
        self.stream_workers.get_or_init(|| {
            (0..self.streams().len())
                .map(|slot| {
                    let weak = Arc::downgrade(self);
                    Worker(tokio::spawn(async move {
                        while let Some(host) = weak.upgrade() {
                            match host.deliver(slot).await {
                                Ok(true) => continue,
                                Ok(false) => (),
                                Err(reason) => {
                                    eprintln!("stream {} retry: {reason}", host.subscriber_id(slot))
                                }
                            }
                            drop(host);
                            tokio::time::sleep(Duration::from_millis(100)).await;
                        }
                    }))
                })
                .collect()
        });
    }

    /// Commit membership with dequeue. Replays can insert zero receipts
    /// even for a full batch, so count dequeues when deciding whether to poll.
    pub(super) async fn deliver(&self, slot: usize) -> Result<bool> {
        const BATCH: i64 = 64;
        let mut tx = self.pool.begin().await.map_err(database)?;
        if !self
            .acquire_consumer(&mut tx, Consumer::Stream(slot))
            .await?
        {
            return Ok(false);
        }
        if let Some(flow) = self
            .deployment
            .as_ref()
            .and_then(|b| b.destinations.get(&slot))
        {
            // Drain a captured page before polling again. A held target
            // cannot cause unbounded read-ahead on the external log.
            let mut more = self.deliver_flow(&mut tx, slot, flow).await?;
            if !more && let Some(reader) = self.retained_reader(slot) {
                more = reader
                    .deliver(&mut tx, self.subscriber_id(slot), BATCH)
                    .await?
                    > 0;
            }
            tx.commit().await.map_err(database)?;
            return Ok(more);
        }
        let delivered = if let Some(reader) = self.retained_reader(slot) {
            reader
                .deliver(&mut tx, self.subscriber_id(slot), BATCH)
                .await?
        } else {
            sqlx::query_scalar::<_,i64>(
            "WITH batch AS (
               DELETE FROM cohesive.stream_pending WHERE subscriber=$1 AND id IN
                  (SELECT id FROM cohesive.stream_pending WHERE subscriber=$1 ORDER BY id LIMIT $2)
               RETURNING stream,id,subscriber
             ), receipts AS (
               INSERT INTO cohesive.stream_receipts(stream,id,subscriber) SELECT stream,id,subscriber FROM batch ON CONFLICT DO NOTHING
             ) SELECT count(*) FROM batch"
        )
        .bind(self.subscriber_id(slot))
        .bind(BATCH)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?
        };
        tx.commit().await.map_err(database)?;
        Ok(delivered == BATCH)
    }

    pub(super) async fn consumer_control(&self, op: Control) -> Result<Json> {
        match op {
            Control::Read(slot) => {
                let rows = sqlx::query_scalar(
                    "SELECT payload || jsonb_build_object('id',id::text) FROM cohesive.stream_events
                     JOIN cohesive.stream_receipts USING(stream,id) WHERE subscriber=$1 ORDER BY id"
                )
                .bind(self.subscriber_id(slot))
                .fetch_all(&self.pool)
                .await
                .map_err(database)?;
                return Ok(Json::Array(rows));
            }
            Control::Replay(slot) => {
                let mut tx = self.pool.begin().await.map_err(database)?;
                // Serialize replay with delivery even when paused. Previously
                // visible membership remains readable during the entire replay.
                self.acquire_consumer(&mut tx, Consumer::Stream(slot))
                    .await?;
                if self.retained_reader(slot).is_some() {
                    sqlx::query("DELETE FROM cohesive.stream_seen WHERE subscriber=$1")
                        .bind(self.subscriber_id(slot))
                        .execute(&mut *tx)
                        .await
                        .map_err(database)?;
                } else {
                    sqlx::query(
                        "INSERT INTO cohesive.stream_pending(stream,id,subscriber)
                        SELECT stream,id,$1 FROM cohesive.stream_events
                        WHERE stream=$2 ORDER BY id ON CONFLICT DO NOTHING",
                    )
                    .bind(self.subscriber_id(slot))
                    .bind(self.streams()[slot].view.stream.id())
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
                }
                tx.commit().await.map_err(database)?;
            }
            Control::Pause(c) | Control::Resume(c) => {
                sqlx::query("UPDATE cohesive.consumer_control SET paused=$2 WHERE consumer=$1 RETURNING consumer")
                    .bind(self.consumer_name(c)).bind(matches!(op, Control::Pause(_)))
                    .fetch_one(&self.pool).await.map_err(database)?;
            }
        }
        Ok(Json::Null)
    }

    /// Check logged storage and consumer controls before opening the listener.
    /// Update sources additionally require the exact table and pinned selectors.
    pub(super) async fn verify_streams(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    ) -> Result<()> {
        if let Some(binding) = &self.deployment {
            binding.retained.verify(tx).await?;
        }
        if self.streams().is_empty() {
            return Ok(());
        }
        let consumers: Vec<_> = (0..self.streams().len())
            .map(|i| self.consumer_name(Consumer::Stream(i)))
            .collect();
        let retained: bool = sqlx::query_scalar(
            "SELECT (SELECT count(*) FROM cohesive.consumer_control WHERE consumer=ANY($1))
                    = cardinality($1) AND count(*)=8
             FROM pg_class WHERE relnamespace='cohesive'::regnamespace AND relkind='r'
             AND relpersistence='p' AND relname IN ('deployment','entities','receipts',
                 'consumer_control','stream_events','stream_pending','stream_receipts','stream_seen')",
        )
        .bind(&consumers)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        if !retained {
            return Err("missing stream control or unlogged occurrence storage".into());
        }
        if self
            .deployment
            .as_ref()
            .is_some_and(|b| !b.flows.is_empty())
        {
            super::qualification::verify_columns(
                tx,
                "cohesive",
                "stream_events",
                vec!["stream".into(), "id".into()],
                vec![("captured_us".into(), "int8", true)],
            )
            .await?;
            super::qualification::verify_columns(
                tx,
                "cohesive",
                "stream_receipts",
                vec!["subscriber".into(), "id".into()],
                vec![
                    ("flow_input".into(), "jsonb", false),
                    ("flow_result".into(), "jsonb", false),
                ],
            )
            .await?;
        }
        for table in ["stream_seen", "stream_pending", "stream_receipts"] {
            super::qualification::verify_table(
                tx,
                "cohesive",
                table,
                vec!["subscriber".into(), "id".into()],
                vec![("subscriber".into(), "text"), ("id".into(), "int8")],
            )
            .await?;
        }
        let updates = self
            .streams()
            .iter()
            .enumerate()
            .filter(|(slot, s)| {
                matches!(s.view.stream, Stream::Updates(_)) && self.retained_reader(*slot).is_none()
            })
            .map(|(_, s)| s.view.stream.id())
            .collect::<BTreeSet<_>>()
            .len();
        if updates == 0 {
            return Ok(());
        }
        let valid: bool = sqlx::query_scalar(
            "SELECT count(*)=$1 FROM cohesive.deployment d,
             jsonb_array_elements(d.pin->'changeStreams') WITH ORDINALITY AS stream(spec,n),
             jsonb_array_elements(d.pin->'readTables') AS src,
             pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
             JOIN pg_namespace ns ON ns.oid=c.relnamespace
             WHERE src->'subject'=spec->'subject' AND ns.nspname='public' AND c.relname=src->>'table'
             AND c.relkind='r' AND c.relpersistence='p' AND t.tgenabled IN ('O','A')
             AND t.tgname='cohesive_stream_'||n AND t.tgtype=17 AND t.tgqual IS NULL
             AND t.tgfoid='cohesive.capture_update()'::regprocedure
             AND t.tgargs=convert_to(spec::text,'UTF8')||decode('00','hex')"
        )
        .bind(updates as i64)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        if !valid {
            return Err("missing or altered change capture".into());
        }
        Ok(())
    }
}
