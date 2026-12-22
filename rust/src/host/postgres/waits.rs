//! Each suspension owns an opaque registration. The database clock and row
//! lock choose one observation. Replay only reads the retained observation.
use super::*;
use crate::plan::journal::{Wait, WaitObservation};
use sqlx::types::Json as Payload;

/// Address one signal wait, including its exact semantic contract revision.
#[derive(Debug, PartialEq, Eq, serde::Serialize)]
pub struct SignalRegistration {
    /// Exact open wait address.
    pub registration: String,
    /// Nominal signal contract.
    pub contract: String,
    /// Exact contract revision.
    pub revision: u64,
    /// Absolute deadline in Unix milliseconds.
    pub due_ms: i64,
    /// Result of the immutable input guard.
    pub enabled: bool,
}

pub(super) async fn now_ms(tx: &mut Transaction<'_, Postgres>) -> Result<i64> {
    sqlx::query_scalar("SELECT floor(extract(epoch FROM clock_timestamp())*1000)::bigint")
        .fetch_one(&mut **tx)
        .await
        .map_err(database)
}

impl PostgresApplication {
    pub(super) async fn register_wait(
        &self,
        instance: &str,
        step: usize,
        prefix: usize,
        wait: Wait<i64>,
        enabled: bool,
    ) -> Result<()> {
        let due = match &wait {
            Wait::Timer { due_at, .. } | Wait::Signal { due_at, .. } => *due_at,
            Wait::Checkpoint { .. } => return Err("unsupported serial checkpoint".into()),
        };
        let insert = "INSERT INTO cohesive.effect_outbox
            (instance,step,ordinal,event,history_index,due_ms,enabled,ready_at)
            SELECT instance,$2,0,$3,$4,$5,$6,NULL FROM cohesive.invocations
            WHERE instance=$1 AND outcome IS NULL AND NOT failed
            AND jsonb_array_length(history)=$4::bigint ON CONFLICT DO NOTHING";
        let result = sqlx::query(insert)
            .bind(instance)
            .bind(step as i64)
            .bind(Payload(wait))
            .bind(prefix as i64)
            .bind(due)
            .bind(enabled)
            .execute(&self.pool)
            .await
            .map_err(database)?;
        if result.rows_affected() != 1 {
            return Err("concurrent wait registration".into());
        }
        Ok(())
    }

    // Defer timeout of a signal until the following millisecond. Its declared
    // priority makes delivery eligible throughout the deadline millisecond.
    pub(super) async fn wake_due(&self) -> Result<()> {
        let mut tx = self.pool.begin().await.map_err(database)?;
        let now = now_ms(&mut tx).await?;
        let wake = "WITH due AS (
            SELECT effect FROM cohesive.effect_outbox WHERE NOT done AND due_ms<=$1
            AND enabled IS NOT NULL AND (due_ms<$1 OR event ? 'timer') ORDER BY due_ms,effect LIMIT 64
            FOR UPDATE SKIP LOCKED)
            UPDATE cohesive.effect_outbox q SET done=true,resolution=$2
            FROM due WHERE q.effect=due.effect";
        sqlx::query(wake)
            .bind(now)
            .bind(Payload(WaitObservation::Clock(now)))
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        #[cfg(unix)]
        self.wake_matches(&mut tx, now).await?;
        self.expire_requests(&mut tx, now).await?;
        tx.commit().await.map_err(database)
    }

    /// Lookup the current signal registration. Timer waits have no signal address.
    /// # Errors
    /// Rejects unreadable registrations and storage faults.
    pub async fn signal_registration(&self, instance: &str) -> Result<Option<SignalRegistration>> {
        let row:Option<(String,Payload<Wait<i64>>,bool)>=sqlx::query_as(
            "SELECT effect,event,enabled FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
             WHERE model=$1 AND instance=$2 AND ordinal=0 AND NOT done AND due_ms IS NOT NULL AND enabled IS NOT NULL")
            .bind(&self.app.revision).bind(instance).fetch_optional(&self.pool).await.map_err(database)?;
        let Some((
            registration,
            Payload(Wait::Signal {
                contract, due_at, ..
            }),
            enabled,
        )) = row
        else {
            return Ok(None);
        };
        let (name, revision) = contract.effect_contract();
        Ok(Some(SignalRegistration {
            registration,
            contract: name.into(),
            revision,
            due_ms: due_at,
            enabled,
        }))
    }

    /// Deliver a payload-free notice to a specific registration. Identical
    /// retries reuse success during retention, including after workflow exit.
    /// # Errors
    /// Rejects wrong targets, disabled guards, conflicting or expired deliveries
    /// and storage faults. No client-supplied clock participates in arbitration.
    pub async fn deliver_signal(
        &self,
        instance: &str,
        registration: &str,
        contract: (&str, u64),
        delivery: &str,
    ) -> Result<()> {
        let turn = Notice {
            app: self,
            instance,
            registration,
            contract,
            delivery,
        };
        crate::host::execution::execute(&self.pool, &turn).await?;
        Ok(())
    }
}

