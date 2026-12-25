//! A delivery is scoped to one query generation and sink. Its receipt is
//! provider-owned and may be settled only after all rows have committed.
//! No global order or history of intermediate versions is promised.
use super::{Affinity, Json, PgPool, Result, database, origin};
use sqlx::AssertSqlSafe;

pub(super) struct Page<R> {
    pub upserts: Vec<Json>,
    pub deletes: Vec<String>,
    pub receipt: R,
}

/// The target does not interpret or manufacture feed positions.
pub(super) trait ChangeFeed {
    type Receipt;
    /// Idle hint only. Never establishes freshness or settles work.
    async fn has_work(&self) -> Result<bool>;
    /// Read current replacements and tombstones after acquiring the sink fence.
    async fn pull(&self, binding: &Affinity) -> Result<Option<Page<Self::Receipt>>>;
    /// Acknowledge only these versions. Redelivery must be harmless.
    async fn settle(&self, receipt: Self::Receipt) -> Result<()>;
}

pub(super) struct PostgresChanges<'a> {
    pub pool: &'a PgPool,
    pub table: &'a str,
    pub page: &'a str,
}

pub(super) struct Receipt {
    keys: Vec<String>,
    tickets: Vec<String>,
}

impl ChangeFeed for PostgresChanges<'_> {
    type Receipt = Receipt;
    async fn has_work(&self) -> Result<bool> {
        sqlx::query_scalar("SELECT EXISTS(SELECT FROM cohesive.feed_changes WHERE target=$1)")
            .bind(self.table)
            .fetch_one(self.pool)
            .await
            .map_err(database)
    }

    async fn pull(&self, binding: &Affinity) -> Result<Option<Page<Receipt>>> {
        let mut tx = self.pool.begin().await.map_err(database)?;
        let actual = origin(&mut tx, self.table).await?;
        if &actual != binding || actual.1.is_empty() {
            return Err("projection feed origin mismatch".into());
        }
        let rows: Vec<(String, String, Option<Json>)> = sqlx::query_as(AssertSqlSafe(self.page))
            .bind(self.table)
            .fetch_all(&mut *tx)
            .await
            .map_err(database)?;
        tx.commit().await.map_err(database)?;
        if rows.is_empty() {
            return Ok(None);
        }
        let mut keys = Vec::with_capacity(rows.len());
        let mut tickets = Vec::with_capacity(rows.len());
        let mut upserts = Vec::new();
        let mut deletes = Vec::new();
        for (key, ticket, row) in rows {
            if let Some(row) = row {
                upserts.push(row)
            } else {
                deletes.push(key.clone())
            }
            keys.push(key);
            tickets.push(ticket);
        }
        Ok(Some(Page {
            upserts,
            deletes,
            receipt: Receipt { keys, tickets },
        }))
    }

    async fn settle(&self, receipt: Receipt) -> Result<()> {
        // A concurrent writer rotates delivery but retains the first timestamp.
        sqlx::query(
            "DELETE FROM cohesive.feed_changes w USING
            unnest($2::text[],$3::text[]) AS delivered(key,delivery)
            WHERE w.target=$1 AND w.key=delivered.key AND w.delivery=delivered.delivery",
        )
        .bind(self.table)
        .bind(receipt.keys)
        .bind(receipt.tickets)
        .execute(self.pool)
        .await
        .map_err(database)?;
        Ok(())
    }
}
