//! Durable coalescing of changed identities on the source coordinator.
//! The original pending time is a conservative lower bound on commit time.
//! Repeated writes cannot extend the window for serving an old result.
use super::{Maintenance, Policy, PostgresApplication, Result, database, literal};
use crate::host::{
    execution::{self, Computation},
    postgres::Worker,
};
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
        let (_, advanced) = execution::execute(pool, self).await?;
        Ok(advanced.is_some())
    }
}

impl Computation<PgPool> for Batch {
    type Output = ();

    async fn compute(
        &self,
        _: &mut (),
        tx: &mut sqlx::Transaction<'static, sqlx::Postgres>,
    ) -> Result<Option<()>> {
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
        .fetch_all(&mut **tx)
        .await
        .map_err(database)?;
        if keys.is_empty() {
            return Ok(None);
        }
        for statement in [&self.upsert, &self.remove] {
            sqlx::query(AssertSqlSafe(statement.as_str()))
                .bind(&keys)
                .execute(&mut **tx)
                .await
                .map_err(database)?;
        }
        Ok(Some(()))
    }
}

// Each target owns an independent polling task. Only database state survives it.
async fn poll<F: Future<Output = Result<bool>>>(name: &str, advance: impl Fn() -> F) {
    loop {
        let delay = match advance().await {
            Ok(true) => 1,
            Ok(false) => 50,
            Err(err) => {
                eprintln!("materialization retry for {name:?}: {err}");
                250
            }
        };
        tokio::time::sleep(Duration::from_millis(delay)).await;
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
        let ddl = Maintenance::prepare(self.stores(), self.partition())?;
        self.publication_worker.get_or_init(|| {
            let mut workers = Vec::new();
            for batch in ddl.batches {
                let pool = self.pool.clone();
                workers.push(Worker(tokio::spawn(async move {
                    poll(&batch.target, || batch.advance(&pool)).await
                })));
            }
            for feed in ddl.feeds {
                let source = self.pool.clone();
                let target = self.projections[&feed.db.connection].clone();
                workers.push(Worker(tokio::spawn(async move {
                    poll(&feed.target, || feed.advance(&source, &target)).await
                })));
            }
            workers
        });
        Ok(())
    }
}
