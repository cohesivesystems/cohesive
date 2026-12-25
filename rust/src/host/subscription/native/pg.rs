//! PostgreSQL 17 pgoutput v1 via the logical decoding SQL interface.
//! Peek one transaction. Never use a consuming read: a failed publication
//! must leave the same transaction available to the next worker.
mod decode;
use super::super::{PgConnection, connection, database, fingerprint};
use super::{ChangeFeedCursor, Json, MAX_ROWS, Result, RootedChange};
use crate::plan::runtime::SYNC_LIMIT;
use crate::{ChangeFeedReader, FeedSource as Feed, plan::rooted::cdc::providers::Pgoutput};
use futures_util::future::BoxFuture;
use sqlx::AssertSqlSafe;

// Avoid publishing progress for every unrelated WAL record while bounding
// idle retention on a healthy, regularly polled slot.
const IDLE_WAL_BYTES: i64 = 16 * 1024 * 1024;
const MAX_MESSAGE_BYTES: i32 = 64 * 1024;

struct Slot<'a> {
    db: PgConnection,
    slot: &'a str,
    publication: &'a str,
    scan: &'a str,
    relation: u32,
    columns: Vec<(&'a str, &'a str, u32)>,
    cursor: ChangeFeedCursor,
}

// A dedicated unfiltered publication prevents silently discarding a second
// relation in the same commit. Require an ordinary table and FULL identity.
const CONTRACT: &str = r#"
SELECT concat_ws('/', (pg_control_system()).system_identifier, s.datoid, p.oid, c.oid,
                 c.relfilenode, current_setting('server_encoding')),
       s.confirmed_flush_lsn::text, c.oid::bigint,
       array_agg(a.attname::text ORDER BY a.attnum),
       array_agg(a.atttypid::bigint ORDER BY a.attnum)
FROM pg_catalog.pg_replication_slots s
JOIN pg_catalog.pg_publication p ON p.pubname=$2
JOIN pg_catalog.pg_publication_rel r ON r.prpubid=p.oid
JOIN pg_catalog.pg_class c ON c.oid=r.prrelid
JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
WHERE s.slot_name=$1 AND s.database=current_database() AND s.plugin='pgoutput'
 AND NOT s.temporary AND NOT s.active AND NOT s.two_phase AND s.wal_status IN ('reserved','extended')
 AND s.confirmed_flush_lsn IS NOT NULL AND NOT pg_is_in_recovery()
 AND NOT p.puballtables AND p.pubinsert AND p.pubupdate AND p.pubdelete AND p.pubtruncate
 AND r.prattrs IS NULL AND r.prqual IS NULL
 AND NOT EXISTS(SELECT FROM pg_catalog.pg_publication_namespace WHERE pnpubid=p.oid)
 AND NOT EXISTS(SELECT FROM pg_catalog.pg_publication_rel WHERE prpubid=p.oid AND prrelid<>c.oid)
 AND c.relname=$3 AND c.relnamespace='public'::regnamespace AND c.relkind='r'
 AND c.relpersistence='p' AND c.relreplident='f' AND NOT c.relispartition AND NOT c.relrowsecurity
 AND NOT EXISTS(SELECT FROM pg_catalog.pg_inherits WHERE inhparent=c.oid)
 AND current_setting('server_encoding')='UTF8'
GROUP BY s.datoid, s.confirmed_flush_lsn, p.oid, c.oid
HAVING bool_and(a.attgenerated='' AND a.attnotnull)
"#;

type Catalog = (String, String, i64, Vec<String>, Vec<i64>);

impl<'a> Slot<'a> {
    async fn open(adapter: &'a Pgoutput, feed: &Feed, resource: &str) -> Result<Self> {
        let Pgoutput {
            publication,
            slot,
            scan,
            fields,
        } = adapter;
        let mut db = connection(resource).await?;
        let (scope, token, oid, names, types): Catalog = sqlx::query_as(CONTRACT)
            .bind(slot)
            .bind(publication)
            .bind(&feed.table)
            .fetch_optional(&mut db)
            .await
            .map_err(database)?
            .ok_or_else(|| {
                format!(
                    "{}: incompatible publication, table, identity or slot",
                    feed.input
                )
            })?;
        let mut columns = Vec::new();
        if fields.len() != names.len() {
            return Err("unexpected pgoutput column count".into());
        }
        for (name, ty) in names.iter().zip(&types) {
            let (logical, physical, _) = fields
                .iter()
                .find(|(_, column, kind)| {
                    column == name
                        && (i64::from(*kind) == *ty
                            || matches!((*kind, *ty), (20, 23) | (25, 1043)))
                })
                .ok_or_else(|| format!("{}: incompatible pgoutput column {name}", feed.input))?;
            columns.push((logical.as_str(), physical.as_str(), *ty as u32));
        }
        let scope =
            fingerprint(&serde_json::json!([scope, names, types, publication, slot]).to_string());
        Ok(Self {
            db,
            slot,
            publication,
            scan,
            relation: oid as u32,
            columns,
            cursor: ChangeFeedCursor { scope, token },
        })
    }

