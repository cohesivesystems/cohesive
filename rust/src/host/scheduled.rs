//! PostgreSQL driver for the finite Lean schedule. Replay is the authority.
//! Only the work index and lease are mutable outside the observation history.
mod activity;
use super::journal::{decode_delivery, restore, seal};
use crate::{
    Schedule,
    plan::{
        journal::{Action, Pending, Record, ScheduleDelivery, ScheduleJournal, ScheduleStatus},
        valid_id,
    },
};
pub use activity::*;
use serde_json::{Value, json};
use sqlx::{PgConnection, PgPool};

type Result<T> = std::result::Result<T, String>;
fn db(e: sqlx::Error) -> String {
    format!("schedule storage: {e}")
}

/// A trusted adapter for one installed schedule revision. Instances share a
/// database-wide namespace. Keep a driver for every active artifact.
pub struct PostgresSchedule {
    pool: PgPool,
    plan: Schedule,
}

struct Work<'a> {
    effect: Option<(&'a str, &'a Pending)>,
    deadline: Option<i64>,
}

fn work(status: &ScheduleStatus) -> Result<Work<'_>> {
    let mut effect = None;
    let mut deadline = None;
    for item in &status.pending {
        match item {
            Pending::Signal {
                due_at,
                delivery_first,
                ..
            } => {
                // An unrepresentable first eligible millisecond never fires.
                deadline = due_at.checked_add(i64::from(*delivery_first));
            }
            Pending::Request { key, .. }
            | Pending::Event { key, .. }
            | Pending::Child { key, .. } => {
                if effect.replace((key.as_str(), item)).is_some() {
                    return Err("unsupported parallel effects".into());
                }
            }
        }
    }
    Ok(Work { effect, deadline })
}

impl PostgresSchedule {
    /// Install the queue tables once before starting workers.
    /// # Errors
    /// Fails if PostgreSQL cannot apply the schema.
    pub async fn install(pool: &PgPool) -> Result<()> {
        sqlx::raw_sql(include_str!("scheduled.sql"))
            .execute(pool)
            .await
            .map_err(db)?;
        Ok(())
    }

    /// Bind a verified schedule to an initialized database.
    pub fn new(pool: PgPool, plan: Schedule) -> Self {
        Self { pool, plan }
    }

    async fn read(&self, c: &mut PgConnection, id: &str) -> Result<ScheduleJournal> {
        let raw: String = sqlx::query_scalar(
            "SELECT journal FROM cohesive_schedule WHERE instance=$1 AND revision=$2 FOR UPDATE",
        )
        .bind(id)
        .bind(&self.plan.revision)
        .fetch_optional(c)
        .await
        .map_err(db)?
        .ok_or("unknown instance or revision mismatch")?;
        restore(raw.as_bytes())
    }

    // Preserve the publisher's lease if a parallel signal/timeout wins.
    // A changed work key invalidates outstanding completions immediately.
    async fn save(c: &mut PgConnection, j: &ScheduleJournal, s: &ScheduleStatus) -> Result<()> {
        let Work {
            effect,
            deadline: due,
        } = work(s)?;
        sqlx::query(
            "UPDATE cohesive_schedule SET journal=$2,revision=$3,effect=$4,deadline_ms=$5,
            attempts=CASE WHEN effect=$4 THEN attempts ELSE 0 END,
            stopped=CASE WHEN effect=$4 THEN stopped ELSE false END,
            leased_until=CASE WHEN effect=$4 THEN leased_until END,
            ready_at=CASE WHEN effect=$4 THEN ready_at ELSE clock_timestamp() END
            WHERE instance=$1",
        )
        .bind(&j.instance)
        .bind(seal(j)?)
        .bind(&j.revision)
        .bind(effect.map(|(key, _)| key))
        .bind(due)
        .execute(c)
        .await
        .map_err(db)?;
        Ok(())
    }

    async fn apply(
        &self,
        c: &mut PgConnection,
        id: &str,
        j: ScheduleJournal,
        d: ScheduleDelivery,
    ) -> Result<Value> {
        let (journal, status, changed) = self.plan.advance(id, Some(j), Some(d))?;
        if changed {
            Self::save(c, &journal, &status).await?;
        }
        Ok(json!(status))
    }

