//! Updates and transition publications share one retained occurrence store.
//! A control row per consumer isolates page and stream pause barriers.
use super::{Application, Binding, Json, PostgresApplication, Result, Worker, database, infra};
use crate::host::execution::{self, Computation};
use crate::plan::{application::overlaps, query::tables::stored_text, valid_id};
use infra::{Freshness, Maintenance, Stream, StreamStore};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::Arc,
    time::Duration,
};

/// Command ID → subscribed event ID → exact revision, resolved at admission.
pub(super) type Subscriptions = BTreeMap<String, BTreeMap<String, u64>>;

/// Per-worker pacing only. A restart resets the timers, never pending work.
/// Ordinary materialized collections keep their original polling behavior.
#[derive(Default)]
struct Schedule {
    consecutive: u64,
    retry_ms: u64,
}

impl Schedule {
    /// None continues immediately, zero yields, a positive delay sleeps.
    fn after(
        &mut self,
        policy: Option<&infra::FlowExecution>,
        result: Result<bool>,
    ) -> Option<Duration> {
        let Some(policy) = policy else {
            return (!matches!(result, Ok(true))).then_some(Duration::from_millis(100));
        };
        if result.is_err() {
            self.consecutive = 0;
            self.retry_ms = if self.retry_ms == 0 {
                policy.retry_ms
            } else {
                (self.retry_ms * 2).min(policy.max_retry_ms)
            };
            return Some(Duration::from_millis(self.retry_ms));
        }
        self.retry_ms = 0;
        if matches!(result, Ok(false)) {
            self.consecutive = 0;
            return Some(Duration::from_millis(policy.idle_ms));
        }
        self.consecutive += 1;
        if self.consecutive < policy.batch_size {
            return None;
        }
        self.consecutive = 0;
        Some(Duration::ZERO)
    }
}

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
            Stream::Changes(_) => {
                return Err(format!(
                    "{id}: complete changes require a maintenance subscription"
                ));
            }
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

    pub(super) fn consumer_name(&self, consumer: Consumer) -> String {
        match consumer {
            Consumer::Pages => "pages".into(),
            Consumer::Stream(slot) => format!("stream:{}", self.subscriber_id(slot)),
        }
    }

    /// Stream delivery holds the row until commit. Page admission hands
    /// off to a session lock before the first remote operation.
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
                    let execution = self
                        .deployment
                        .as_ref()
                        .and_then(|b| b.destinations.get(&slot))
                        .map(|flow| flow.execution.clone());
                    Worker(tokio::spawn(async move {
                        let mut schedule = Schedule::default();
                        while let Some(host) = weak.upgrade() {
                            let result = host.deliver(slot).await;
                            if let Err(reason) = &result {
                                eprintln!("stream {} retry: {reason}", host.subscriber_id(slot));
                            }
                            drop(host);
                            // No lock, connection or strong host reference crosses a wait.
                            match schedule.after(execution.as_ref(), result) {
                                Some(delay) if delay.is_zero() => tokio::task::yield_now().await,
                                Some(delay) => tokio::time::sleep(delay).await,
                                None => (),
                            }
                        }
                    }))
                })
                .collect()
        });
    }

    /// Commit membership with dequeue. Replays can insert zero receipts
    /// even for a full batch, so count dequeues when deciding whether to poll.
    pub(super) async fn deliver(&self, slot: usize) -> Result<bool> {
        let (_, more) = execution::execute(&self.pool, &StreamDelivery { app: self, slot }).await?;
        Ok(more.unwrap_or(false))
    }
}

struct StreamDelivery<'a> {
    app: &'a PostgresApplication,
    slot: usize,
}

impl Computation<sqlx::PgPool> for StreamDelivery<'_> {
    type Output = bool;

    async fn compute(
        &self,
        _: &mut (),
        tx: &mut sqlx::Transaction<'static, sqlx::Postgres>,
    ) -> Result<Option<bool>> {
        let Self { app, slot } = *self;
        const BATCH: i64 = 64;
        if !app.acquire_consumer(tx, Consumer::Stream(slot)).await? {
            return Ok(None);
        }
        if let Some(flow) = app
            .deployment
            .as_ref()
            .and_then(|b| b.destinations.get(&slot))
        {
            // Drain a captured page before polling again. A held target
            // cannot cause unbounded read-ahead on the external log.
            let mut more = app.deliver_flow(tx, slot, flow).await?;
            if !more && let Some(reader) = app.retained_reader(slot) {
                more = reader
                    .deliver(
                        tx,
                        app.subscriber_id(slot),
                        flow.execution.batch_size as i64,
                    )
                    .await?
                    > 0;
            }
            return Ok(Some(more));
        }
        let delivered = if let Some(reader) = app.retained_reader(slot) {
            reader.deliver(tx, app.subscriber_id(slot), BATCH).await?
        } else {
            sqlx::query_scalar::<_, i64>(
                "WITH batch AS (
                   DELETE FROM cohesive.stream_pending WHERE subscriber=$1 AND id IN
                      (SELECT id FROM cohesive.stream_pending WHERE subscriber=$1 ORDER BY id LIMIT $2)
                   RETURNING stream,id,subscriber
                 ), receipts AS (
                   INSERT INTO cohesive.stream_receipts(stream,id,subscriber)
                   SELECT stream,id,subscriber FROM batch ON CONFLICT DO NOTHING
                 ) SELECT count(*) FROM batch",
            )
            .bind(app.subscriber_id(slot))
            .bind(BATCH)
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?
        };
        Ok(Some(delivered == BATCH))
    }
}

