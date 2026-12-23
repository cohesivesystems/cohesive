//! An explicit progress assertion from the source owner. The same consumer
//! lock as delivery serializes window assignment with retirement.
use super::{
    PgPool, Postgres, PostgresApplication, Result, Transaction, changes::Consumer, database,
};
use crate::host::execution::{self, Computation};
use crate::plan::computation::windows::check_watermark;

type Tx = Transaction<'static, Postgres>;

struct Advance<'a> {
    app: &'a PostgresApplication,
    subscriber: &'a str,
    slot: usize,
    cutoff: i64,
    next: i64,
}

impl PostgresApplication {
    /// Advance one subscriber's exclusive event-time watermark. The caller
    /// must establish progress across all contributing producers. Only the
    /// original advance reports removed cells. An equal retry returns zero.
    /// # Errors
    /// Fails on drift, a non-windowed subscriber, negative or decreasing
    /// progress, a paused or backlogged consumer, or a failed transaction.
    pub async fn advance_watermark(&self, subscriber: &str, next: i64) -> Result<u64> {
        check_watermark(0, next)?;
        let binding = self.deployment.as_ref().ok_or("missing flow deployment")?;
        let (&slot, flow) = binding
            .destinations
            .iter()
            .find(|(slot, _)| binding.stores[**slot].view.subscriber() == subscriber)
            .ok_or("unknown flow subscriber")?;
        let step = Advance {
            app: self,
            subscriber,
            slot,
            cutoff: flow.closed_through(next)?,
            next,
        };
        let (_, count) = execution::execute(&self.pool, &step).await?;
        Ok(count.unwrap_or(0))
    }

    /// Call only after acquiring the subscriber's delivery lock.
    pub(super) async fn read_watermark(&self, tx: &mut Tx, slot: usize) -> Result<i64> {
        let ms = sqlx::query_scalar(
            "SELECT watermark_ms FROM cohesive.consumer_control WHERE consumer=$1",
        )
        .bind(self.consumer_name(Consumer::Stream(slot)))
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        check_watermark(0, ms)?;
        Ok(ms)
    }
}

impl Computation<PgPool> for Advance<'_> {
    type Output = u64;

    async fn compute(&self, _: &mut (), tx: &mut Tx) -> Result<Option<u64>> {
        let Self {
            app,
            subscriber,
            slot,
            cutoff,
            next,
        } = *self;
        app.inspect_transaction(tx).await?.verify()?;
        let consumer = Consumer::Stream(slot);
        let active = app.acquire_consumer(tx, consumer).await?;
        let prior = app.read_watermark(tx, slot).await?;
        check_watermark(prior, next)?;
        if next == prior {
            return Ok(None);
        }
        if !active {
            return Err("paused window subscriber".into());
        }
        // The source assertion covers in-flight writers. A local backlog
        // is direct contrary evidence and must drain before advancing.
        let pending: bool = sqlx::query_scalar(
            "SELECT EXISTS(SELECT FROM cohesive.stream_pending WHERE subscriber=$1)",
        )
        .bind(subscriber)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        if pending {
            return Err("pending window deliveries".into());
        }

        // Preserve full replay evidence. Only detach the FK for expired
        // cells when the recorded window agrees. A damaged checkpoint
        // cannot move an open cell behind the cutoff and silently lose it.
        // If any link remains, PostgreSQL will reject the deletion.
        sqlx::query(
            "UPDATE cohesive.stream_receipts r SET scan_cell=NULL
                     FROM cohesive.flow_cells c WHERE c.subscriber=$1
                     AND (c.checkpoint->>'startMs')::bigint <= $2
                     AND r.subscriber=c.subscriber AND r.scan_cell=c.cell
                     AND r.flow_result->'startMs'=c.checkpoint->'startMs'",
        )
        .bind(subscriber)
        .bind(cutoff)
        .execute(&mut **tx)
        .await
        .map_err(database)?;
        let count = sqlx::query(
            "DELETE FROM cohesive.flow_cells WHERE subscriber=$1
                               AND (checkpoint->>'startMs')::bigint <= $2",
        )
        .bind(subscriber)
        .bind(cutoff)
        .execute(&mut **tx)
        .await
        .map_err(database)?
        .rows_affected();
        // Suppressed deletes or writes cannot establish progress.
        let saved: Option<i64> = sqlx::query_scalar(
            "UPDATE cohesive.consumer_control SET watermark_ms=$2 WHERE consumer=$1
             AND NOT EXISTS (SELECT FROM cohesive.flow_cells WHERE subscriber=$3
                             AND (checkpoint->>'startMs')::bigint <= $4) RETURNING watermark_ms",
        )
        .bind(app.consumer_name(consumer))
        .bind(next)
        .bind(subscriber)
        .bind(cutoff)
        .fetch_optional(&mut **tx)
        .await
        .map_err(database)?;
        if saved != Some(next) {
            return Err("incomplete window eviction".into());
        }
        Ok(Some(count))
    }
}