    /// Accept a start, trusted timestamped signal, cancellation or null inspection.
    /// # Errors
    /// Rejects invalid, conflicting, stale or reserved observations and storage errors.
    pub async fn deliver(&self, id: &str, input: &[u8]) -> Result<Value> {
        if !valid_id(id) || id.len() > 128 {
            return Err("invalid instance ID".into());
        }
        let mut delivery = decode_delivery::<ScheduleDelivery>(input)?;
        let mut tx = self.pool.begin().await.map_err(db)?;
        if let Some(d) = &delivery {
            if d.record.id.starts_with("pg_")
                || !matches!(
                    d.record.action,
                    Action::Start(_) | Action::Delivered { .. } | Action::Cancel
                )
            {
                return Err("reserved observation".into());
            }
            if matches!(d.record.action, Action::Start(_)) {
                // A concurrent start waits for this insert or observes its rollback.
                let (mut journal, status, _) = self.plan.advance(id, None, delivery.take())?;
                let initial = work(&status)?;
                let inserted = sqlx::query(
                    "INSERT INTO cohesive_schedule(instance,revision,journal,effect,deadline_ms)
                     VALUES($1,$2,$3,$4,$5) ON CONFLICT DO NOTHING",
                )
                .bind(id)
                .bind(&self.plan.revision)
                .bind(seal(&journal)?)
                .bind(initial.effect.map(|(key, _)| key))
                .bind(initial.deadline)
                .execute(&mut *tx)
                .await
                .map_err(db)?
                .rows_affected();
                if inserted == 1 {
                    tx.commit().await.map_err(db)?;
                    return Ok(json!(status));
                }
                // The optional start pin was already checked above.
                delivery = Some(ScheduleDelivery {
                    revision: Some(journal.revision),
                    record: journal.history.pop().ok_or("missing start")?,
                });
            }
        }
        let current = self.read(&mut tx, id).await?;
        let (journal, status, changed) = self.plan.advance(id, Some(current), delivery)?;
        if changed {
            Self::save(&mut tx, &journal, &status).await?;
        }
        tx.commit().await.map_err(db)?;
        Ok(json!(status))
    }

    /// Lease one request, publication or cleanup child. Send the returned work
    /// key to the receiver for deduplication. The fence changes on each retry.
    /// # Errors
    /// Rejects invalid durations, corrupt work and storage failures.
    pub async fn claim(&self, lease_ms: i32) -> Result<Option<Value>> {
        Ok(self.claim_activity(lease_ms).await?.map(|lease| {
            let mut reply = json!(lease);
            if !self.plan.managed() {
                // Preserve the original wire shape for existing JSON workers.
                reply.as_object_mut().unwrap().remove("attempt");
            }
            reply
        }))
    }

