//! An outbound row is both the stable request emission and the settlement
//! slot. Local handoff and reply use the same transactions as their senders.
use super::*;
use crate::plan::application::OutboundMessage;
use sqlx::types::Json as Payload;

impl PostgresApplication {
    /// Inspect the open external request for this instance. Use the emission
    /// as the provider's idempotency key, including after interrupted delivery.
    /// # Errors
    /// Returns a storage error if the registered request cannot be read.
    pub async fn pending_request(&self, instance: &str) -> Result<Option<Json>> {
        sqlx::query_scalar("SELECT jsonb_build_object('emissionId',effect,'dueMs',due_ms,
            'contract',event->'exchange'->'contract','payload',event->'exchange'->'payload')
            FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND instance=$2 AND ordinal=0 AND NOT done
            AND event->'exchange'->>'registration'='' AND due_ms>floor(extract(epoch FROM clock_timestamp())*1000)")
            .bind(&self.app.revision).bind(instance).fetch_optional(&self.pool).await.map_err(database)
    }

    /// Settle an external request once under its exact instance and emission.
    /// Identical retries succeed even if the caller has already resumed.
    /// # Errors
    /// Unknown, local, late, conflicting and ill-typed answers are rejected.
    pub async fn settle_request(
        &self,
        instance: &str,
        emission: &str,
        outcome: &str,
        contract: (&str, u64),
        payload: Json,
    ) -> Result<()> {
        let answer = json!({"outcome":outcome,"contract":{"id":contract.0,"revision":contract.1},"payload":payload});
        let mut tx = self.pool.begin().await.map_err(database)?;
        self.resolve_request(&mut tx, Some(instance), emission, "", answer)
            .await?;
        tx.commit().await.map_err(database)
    }

    // A reply to an externally delivered inbound request has no local caller.
    // A timed-out local caller never prevents the receiver discharging its debt.
    pub(super) async fn resolve_request(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        instance: Option<&str>,
        emission: &str,
        registration: &str,
        answer: Json,
    ) -> Result<()> {
        let row = sqlx::query_as::<_, (Payload<OutboundMessage>, i64, Option<Json>, bool)>(
            "SELECT event->'exchange',due_ms,resolution,done FROM cohesive.effect_outbox q
             CROSS JOIN cohesive.effect_binding WHERE model=$1 AND ordinal=0 AND effect=$2
             AND ($3::text IS NULL OR instance=$3) AND event->'exchange'->>'registration'=$4
             FOR UPDATE OF q",
        )
        .bind(&self.app.revision)
        .bind(emission)
        .bind(instance)
        .bind(registration)
        .fetch_optional(&mut **tx)
        .await
        .map_err(database)?;
        let Some((Payload(request), due, prior, done)) = row else {
            return if instance.is_none() {
                Ok(())
            } else {
                Err("unknown external request".into())
            };
        };
        if done {
            return if prior.as_ref().is_some_and(|v| {
                v["answer"] == answer || (instance.is_none() && v["timeout"] == true)
            }) {
                Ok(())
            } else {
                Err("conflicting or expired request".into())
            };
        }
        let at = waits::now_ms(tx).await?;
        if at >= due {
            return if instance.is_none() {
                Ok(())
            } else {
                Err("request expired".into())
            };
        }
        request.validate_answer(&answer)?;
        sqlx::query("UPDATE cohesive.effect_outbox SET resolution=$2, done=true WHERE effect=$1")
            .bind(emission)
            .bind(json!({"at":at,"answer":answer}))
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        Ok(())
    }

    pub(super) async fn expire_requests(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        now: i64,
    ) -> Result<()> {
        sqlx::query("WITH due AS (
            SELECT effect FROM cohesive.effect_outbox WHERE NOT done AND ordinal=0
            AND due_ms<=$1 AND event ? 'exchange' ORDER BY due_ms,effect LIMIT 64 FOR UPDATE SKIP LOCKED)
            UPDATE cohesive.effect_outbox q SET done=true,resolution=$2 FROM due WHERE q.effect=due.effect")
            .bind(now).bind(json!({"at":now,"timeout":true})).execute(&mut **tx).await.map_err(database)?;
        Ok(())
    }
}
