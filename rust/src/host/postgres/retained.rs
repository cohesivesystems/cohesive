//! An external producer owns the immutable log. Each subscription marks
//! observed source positions in its own transaction, including filtered facts.
//! No cursor assumes the sequence allocator also orders concurrent commits.
use super::{Binding, Json, PostgresApplication, Result, database, infra, json, qualification};
use crate::sql::Dialect;
use sqlx::{AssertSqlSafe, Postgres, Transaction};
use std::collections::{BTreeMap, BTreeSet};

type Tx<'a> = Transaction<'a, Postgres>;

#[derive(Clone)]
pub(super) struct Reader {
    statement: String,
    projection: Json,
    source: String,
}

#[derive(Clone)]
struct Inbox {
    binding: infra::SourceBinding<infra::PageInbox>,
    poll: String,
    drain: String,
}

/// Physical source contracts, unique by contributing catalog table.
/// Resolve all identifier quoting and subscription slots before serving.
#[derive(Clone, Default)]
pub(super) struct Plan {
    feeds: BTreeMap<String, infra::SourceBinding<infra::Outbox>>,
    readers: BTreeMap<usize, Reader>,
    inboxes: BTreeMap<String, Inbox>,
}

fn quoted(name: &str) -> Result<String> {
    Dialect::Postgres.ddl_name(name).map_err(|e| e.to_string())
}

impl Plan {
    pub(super) fn link(b: &Binding) -> Result<Self> {
        let mut plan = Self::default();
        let feeds = b.infrastructure.outboxes.as_deref();
        let inboxes = b
            .infrastructure
            .incremental_pages
            .as_ref()
            .and_then(|p| p.inboxes.as_deref());
        if feeds == Some(&[]) || inboxes == Some(&[]) {
            return Err("empty outbox or page inbox bindings".into());
        }
        if feeds.is_none() && inboxes.is_none() {
            return Ok(plan);
        }
        let tables = b.infrastructure.read_tables.as_deref().unwrap_or_default();
        let mut names: BTreeSet<_> = tables.iter().map(|t| &t.table).collect();
        for feed in feeds.unwrap_or_default() {
            let f = &feed.config;
            let table = tables
                .iter()
                .find(|t| t.subject == feed.subject)
                .ok_or("missing exact retained update subject")?;
            if !names.insert(&f.table)
                || plan
                    .feeds
                    .insert(table.table.clone(), feed.clone())
                    .is_some()
                || f.before == f.after
                || f.identity == f.before
                || f.identity == f.after
            {
                return Err(format!("{}: ambiguous retained update binding", f.table));
            }

            let mut used = false;
            for (slot, store) in b.streams().iter().enumerate() {
                if let infra::Stream::Updates(spec) = &store.view.stream
                    && spec.subject == feed.subject
                {
                    plan.readers.insert(
                        slot,
                        Reader {
                            statement: read_statement(f, b.destinations.contains_key(&slot))?,
                            projection: json!(spec),
                            source: store.view.stream.id().to_owned(),
                        },
                    );
                    used = true;
                }
            }
            if !used {
                return Err(format!("{}: unused outbox binding", f.table));
            }
        }
        // An inherited page subscriber can run without any stream subscription.
        for inbox in inboxes.unwrap_or_default() {
            let table = tables
                .iter()
                .find(|t| t.subject == inbox.subject)
                .ok_or("missing exact page inbox subject")?;
            if !names.insert(&inbox.config.table)
                || plan
                    .inboxes
                    .insert(table.table.clone(), Inbox::compile(inbox)?)
                    .is_some()
            {
                return Err(format!(
                    "{}: ambiguous page inbox binding",
                    inbox.config.table
                ));
            }
        }
        Ok(plan)
    }

    pub(super) fn has_inbox(&self, table: &str) -> bool {
        self.inboxes.contains_key(table)
    }