    async fn check_lease(&self, c: &mut PgConnection, id: &str, fence: i64) -> Result<()> {
        let valid: bool = sqlx::query_scalar(
            "SELECT EXISTS(SELECT 1 FROM cohesive_schedule
                WHERE instance=$1 AND revision=$2 AND fence=$3
                AND leased_until>clock_timestamp() AND effect IS NOT NULL)",
        )
        .bind(id)
        .bind(&self.plan.revision)
        .bind(fence)
        .fetch_one(c)
        .await
        .map_err(db)?;
        if !valid {
            return Err("stale lease".into());
        }
        Ok(())
    }

    /// Complete the leased effect with its typed action. Exact retries of a
    /// committed completion are safe after a lost response.
    /// # Errors
    /// Rejects stale leases, mismatched results, conflicts and storage failures.
    pub async fn finish(&self, id: &str, fence: i64, input: &[u8]) -> Result<Value> {
        let action: Action = decode_delivery(input)?.ok_or("missing completion")?;
        if !matches!(
            action,
            Action::Settle { .. } | Action::Published | Action::Finalize(_)
        ) {
            return Err("expected activity completion".into());
        }
        self.finish_action(id, fence, action, false).await
    }

    async fn finish_action(
        &self,
        id: &str,
        fence: i64,
        action: Action,
        reconcile: bool,
    ) -> Result<Value> {
        let mut tx = self.pool.begin().await.map_err(db)?;
        let j = self.read(&mut tx, id).await?;
        let record = Record {
            id: format!("pg_ack_{fence}"),
            action,
        };
        if !j.history.contains(&record) {
            if reconcile {
                let parked: bool = sqlx::query_scalar(
                    "SELECT stopped AND (leased_until IS NULL OR leased_until<=clock_timestamp())
                    AND fence=$2 AND effect IS NOT NULL FROM cohesive_schedule WHERE instance=$1",
                )
                .bind(id)
                .bind(fence)
                .fetch_one(&mut *tx)
                .await
                .map_err(db)?;
                if !parked {
                    return Err("activity is not awaiting reconciliation".into());
                }
            } else {
                self.check_lease(&mut tx, id, fence).await?;
            }
        }
        let d = ScheduleDelivery {
            revision: Some(self.plan.revision.clone()),
            record,
        };
        let status = self.apply(&mut tx, id, j, d).await?;
        tx.commit().await.map_err(db)?;
        Ok(status)
    }

    /// Release a transient failure for redelivery after a caller-selected delay.
    /// # Errors
    /// Rejects negative delays, stale leases and storage failures.
    pub async fn retry(&self, id: &str, fence: i64, delay_ms: i32) -> Result<()> {
        if self.plan.managed() {
            return Err("use fail_activity for a policy-bound activity".into());
        }
        if delay_ms < 0 {
            return Err("invalid delay".into());
        }
        let mut tx = self.pool.begin().await.map_err(db)?;
        self.read(&mut tx, id).await?;
        self.check_lease(&mut tx, id, fence).await?;
        sqlx::query(
            "UPDATE cohesive_schedule SET leased_until=NULL,
             ready_at=clock_timestamp()+$2::int*interval '1 millisecond' WHERE instance=$1",
        )
        .bind(id)
        .bind(delay_ms)
        .execute(&mut *tx)
        .await
        .map_err(db)?;
        tx.commit().await.map_err(db)
    }

    /// Record one due timeout using database epoch milliseconds.
    /// # Errors
    /// Rejects corrupt history or storage failures.
    pub async fn tick(&self) -> Result<Option<Value>> {
        let mut tx = self.pool.begin().await.map_err(db)?;
        let due: Option<(String,i64)> = sqlx::query_as(
            "SELECT instance,floor(extract(epoch FROM statement_timestamp())*1000)::bigint
            FROM cohesive_schedule WHERE revision=$1 AND deadline_ms<=floor(extract(epoch FROM statement_timestamp())*1000)::bigint
            ORDER BY deadline_ms,instance LIMIT 1 FOR UPDATE SKIP LOCKED")
            .bind(&self.plan.revision).fetch_optional(&mut *tx).await.map_err(db)?;
        let Some((id, at)) = due else { return Ok(None) };
        let j = self.read(&mut tx, &id).await?;
        let d = ScheduleDelivery {
            revision: Some(self.plan.revision.clone()),
            record: Record {
                id: format!("pg_clock_{}", j.history.len()),
                action: Action::Clock(at),
            },
        };
        let status = self.apply(&mut tx, &id, j, d).await?;
        tx.commit().await.map_err(db)?;
        Ok(Some(status))
    }

    /// Explicitly re-pin a signal-only wait to an equivalent forward revision.
    /// # Errors
    /// Rejects changed semantics, pending activities, stale pins and storage failures.
    pub async fn upgrade(&self, id: &str, next: &Schedule) -> Result<Value> {
        if !self.plan.permits_upgrade(next) {
            return Err("incompatible schedule".into());
        }
        let mut tx = self.pool.begin().await.map_err(db)?;
        let current = self.read(&mut tx, id).await?;
        let (mut j, s, _) = self.plan.advance(id, Some(current), None)?;
        if !matches!(s.pending.as_slice(), [Pending::Signal { .. }]) {
            return Err("requires a signal-only wait".into());
        }
        j.revision = next.revision.clone();
        let (j, status, _) = next.advance(id, Some(j), None)?;
        sqlx::query(
            "INSERT INTO cohesive_schedule_upgrade(instance,old_revision,new_revision,history_length)
             VALUES($1,$2,$3,$4)"
        )
            .bind(id).bind(&self.plan.revision).bind(&j.revision).bind(i32::try_from(j.history.len()).map_err(|e|e.to_string())?)
            .execute(&mut *tx).await.map_err(db)?;
        Self::save(&mut tx, &j, &status).await?;
        tx.commit().await.map_err(db)?;
        Ok(json!(status))
    }
}

#[cfg(test)]
mod tests;