struct Notice<'a> {
    app: &'a PostgresApplication,
    instance: &'a str,
    registration: &'a str,
    contract: (&'a str, u64),
    delivery: &'a str,
}

impl crate::host::execution::Computation<PgPool> for Notice<'_> {
    type Output = ();
    async fn compute(
        &self,
        _: &mut (),
        tx: &mut Transaction<'static, Postgres>,
    ) -> Result<Option<()>> {
        let Self {
            app,
            instance,
            registration,
            contract,
            delivery,
        } = *self;
        app.deliver_signal_in(tx, instance, registration, contract, delivery)
            .await?;
        Ok(Some(()))
    }
}

impl PostgresApplication {
    // A participant may also supply its own channel transaction.
    pub(super) async fn deliver_signal_in(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        instance: &str,
        registration: &str,
        contract: (&str, u64),
        delivery: &str,
    ) -> Result<()> {
        if !opaque(delivery) || delivery.len() > 256 {
            return Err("invalid delivery identity".into());
        }
        let select = "SELECT event,enabled,delivery_id,resolution FROM cohesive.effect_outbox q
            CROSS JOIN cohesive.effect_binding WHERE model=$1 AND instance=$2 AND effect=$3
            AND ordinal=0 AND due_ms IS NOT NULL AND enabled IS NOT NULL FOR UPDATE OF q";
        type DeliveryRow = (
            Payload<Wait<i64>>,
            bool,
            Option<String>,
            Option<Payload<WaitObservation>>,
        );
        let row: Option<DeliveryRow> = sqlx::query_as(select)
            .bind(&self.app.revision)
            .bind(instance)
            .bind(registration)
            .fetch_optional(&mut **tx)
            .await
            .map_err(database)?;
        let Some((Payload(wait), true, prior, resolution)) = row else {
            return Err("missing or disabled signal registration".into());
        };
        let Wait::Signal {
            contract: expected,
            retention_ms,
            ..
        } = &wait
        else {
            return Err("expected signal wait".into());
        };
        if expected.effect_contract() != contract {
            return Err("wrong signal contract".into());
        }
        let now = now_ms(tx).await?;
        if let Some(Payload(saved)) = resolution {
            if let WaitObservation::Delivered { at, .. } = &saved
                && prior.as_deref() == Some(delivery)
                && wait.resume(None, &saved).is_some()
                && now >= *at
                && now <= at.saturating_add_unsigned(*retention_ms)
            {
                return Ok(());
            }
            return Err("stale or conflicting signal".into());
        }
        let observation = WaitObservation::Delivered {
            contract: expected.clone(),
            at: now,
        };
        if wait.resume(None, &observation).is_none() {
            return Err("late signal".into());
        }
        let updated = sqlx::query(
            "UPDATE cohesive.effect_outbox SET done=true,resolution=$2,delivery_id=$3
            WHERE effect=$1 AND NOT done",
        )
        .bind(registration)
        .bind(Payload(observation))
        .bind(delivery)
        .execute(&mut **tx)
        .await
        .map_err(database)?;
        if updated.rows_affected() != 1 {
            return Err("stale registration".into());
        }
        Ok(())
    }
}