    pub(super) async fn verify(&self, tx: &mut Tx<'_>) -> Result<()> {
        for feed in self.feeds.values() {
            let f = &feed.config;
            qualification::verify_columns(
                tx,
                "public",
                &f.table,
                vec![f.identity.clone()],
                vec![
                    (f.identity.clone(), "int8", true),
                    (f.before.clone(), "jsonb", false),
                    (f.after.clone(), "jsonb", false),
                ],
            )
            .await?;
        }
        for inbox in self.inboxes.values() {
            inbox.verify(tx).await?;
        }
        Ok(())
    }
}

impl Binding {
    pub(super) fn pin_streams(&self, pin: &mut Json) {
        let mut updates = Vec::new();
        let mut events = Vec::new();
        let mut external = Vec::new();
        let mut seen = BTreeSet::new();
        for (slot, store) in self.streams().iter().enumerate() {
            if !seen.insert(store.view.stream.id()) {
                continue;
            }
            match &store.view.stream {
                infra::Stream::Updates(s) if self.retained.readers.contains_key(&slot) => {
                    external.push(s)
                }
                infra::Stream::Updates(s) => updates.push(s),
                // Complete changes are rejected during application admission.
                // Their pins belong to the maintenance graph.
                infra::Stream::Changes(_) => continue,
                infra::Stream::Published(event, producer) => {
                    events.push(json!({"target":event,"producer":producer}))
                }
            }
        }
        if !updates.is_empty() {
            pin["changeStreams"] = json!(updates);
        }
        if !events.is_empty() {
            pin["eventStreams"] = Json::Array(events);
        }
        if !external.is_empty() {
            pin["externalStreams"] = json!(external);
        }
        if !self.retained.feeds.is_empty() {
            pin["outboxes"] = json!(self.retained.feeds);
        }
        if !self.retained.inboxes.is_empty() {
            pin["pageInboxes"] = json!(
                self.retained
                    .inboxes
                    .iter()
                    .map(|(table, inbox)| (table, &inbox.binding))
                    .collect::<BTreeMap<_, _>>()
            );
        }
        if self.streams().iter().any(|s| s.view.subscription.is_some()) {
            pin["subscriptions"] = Json::Array(
                self.streams()
                    .iter()
                    .map(|s| json!({"source":s.view.stream.id(),"target":s.view.target()}))
                    .collect(),
            );
        }
    }
}

impl PostgresApplication {
    pub(super) fn retained_reader(&self, slot: usize) -> Option<&Reader> {
        self.deployment.as_ref()?.retained.readers.get(&slot)
    }

