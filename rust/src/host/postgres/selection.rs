//! The ordinal-zero row is both a bounded inbox and a durable decision.
//! Taking its lock closes the activation snapshot to concurrent arrivals.
use super::*;
use crate::plan::application::{MatchPlan, Snapshot};
use sqlx::types::Json as Payload;

impl PostgresApplication {
    pub(super) async fn register_match(
        &self,
        instance: &str,
        step: usize,
        prefix: usize,
        plan: MatchPlan,
    ) -> Result<()> {
        let insert = "INSERT INTO cohesive.effect_outbox
            (instance,step,ordinal,event,history_index,due_ms,ready_at)
            SELECT instance,$2,0,$3,$4,$5,NULL FROM cohesive.invocations
            WHERE instance=$1 AND outcome IS NULL AND NOT failed AND cancel_state='none'
            AND jsonb_array_length(history)=$4::bigint ON CONFLICT DO NOTHING";
        let result = sqlx::query(insert)
            .bind(instance)
            .bind(step as i64)
            .bind(json!({"awaitMatch":plan}))
            .bind(prefix as i64)
            .bind(plan.due())
            .execute(&self.pool)
            .await
            .map_err(database)?;
        if result.rows_affected() != 1 {
            return Err("concurrent match registration".into());
        }
        Ok(())
    }

    /// Return the opaque address of the current typed wait.
    /// # Errors
    /// Returns a storage error if the registration cannot be read.
    pub async fn await_registration(&self, instance: &str) -> Result<Option<String>> {
        sqlx::query_scalar(
            "SELECT effect FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND instance=$2 AND ordinal=0 AND NOT done AND event ? 'awaitMatch'",
        )
        .bind(&self.app.revision)
        .bind(instance)
        .fetch_optional(&self.pool)
        .await
        .map_err(database)
    }

    /// Buffer one eligible emission. Exact retries return buffered, consumed or superseded.
    /// # Errors
    /// Rejects stale addresses, malformed, late, conflicting or excess deliveries and storage errors.
    pub async fn deliver_interaction(
        &self,
        instance: &str,
        registration: &str,
        contract: (&str, u64),
        emission: &str,
        payload: Json,
    ) -> Result<&'static str> {
        if !opaque(emission) || emission.len() > 256 {
            return Err("invalid emission ID".into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        let select = "SELECT event->'awaitMatch',resolution,done FROM cohesive.effect_outbox q
            CROSS JOIN cohesive.effect_binding WHERE model=$1 AND instance=$2 AND effect=$3
            AND ordinal=0 AND event ? 'awaitMatch' FOR UPDATE OF q";
        let row: Option<(Payload<MatchPlan>, Option<Payload<Snapshot>>, bool)> =
            sqlx::query_as(select)
                .bind(&self.app.revision)
                .bind(instance)
                .bind(registration)
                .fetch_optional(&mut *tx)
                .await
                .map_err(database)?;
        let Some((Payload(plan), prior, done)) = row else {
            return Err("missing await registration".into());
        };
        let mut snapshot = prior.map(|v| v.0).unwrap_or_default();
        if done != snapshot.settled() {
            return Err("inactive registration".into());
        }
        let now = waits::now_ms(&mut tx).await?;
        let status = plan.deliver(&mut snapshot, now, contract, emission, payload)?;
        if !done {
            sqlx::query("UPDATE cohesive.effect_outbox SET resolution=$2 WHERE effect=$1")
                .bind(registration)
                .bind(Payload(snapshot))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        tx.commit().await.map_err(database)?;
        Ok(status)
    }

    /// Read a durable response by the exact registration and request emission.
    /// A pending, superseded or unknown request has no response.
    /// # Errors
    /// Reports storage failures while looking up the immutable envelope.
    pub async fn request_reply(
        &self,
        instance: &str,
        registration: &str,
        emission: &str,
    ) -> Result<Option<Json>> {
        sqlx::query_scalar("SELECT resolution || jsonb_build_object('emissionId',effect)
            FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND instance=$2 AND ordinal=0 AND done AND event=to_jsonb('inboundReply'::text)
            AND resolution->>'registration'=$3 AND resolution->>'requestEmission'=$4")
            .bind(&self.app.revision).bind(instance).bind(registration).bind(emission)
            .fetch_optional(&self.pool).await.map_err(database)
    }

    pub(super) async fn wake_matches(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        now: i64,
    ) -> Result<()> {
        // Only eligible emissions are buffered. Empty registrations sleep until
        // their first deadline. Read the activation clock after acquiring locks.
        let select = "SELECT effect,event->'awaitMatch',resolution FROM cohesive.effect_outbox q
            JOIN cohesive.invocations i ON i.instance=q.instance
            WHERE i.cancel_state='none' AND NOT i.failed AND i.outcome IS NULL
            AND NOT done AND ordinal=0 AND due_ms IS NOT NULL AND event ? 'awaitMatch'
            AND (due_ms<=$1 OR resolution IS NOT NULL)
            ORDER BY due_ms,effect LIMIT 64 FOR UPDATE SKIP LOCKED";
        let rows =
            sqlx::query_as::<_, (String, Payload<MatchPlan>, Option<Payload<Snapshot>>)>(select)
                .bind(now)
                .fetch_all(&mut **tx)
                .await
                .map_err(database)?;
        if rows.is_empty() {
            return Ok(());
        }
        let at = waits::now_ms(tx).await?;
        for (effect, Payload(plan), prior) in rows {
            let mut snapshot = prior.map(|v| v.0).unwrap_or_default();
            plan.settle(&mut snapshot, at)?;
            sqlx::query(
                "UPDATE cohesive.effect_outbox SET done=true,resolution=$2 WHERE effect=$1",
            )
            .bind(effect)
            .bind(Payload(snapshot))
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        }
        Ok(())
    }
}
