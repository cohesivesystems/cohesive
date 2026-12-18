//! Durable coalescing of changed identities on the source coordinator.
//! The original pending time is a conservative lower bound on commit time.
//! Repeated writes cannot extend the window for serving an old result.
use super::{Maintenance, Policy, PostgresApplication, Result, database, literal};
use crate::host::postgres::Worker;
use sqlx::{AssertSqlSafe, PgPool};
use std::{sync::Arc, time::Duration};

pub(super) const INSTALL: &str = "
 CREATE TABLE cohesive.publication_work(
   target text COLLATE \"C\" NOT NULL, key text COLLATE \"C\" NOT NULL,
   pending_since timestamptz NOT NULL, PRIMARY KEY(target,key));
 CREATE INDEX publication_oldest ON cohesive.publication_work(target,pending_since,key);";

pub(super) fn capture(target: &str, image: &str) -> String {
    format!("INSERT INTO cohesive.publication_work AS pending VALUES ({}, {image}.key, clock_timestamp())
             ON CONFLICT (target,key) DO UPDATE SET pending_since=LEAST(pending.pending_since,excluded.pending_since)",
             literal(target))
}

/// Commands use the same scoped source and conditional upsert as resync.
pub(super) struct Batch {
    pub(super) target: String,
    pub(super) upsert: String,
    pub(super) remove: String,
}

impl Batch {
    async fn advance(&self, pool: &PgPool) -> Result<bool> {
        let mut tx = pool.begin().await.map_err(database)?;
        // Delete as a transactional claim. Other workers skip locked keys.
        // Concurrent writers must re-enqueue after commit or restore the
        // earliest time on rollback. Never advance a cursor past a slow writer.
        let keys: Vec<String> = sqlx::query_scalar(
            "DELETE FROM cohesive.publication_work WHERE target=$1 AND key IN (
                SELECT key FROM cohesive.publication_work WHERE target=$1
                ORDER BY pending_since,key LIMIT 64 FOR UPDATE SKIP LOCKED
             ) RETURNING key",
        )
        .bind(&self.target)
        .fetch_all(&mut *tx)
        .await
        .map_err(database)?;
        if !keys.is_empty() {
            for statement in [&self.upsert, &self.remove] {
                sqlx::query(AssertSqlSafe(statement.as_str()))
                    .bind(&keys)
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
            }
        }
        tx.commit().await.map_err(database)?;
        Ok(!keys.is_empty())
    }
}

impl PostgresApplication {
    /// Poll only while the serving host is alive. Each target has an
    /// independent transaction. An error leaves its work durable for retry.
    pub(in crate::host::postgres) fn start_publication(self: &Arc<Self>) -> Result<()> {
        if self.publication_worker.get().is_some()
            || !self
                .stores()
                .iter()
                .any(|s| matches!(s.maintenance, Policy::Asynchronous(_)))
        {
            return Ok(());
        }
        let batches = Maintenance::prepare(self.stores(), self.partition())?.batches;
        self.publication_worker.get_or_init(|| {
            let pool = self.pool.clone();
            Worker(tokio::spawn(async move {
                loop {
                    let mut busy = false;
                    let mut failed = false;
                    for batch in &batches {
                        match batch.advance(&pool).await {
                            Ok(changed) => busy |= changed,
                            Err(err) => {
                                eprintln!("materialization retry for {:?}: {err}", batch.target);
                                failed = true;
                            }
                        }
                    }
                    let delay = if failed {
                        250
                    } else if busy {
                        1
                    } else {
                        50
                    };
                    tokio::time::sleep(Duration::from_millis(delay)).await;
                }
            }))
        });
        Ok(())
    }
}