    /// The inherited subscriber owns its receipts. Drain its dirty keys into
    /// our durable epoch in the same transaction, before remote publication.
    pub(super) async fn poll_inboxes(&self) -> Result<()> {
        let Some(b) = &self.deployment else {
            return Ok(());
        };
        if b.retained.inboxes.is_empty() {
            return Ok(());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        if !self
            .acquire_consumer(&mut tx, super::changes::Consumer::Pages)
            .await?
        {
            return Ok(());
        }
        // Trusted warehouse routines resolve their own unqualified tables
        // in public. Never change the pooled session outside this transaction.
        sqlx::query("SET LOCAL search_path=pg_catalog,public,pg_temp")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        for inbox in b.retained.inboxes.values() {
            sqlx::query(AssertSqlSafe(inbox.poll.as_str()))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
            sqlx::query(AssertSqlSafe(inbox.drain.as_str()))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        tx.commit().await.map_err(database)
    }
}

impl Inbox {
    async fn verify(&self, tx: &mut Tx<'_>) -> Result<()> {
        let p = &self.binding.config;
        qualification::verify_table(
            tx,
            "public",
            &p.table,
            vec![p.key.clone()],
            vec![(p.key.clone(), "text")],
        )
        .await?;
        // Taking work deletes queue rows. Reject a wider data table
        // even when it happens to have the expected text key.
        let queue: bool = sqlx::query_scalar(
            "SELECT count(*)=1 FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid
                    WHERE c.relnamespace='public'::regnamespace AND c.relname=$1
                    AND a.attnum>0 AND NOT a.attisdropped",
        )
        .bind(&p.table)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        if !queue {
            return Err(format!(
                "{}: expected dedicated single-key page queue",
                p.table
            ));
        }
        // Only a preinstalled, unambiguous, invoker-rights function.
        let valid: bool = sqlx::query_scalar(
            "SELECT count(*)=1 AND bool_and(prokind='f' AND pronargs=0 AND NOT prosecdef
                         AND prorettype='void'::regtype AND NOT proretset AND provolatile='v'
                         AND has_function_privilege(oid,'EXECUTE'))
                     FROM pg_proc WHERE pronamespace='public'::regnamespace AND proname=$1",
        )
        .bind(&p.poll)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        if !valid {
            return Err(format!("{}: invalid page inbox function", p.poll));
        }
        Ok(())
    }

    fn compile(binding: &infra::SourceBinding<infra::PageInbox>) -> Result<Self> {
        let p = &binding.config;
        let poll = quoted(&p.poll)?;
        let table = quoted(&p.table)?;
        let key = quoted(&p.key)?;
        Ok(Self{
            binding: binding.clone(),
            poll:format!("SELECT public.{poll}()"),
            drain:format!("WITH batch AS (
                DELETE FROM public.{table} WHERE {key} IN
                    (SELECT {key} FROM public.{table} ORDER BY {key} LIMIT 64)
                RETURNING {key} AS page
              ), changed AS (
                UPDATE cohesive.page_epoch SET epoch=epoch+1 WHERE EXISTS(SELECT FROM batch)
                RETURNING epoch
              ) UPDATE cohesive.page_keys SET dirty=changed.epoch FROM changed,batch WHERE key=batch.page")
        })
    }
}

// Only admitted, dialect-quoted identifiers enter SQL. The projection and
// both identities are data parameters. Keep one payload per occurrence.
// A changed payload for an existing ID violates the immutable feed contract.
fn read_statement(f: &infra::Outbox, flow: bool) -> Result<String> {
    let ledger = if flow {
        "stream_pending"
    } else {
        "stream_receipts"
    };
    let table = quoted(&f.table)?;
    let id = quoted(&f.identity)?;
    let prior = quoted(&f.before)?;
    let current = quoted(&f.after)?;
    Ok(format!(
        "WITH batch AS MATERIALIZED (
         SELECT e.{id} AS id,e.{prior} AS old_image,e.{current} AS new_image
         FROM public.{table} e WHERE NOT EXISTS
           (SELECT FROM cohesive.stream_seen r WHERE r.subscriber=$1 AND r.id=e.{id})
         ORDER BY e.{id} LIMIT $2
       ), seen AS (
         INSERT INTO cohesive.stream_seen(subscriber,id) SELECT $1,id FROM batch RETURNING id
       ), facts AS MATERIALIZED (
         SELECT id,cohesive.project_update($3,old_image,new_image) AS payload FROM batch
       ), retained AS (
         INSERT INTO cohesive.stream_events AS existing(stream,id,payload) OVERRIDING SYSTEM VALUE
         SELECT $4,id,payload FROM facts WHERE payload IS NOT NULL ORDER BY id
         ON CONFLICT(stream,id) DO UPDATE SET payload=
            CASE WHEN existing.payload=excluded.payload THEN existing.payload END
         RETURNING stream,id
       ), delivered AS (
         INSERT INTO cohesive.{ledger}(stream,id,subscriber)
         SELECT stream,id,$1 FROM retained ON CONFLICT DO NOTHING
       ) SELECT count(*) FROM seen"
    ))
}

impl Reader {
    pub(super) async fn deliver(
        &self,
        tx: &mut Tx<'_>,
        subscriber: &str,
        limit: i64,
    ) -> Result<i64> {
        sqlx::query_scalar(AssertSqlSafe(self.statement.as_str()))
            .bind(subscriber)
            .bind(limit)
            .bind(&self.projection)
            .bind(&self.source)
            .fetch_one(&mut **tx)
            .await
            .map_err(database)
    }
}