// One statement keeps a consistent snapshot even if an earlier occurrence
// commits while the caller reads. A sequence number cannot be a commit cursor.
// Pull only on HTTP demand, buffering one chunk plus the largest event.
pub(super) async fn read_receipts(
    pool: &sqlx::PgPool,
    subscriber: &str,
) -> Result<axum::body::Body> {
    use axum::body::Body;
    use futures_util::{StreamExt, TryStreamExt, stream};
    use sqlx::{Executor, Row};

    const CHUNK: usize = 64 * 1024;
    let rows = pool.fetch(
        sqlx::query(
            "SELECT (payload || jsonb_build_object('id',id::text))::text
             FROM cohesive.stream_receipts JOIN cohesive.stream_events USING(stream,id)
             WHERE subscriber=$1 ORDER BY id",
        )
        .bind(subscriber.to_owned()),
    );

    // The first chunk covers most snapshots. Read it before returning headers
    // so a query failure still maps to the usual repository error.
    let chunks = stream::try_unfold(Some((rows, true)), |state| async move {
        let Some((mut rows, first)) = state else {
            return Ok(None);
        };
        let mut bytes = Vec::new();
        if first {
            bytes.push(b'[');
        }
        while bytes.len() < CHUNK {
            let Some(row) = rows.try_next().await? else {
                bytes.push(b']');
                return Ok::<_, sqlx::Error>(Some((bytes, None)));
            };
            if !first || bytes.len() > 1 {
                bytes.push(b',');
            }
            bytes.extend_from_slice(row.try_get::<&str, _>(0)?.as_bytes());
        }
        Ok(Some((bytes, Some((rows, false)))))
    });
    let mut chunks = Box::pin(chunks);
    let first = chunks
        .try_next()
        .await
        .map_err(database)?
        .expect("at least []");
    if first.len() < CHUNK {
        return Ok(Body::from(first));
    }
    // A late failure aborts the body without a closing bracket. Clients
    // must not interpret a partial array as complete membership.
    let tail = chunks.map_err(|error| {
        eprintln!("stream snapshot interrupted: {}", database(error));
        std::io::Error::other("stream snapshot interrupted")
    });
    Ok(Body::from_stream(
        stream::once(async { Ok(first) }).chain(tail),
    ))
}

impl PostgresApplication {
    pub(super) async fn consumer_control(&self, op: Control) -> Result<axum::body::Body> {
        match op {
            Control::Read(slot) => {
                return read_receipts(&self.pool, self.subscriber_id(slot)).await;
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
                let mut tx = match c {
                    Consumer::Pages => super::cutover::begin_control(&self.pool).await?,
                    Consumer::Stream(_) => self.pool.begin().await.map_err(database)?,
                };
                sqlx::query("UPDATE cohesive.consumer_control SET paused=$2 WHERE consumer=$1 RETURNING consumer")
                    .bind(self.consumer_name(c)).bind(matches!(op, Control::Pause(_)))
                    .fetch_one(&mut *tx).await.map_err(database)?;
                tx.commit().await.map_err(database)?;
            }
        }
        Ok(axum::body::Body::from("null"))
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
        if self.deployment.as_ref().is_some_and(|b| b.uses_windows()) {
            super::qualification::verify_table(
                tx,
                "cohesive",
                "consumer_control",
                vec!["consumer".into()],
                vec![("watermark_ms".into(), "int8")],
            )
            .await?;
        }
        if self.deployment.as_ref().is_some_and(|b| b.uses_scan()) {
            super::qualification::verify_table(
                tx,
                "cohesive",
                "flow_cells",
                vec!["subscriber".into(), "cell".into()],
                vec![
                    ("subscriber".into(), "text"),
                    ("cell".into(), "text"),
                    ("checkpoint".into(), "jsonb"),
                ],
            )
            .await?;
            let protected: bool = sqlx::query_scalar(
                "SELECT EXISTS (SELECT FROM pg_constraint c
                 WHERE c.conrelid='cohesive.stream_receipts'::regclass
                   AND c.confrelid='cohesive.flow_cells'::regclass AND c.contype='f'
                   AND c.conname='retained_scan_cell' AND c.convalidated
                   AND c.confdeltype='a' AND c.confupdtype='a'
                   AND ARRAY(SELECT a.attname::text FROM unnest(c.conkey) WITH ORDINALITY k(n,i)
                     JOIN pg_attribute a ON a.attrelid=c.conrelid AND a.attnum=k.n ORDER BY k.i)
                     = ARRAY['subscriber','scan_cell']
                   AND ARRAY(SELECT a.attname::text FROM unnest(c.confkey) WITH ORDINALITY k(n,i)
                     JOIN pg_attribute a ON a.attrelid=c.confrelid AND a.attnum=k.n ORDER BY k.i)
                     = ARRAY['subscriber','cell'])",
            )
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
            if !protected {
                return Err("missing retained scan checkpoint constraint".into());
            }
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

#[test]
fn subscriber_pacing_resets_and_caps_retries() {
    let policy = infra::FlowExecution {
        batch_size: 2,
        idle_ms: 90,
        retry_ms: 10,
        max_retry_ms: 25,
    };
    let mut schedule = Schedule::default();
    let mut next = |result| {
        schedule
            .after(Some(&policy), result)
            .map(|duration| duration.as_millis())
    };
    assert_eq!(next(Ok(true)), None);
    assert_eq!(next(Ok(true)), Some(0));
    for delay in [10, 20, 25, 25] {
        assert_eq!(next(Err("held".into())), Some(delay));
    }
    assert_eq!(next(Ok(false)), Some(90));
    assert_eq!(next(Err("held".into())), Some(10));
    assert_eq!(next(Ok(true)), None);
    assert_eq!(next(Err("held".into())), Some(10));
}
