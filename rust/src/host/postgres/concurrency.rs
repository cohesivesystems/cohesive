//! One PostgreSQL step owns at most one command transaction. A serialized command
//! takes the subject lock *before* its first observation. Read committed
//! gives the next statement a fresh snapshot after waiting. Never combine
//! lock acquisition with the receipt lookup in one statement.
use super::{
    Candidate, Json, Occurrence, Postgres, PostgresApplication, Receipt, Request, Result, Store,
    Transaction, database, record,
};
use sha2::{Digest, Sha256};

/// Scope the gate by the same logical address as publication. Length prefixes
/// preserve arbitrary UTF-8 keys. A hash collision can only add contention.
pub(super) async fn lock(
    tx: &mut Transaction<'_, Postgres>,
    partition: &str,
    root: &str,
    key: &str,
) -> Result<()> {
    let mut hash = Sha256::new();
    // Keep the lock namespace stable across authoring and wire renames.
    hash.update(b"cohesive/subject-turn/1\0");
    for part in [partition, root, key] {
        hash.update((part.len() as u64).to_be_bytes());
        hash.update(part.as_bytes());
    }
    let mut bytes = [0; 8];
    bytes.copy_from_slice(&hash.finalize()[..8]);
    sqlx::query("SELECT pg_catalog.pg_advisory_xact_lock($1)")
        .bind(i64::from_be_bytes(bytes))
        .execute(&mut **tx)
        .await
        .map_err(database)?;
    Ok(())
}

/// Early return, error or cancellation drops an open transaction and rolls it
/// back. Only publication commits. No lock survives on a pooled connection.
pub(super) struct Step<'a> {
    db: &'a PostgresApplication,
    tx: Option<Transaction<'static, Postgres>>,
}

impl<'a> Step<'a> {
    pub fn new(db: &'a PostgresApplication) -> Self {
        Self { db, tx: None }
    }

    pub async fn acquire(&mut self, partition: &str, root: &str, key: &str) -> Result<()> {
        let mut tx = self.db.pool.begin().await.map_err(database)?;
        lock(&mut tx, partition, root, key).await?;
        self.tx = Some(tx);
        Ok(())
    }
}

impl Store for Step<'_> {
    async fn lookup(&mut self, id: Occurrence<'_>) -> Result<Option<Receipt>> {
        let query = sqlx::query_as::<_,(String,String,String,Json,Json)>(
            "SELECT root,key,operation,payload,decision FROM cohesive.receipts WHERE instance=$1 AND step=$2")
            .bind(id.instance).bind(id.step);
        let row = match self.tx.as_mut() {
            Some(tx) => query.fetch_optional(&mut **tx).await,
            None => query.fetch_optional(&self.db.pool).await,
        }
        .map_err(database)?;
        Ok(
            row.map(|(root, key, operation, payload, decision)| Receipt {
                root,
                key,
                operation,
                payload,
                decision,
            }),
        )
    }

    async fn read(&mut self, req: &Request<'_>) -> Result<Option<(i64, Json)>> {
        let query = sqlx::query_as(
            "SELECT version,body FROM cohesive.entities WHERE root=$1 AND key=$2 AND route=$3",
        )
        .bind(req.root)
        .bind(req.key)
        .bind(self.db.route(req.root, req.key));
        match self.tx.as_mut() {
            Some(tx) => query.fetch_optional(&mut **tx).await,
            None => query.fetch_optional(&self.db.pool).await,
        }
        .map_err(database)
    }

    async fn publish(&mut self, req: &Request<'_>, change: &Candidate) -> Result<bool> {
        // The optimistic path begins here. Never reconnect to publish a
        // decision evaluated under a lost lock. A conflict rolls back before
        // Operation::execute looks for a matching receipt on the pool.
        let mut tx = match self.tx.take() {
            Some(tx) => tx,
            None => self.db.pool.begin().await.map_err(database)?,
        };
        let route = self.db.route(req.root, req.key);
        let fenced = match (change.version, change.write()) {
            (Some(version), Some(body)) => sqlx::query(
                "UPDATE cohesive.entities SET body=$3,version=version+1 WHERE root=$1 AND key=$2 AND version=$4 AND route=$5")
                .bind(req.root).bind(req.key).bind(body).bind(version).bind(&route)
                .execute(&mut *tx).await.map_err(database)?.rows_affected() == 1,
            (None, Some(body)) => sqlx::query(
                "INSERT INTO cohesive.entities(root,key,body,route) VALUES ($1,$2,$3,$4) ON CONFLICT(root,route,key) DO NOTHING")
                .bind(req.root).bind(req.key).bind(body).bind(&route)
                .execute(&mut *tx).await.map_err(database)?.rows_affected() == 1,
            // A domain rejection publishes only a receipt. Its observation
            // must still hold at the decision's serialization point.
            (expected, None) => {
                let observed: Option<i64> = sqlx::query_scalar(
                    "SELECT version FROM cohesive.entities WHERE root=$1 AND key=$2 AND route=$3 FOR UPDATE")
                    .bind(req.root).bind(req.key).bind(&route).fetch_optional(&mut *tx).await.map_err(database)?;
                observed == expected
            }
        };
        if !fenced || !record(&mut tx, req, &change.decision).await? {
            tx.rollback().await.map_err(database)?;
            return Ok(false);
        }
        tx.commit().await.map_err(database)?;
        Ok(true)
    }
}