    // Confirm only an end LSN or idle watermark from the durable publication.
    // PostgreSQL can restore an earlier confirmed LSN after a crash.
    async fn confirm(&mut self, saved: &ChangeFeedCursor) -> Result<()> {
        if self.cursor.scope != saved.scope {
            return Err("pgoutput source changed".into());
        }
        if self.cursor.token == saved.token {
            return Ok(());
        }
        let end: Option<String> = sqlx::query_scalar(
            "SELECT end_lsn::text FROM pg_replication_slot_advance($1::text::name,$2::text::pg_lsn)
             WHERE $3::text::pg_lsn < $2::text::pg_lsn",
        )
        .bind(self.slot)
        .bind(&saved.token)
        .bind(&self.cursor.token)
        .fetch_optional(&mut self.db)
        .await
        .map_err(database)?;
        if end.as_deref() != Some(&saved.token) {
            return Err("pgoutput position mismatch".into());
        }
        self.cursor.token.clone_from(&saved.token);
        Ok(())
    }

    async fn peek(&mut self, feed: &Feed) -> Result<(Vec<RootedChange>, String)> {
        // Read the fence BEFORE peeking. Only an empty decode through at
        // least this point proves it safe to skip unrelated WAL. Feedback
        // for an idle fence is deferred until a subsequent poll reads the
        // committed position. A transaction in flight can still commit later.
        let watermark: Option<String> = sqlx::query_scalar(
            "SELECT lsn::text FROM pg_current_wal_flush_lsn() AS lsn
             WHERE lsn - $1::text::pg_lsn >= $2::bigint",
        )
        .bind(&self.cursor.token)
        .bind(IDLE_WAL_BYTES)
        .fetch_optional(&mut self.db)
        .await
        .map_err(database)?;
        // upto_nchanges is checked at commit boundaries. Fetch a sentinel
        // after the largest allowed BEGIN, RELATION, changes and COMMIT.
        let records: Vec<Option<Vec<u8>>> = sqlx::query_scalar(
            "SELECT CASE WHEN octet_length(data)<=$4 THEN data END
             FROM pg_logical_slot_peek_binary_changes($1::text::name,NULL,1,
              'proto_version','1','publication_names',$2::text) LIMIT $3",
        )
        .bind(self.slot)
        .bind(self.publication)
        .bind((SYNC_LIMIT + 4) as i64)
        .bind(MAX_MESSAGE_BYTES)
        .fetch_all(&mut self.db)
        .await
        .map_err(database)?;
        if records.is_empty() {
            return Ok((
                vec![],
                watermark.unwrap_or_else(|| self.cursor.token.clone()),
            ));
        }
        decode::transaction(&records, feed, self.relation, &self.columns)
    }
}

impl ChangeFeedReader for Pgoutput {
    fn baseline<'a>(
        &'a self,
        feed: &'a Feed,
        url: &'a str,
    ) -> BoxFuture<'a, Result<(Vec<Json>, ChangeFeedCursor)>> {
        Box::pin(async move {
            let mut slot = Slot::open(self, feed, url).await?;
            let rows: Vec<Json> = sqlx::query_scalar(AssertSqlSafe(slot.scan))
                .bind((MAX_ROWS + 1) as i64)
                .fetch_all(&mut slot.db)
                .await
                .map_err(database)?;
            if !slot.peek(feed).await?.0.is_empty() {
                return Err("pgoutput baseline requires a fresh slot under a writer fence".into());
            }
            Ok((rows, slot.cursor))
        })
    }

    fn next<'a>(
        &'a self,
        feed: &'a Feed,
        url: &'a str,
        cursor: &'a ChangeFeedCursor,
    ) -> BoxFuture<'a, Result<(Vec<RootedChange>, String)>> {
        Box::pin(async move {
            let mut slot = Slot::open(self, feed, url).await?;
            slot.confirm(cursor).await?;
            slot.peek(feed).await
        })
    }

    fn settle<'a>(
        &'a self,
        feed: &'a Feed,
        url: &'a str,
        cursor: &'a ChangeFeedCursor,
    ) -> BoxFuture<'a, Result<()>> {
        Box::pin(async move { Slot::open(self, feed, url).await?.confirm(cursor).await })
    }
}
