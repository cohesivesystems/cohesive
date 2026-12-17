//! One worker per serving application. The database row lock is the
//! authority even across hosts. No ticket or progress lives in the task.
use super::{
    PostgresApplication, Result, database,
    infra::{BatchRate, BatchState, BatchStatus},
};
use crate::plan::{query::tables::BackfillSql, strict};
use sqlx::{AssertSqlSafe, Postgres, Transaction};
use std::{sync::Arc, time::Duration};

pub(super) const INSTALL: &str = include_str!("backfill.sql");

pub(super) enum Control {
    Inspect,
    Start(i32),
    Pause,
    Resume,
}

pub(super) struct Worker(tokio::task::JoinHandle<()>);
impl Drop for Worker {
    fn drop(&mut self) {
        self.0.abort();
    }
}

pub(super) fn rate(bytes: &[u8], max: u64) -> Option<i32> {
    let r: BatchRate = strict::request_object(bytes).ok()?;
    (1..=max)
        .contains(&r.rows_per_second)
        .then(|| i32::try_from(r.rows_per_second).ok())
        .flatten()
}

impl PostgresApplication {
    pub(super) fn backfill(&self) -> Option<&BackfillSql> {
        self.deployment.as_ref()?.backfill.as_ref()
    }

    // The writer must own persistent tables with the exact physical keys.
    // Neither an unlogged destination nor a partial unique index suffices.
    pub(super) async fn verify_backfill(&self, tx: &mut Transaction<'_, Postgres>) -> Result<()> {
        let Some(plan) = self.backfill() else {
            return Ok(());
        };
        for (schema, name, keys, columns) in plan
            .tables
            .iter()
            .map(|t| ("public", t.name.as_str(), t.keys.clone(), t.columns.clone()))
            .chain(std::iter::once((
                "cohesive",
                "backfills",
                vec!["batch".into()],
                vec![
                    ("batch".into(), "text"),
                    ("paused".into(), "bool"),
                    ("rate".into(), "int4"),
                    ("cursor".into(), "int4"),
                    ("due".into(), "timestamptz"),
                    ("imported".into(), "int8"),
                    ("total".into(), "int8"),
                ],
            )))
        {
            let actual: Vec<(String, String, bool)> = sqlx::query_as(
                "SELECT a.attname::text, t.typname::text, a.attnotnull
                 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                 JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                 JOIN pg_type t ON t.oid=a.atttypid AND t.typnamespace='pg_catalog'::regnamespace
                 WHERE n.nspname=$1 AND c.relname=$2 AND c.relkind='r' AND c.relpersistence='p'
                 AND EXISTS (SELECT FROM pg_index i WHERE i.indrelid=c.oid AND i.indisprimary
                    AND i.indimmediate AND i.indisvalid AND $3::text[]=ARRAY(
                       SELECT k.attname::text FROM unnest(i.indkey) WITH ORDINALITY AS x(num,pos)
                       JOIN pg_attribute k ON k.attrelid=c.oid AND k.attnum=x.num ORDER BY x.pos))",
            )
            .bind(schema)
            .bind(name)
            .bind(keys)
            .fetch_all(&mut **tx)
            .await
            .map_err(database)?;
            for (column, kind) in columns {
                if !actual.iter().any(|(n, k, required)| {
                    n == &column
                        && k == kind
                        && (*required || (schema == "cohesive" && n == "cursor"))
                }) {
                    return Err(format!(
                        "backfill requires logged {schema}.{name} with declared primary key and {column} ({kind})"
                    ));
                }
            }
        }
        Ok(())
    }

    pub(super) fn start_backfill(self: &Arc<Self>) {
        if self.backfill().is_none() {
            return;
        }
        self.backfill_worker.get_or_init(|| {
            let weak = Arc::downgrade(self);
            Worker(tokio::spawn(async move {
                while let Some(host) = weak.upgrade() {
                    let Some(plan) = host.backfill() else { break };
                    let result = sqlx::query(AssertSqlSafe(plan.advance.as_str()))
                        .execute(&host.pool)
                        .await;
                    drop(host);
                    // A failed or ambiguous commit is retried by rediscovering
                    // the durable cursor, never by retrying cached input.
                    let delay = match result {
                        Ok(done) if done.rows_affected() > 0 => 1,
                        Ok(_) => 10,
                        Err(err) => {
                            eprintln!("backfill retry: {}", database(err));
                            500
                        }
                    };
                    tokio::time::sleep(Duration::from_millis(delay)).await;
                }
            }))
        });
    }

    pub(super) async fn control(
        &self,
        plan: &BackfillSql,
        batch: &str,
        command: Control,
    ) -> Result<Option<BatchStatus>> {
        type Row = (String, bool, i64, i64, i32);
        // A pause waits behind any active claim. The status returned by
        // UPDATE includes that claim's progress even if it committed while waiting.
        let query = match command {
            Control::Inspect => sqlx::query_as::<_, Row>(
                "SELECT batch,paused,imported,total,rate FROM cohesive.backfills WHERE batch=$1",
            )
            .bind(batch),
            Control::Start(rate) => sqlx::query_as(AssertSqlSafe(plan.start.as_str()))
                .bind(batch)
                .bind(rate),
            Control::Pause | Control::Resume => sqlx::query_as(
                "UPDATE cohesive.backfills SET paused=$2 AND imported<total WHERE batch=$1
                 RETURNING batch,paused,imported,total,rate",
            )
            .bind(batch)
            .bind(matches!(command, Control::Pause)),
        };
        let row = query.fetch_optional(&self.pool).await.map_err(database)?;
        Ok(
            row.map(|(batch_id, paused, imported, total, rate)| BatchStatus {
                batch_id,
                rows_per_second: rate as u64,
                imported: imported as u64,
                total: total as u64,
                state: if imported == total {
                    BatchState::Completed
                } else if paused {
                    BatchState::Paused
                } else {
                    BatchState::Running
                },
            }),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_rate_request() {
        for bad in [
            r#"{"rowsPerSecond":0}"#,
            r#"{"rowsPerSecond":129}"#,
            r#"{"rowsPerSecond":1.0}"#,
            r#"{"rowsPerSecond":2,"bad":1}"#,
            r#"{"rowsPerSecond":1,"rowsPerSecond":2}"#,
            "[2]",
        ] {
            assert_eq!(rate(bad.as_bytes(), 128), None);
        }
        assert_eq!(rate(br#"{"rowsPerSecond":128}"#, 128), Some(128));
    }
}
