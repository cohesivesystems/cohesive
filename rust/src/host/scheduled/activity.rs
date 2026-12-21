//! Leases and retry metadata are operational state. Only verified business
//! outcomes enter the Lean schedule, never transport failures.
use super::*;
use serde::Serialize;

/// The contract pair is the declared identifier and semantic revision.
#[derive(Debug)]
pub enum Activity<'a> {
    Request {
        contract: (&'a str, u64),
        input: &'a serde_json::Map<String, Value>,
        scope: &'a str,
        receipt_schema: (&'a str, u64),
    },
    Publish {
        contract: (&'a str, u64),
        receipt: &'a str,
    },
    Compensate {
        process: (&'a str, u64),
        contract: (&'a str, u64),
        scope: &'a str,
        receipt: &'a str,
    },
}

/// Confirmed domain results. A timeout is never a refusal.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum ActivityResult {
    Accepted(String),
    Refused,
    Published,
    Compensated,
    CompensationRejected,
}

/// A worker cannot change the operation, instance or lease generation.
#[derive(Debug, Serialize)]
pub struct ActivityLease {
    instance: String,
    revision: String,
    fence: i64,
    attempt: i32,
    work: Pending,
}

impl ActivityLease {
    pub fn instance(&self) -> &str {
        &self.instance
    }
    pub fn fence(&self) -> i64 {
        self.fence
    }
    pub fn attempt(&self) -> i32 {
        self.attempt
    }
    /// Supply this key to the receiver on every invocation, including recovery.
    pub fn key(&self) -> &str {
        match &self.work {
            Pending::Request { key, .. }
            | Pending::Child { key, .. }
            | Pending::Event { key, .. } => key,
            Pending::Signal { .. } => unreachable!("waits are never leased"),
        }
    }
    pub fn activity(&self) -> Activity<'_> {
        match &self.work {
            Pending::Request {
                request,
                input,
                scope,
                receipt_schema,
                ..
            } => Activity::Request {
                contract: request.activity_contract(),
                input,
                scope,
                receipt_schema: receipt_schema.activity_contract(),
            },
            Pending::Event { event, receipt, .. } => Activity::Publish {
                contract: event.activity_contract(),
                receipt,
            },
            Pending::Child {
                child,
                contract,
                receipt,
                scope,
                ..
            } => Activity::Compensate {
                process: child.activity_contract(),
                contract: contract.activity_contract(),
                receipt,
                scope,
            },
            Pending::Signal { .. } => unreachable!("waits are never leased"),
        }
    }

    fn action(&self, plan: &Schedule, result: ActivityResult) -> Result<Action> {
        if self.revision != plan.revision {
            return Err("wrong activity revision".into());
        }
        self.map_result(result)
    }

    fn map_result(&self, result: ActivityResult) -> Result<Action> {
        Ok(match (&self.work, result) {
            (Pending::Request { accept, .. }, ActivityResult::Accepted(token))
                if !token.is_empty() =>
            {
                Action::Settle {
                    case: accept.clone(),
                    receipt: Some(token),
                }
            }
            (Pending::Request { refuse, .. }, ActivityResult::Refused) => Action::Settle {
                case: refuse.clone(),
                receipt: None,
            },
            (Pending::Event { .. }, ActivityResult::Published) => Action::Published,
            (Pending::Child { returned, .. }, ActivityResult::Compensated) => {
                Action::Finalize(returned.clone())
            }
            (Pending::Child { failed, .. }, ActivityResult::CompensationRejected) => {
                Action::Finalize(failed.clone())
            }
            _ => return Err("result does not match the leased activity".into()),
        })
    }
}

/// Current queue disposition. Reconciliation requires independent evidence
/// of the receiver's result before completing the parked operation.
#[derive(Debug)]
pub enum ActivityState {
    Ready,
    Leased,
    Backoff,
    Reconcile {
        lease: Box<ActivityLease>,
        code: Option<String>,
    },
}

fn pending(mut status: ScheduleStatus, key: &str) -> Result<Pending> {
    let (expected, _) = work(&status)?.effect.ok_or("missing activity")?;
    if expected != key {
        return Err("invalid work index".into());
    }
    let index = status
        .pending
        .iter()
        .position(|p| !matches!(p, Pending::Signal { .. }))
        .ok_or("missing activity")?;
    Ok(status.pending.swap_remove(index))
}

impl PostgresSchedule {
    /// Lease one eligible activity. Pre-schedule recovery from worker loss in
    /// the same transaction, relative to lease expiry on the database clock.
    /// # Errors
    /// Rejects invalid lease times, inconsistent work and storage errors.
    pub async fn claim_activity(&self, lease_ms: i32) -> Result<Option<ActivityLease>> {
        if lease_ms <= 0 {
            return Err("invalid lease".into());
        }
        let mut tx = self.pool.begin().await.map_err(db)?;
        let row: Option<(String, String, i32)> = sqlx::query_as(
            "SELECT instance,effect,attempts FROM cohesive_schedule
             WHERE revision=$1 AND effect IS NOT NULL AND NOT stopped
             AND ready_at<=statement_timestamp()
             AND (leased_until IS NULL OR leased_until<=statement_timestamp())
             ORDER BY ready_at,instance LIMIT 1 FOR UPDATE SKIP LOCKED",
        )
        .bind(&self.plan.revision)
        .fetch_optional(&mut *tx)
        .await
        .map_err(db)?;
        let Some((instance, key, attempts)) = row else {
            return Ok(None);
        };
        let attempt = attempts.checked_add(1).ok_or("attempt overflow")?;
        let j = self.read(&mut tx, &instance).await?;
        let (_, status, _) = self.plan.advance(&instance, Some(j), None)?;
        let work = pending(status, &key)?;
        let delay = self.plan.next_delay(&work, attempt, None)?;
        let fence = sqlx::query_scalar(
            "UPDATE cohesive_schedule SET fence=fence+1,attempts=$2,
             leased_until=statement_timestamp()+$3::int*interval '1 millisecond',
             ready_at=statement_timestamp()+$3::int*interval '1 millisecond'
                 +coalesce($4::int,0)*interval '1 millisecond',
             stopped=($4::int IS NULL) WHERE instance=$1 RETURNING fence",
        )
        .bind(&instance)
        .bind(attempt)
        .bind(lease_ms)
        .bind(delay)
        .fetch_one(&mut *tx)
        .await
        .map_err(db)?;
        tx.commit().await.map_err(db)?;
        Ok(Some(ActivityLease {
            instance,
            revision: self.plan.revision.clone(),
            fence,
            attempt,
            work,
        }))
    }

    /// Commit a confirmed response. Exact duplicates return the current state.
    /// # Errors
    /// Rejects mismatched, stale or conflicting completions and storage failures.
    pub async fn complete_activity(
        &self,
        lease: &ActivityLease,
        result: ActivityResult,
    ) -> Result<Value> {
        let action = lease.action(&self.plan, result)?;
        self.finish_action(lease.instance(), lease.fence, action, false)
            .await
    }

    /// Record an adapter failure once. Returns the delay in milliseconds,
    /// or None when the key must be reconciled. A repeated report returns
    /// the original disposition, even after a new worker has claimed it.
    /// # Errors
    /// Rejects missing policies, invalid codes, stale leases and conflicting reports.
    pub async fn fail_activity(&self, lease: &ActivityLease, code: &str) -> Result<Option<i32>> {
        if !self.plan.managed()
            || lease.revision != self.plan.revision
            || code.is_empty()
            || code.len() > 128
            || code.contains('\0')
        {
            return Err("invalid activity policy, revision or failure code".into());
        }
        let id = lease.instance();
        let mut tx = self.pool.begin().await.map_err(db)?;
        self.read(&mut tx, id).await?;
        let prior: Option<(String, Option<i32>)> = sqlx::query_as(
            "SELECT code,delay_ms FROM cohesive_activity_failure
             WHERE instance=$1 AND fence=$2 AND revision=$3 AND effect=$4",
        )
        .bind(id)
        .bind(lease.fence)
        .bind(&lease.revision)
        .bind(lease.key())
        .fetch_optional(&mut *tx)
        .await
        .map_err(db)?;
        if let Some((old, delay)) = prior {
            if old != code {
                return Err("conflicting activity failure".into());
            }
            return Ok(delay);
        }
        self.check_lease(&mut tx, id, lease.fence).await?;
        let delay = self
            .plan
            .next_delay(&lease.work, lease.attempt, Some(code))?;
        sqlx::query(
            "INSERT INTO cohesive_activity_failure(instance,revision,effect,fence,code,delay_ms)
            VALUES($1,$2,$3,$4,$5,$6)",
        )
        .bind(id)
        .bind(&lease.revision)
        .bind(lease.key())
        .bind(lease.fence)
        .bind(code)
        .bind(delay)
        .execute(&mut *tx)
        .await
        .map_err(db)?;
        sqlx::query(
            "UPDATE cohesive_schedule SET leased_until=NULL,stopped=($2::int IS NULL),
            ready_at=clock_timestamp()+coalesce($2::int,0)*interval '1 millisecond' WHERE instance=$1"
        )
        .bind(id).bind(delay).execute(&mut *tx).await.map_err(db)?;
        tx.commit().await.map_err(db)?;
        Ok(delay)
    }

    /// Inspect the current operation, or None for a wait-only or terminal instance.
    /// # Errors
    /// Rejects unknown instances, inconsistent work and storage failures.
    pub async fn activity_state(&self, id: &str) -> Result<Option<ActivityState>> {
        let mut tx = self.pool.begin().await.map_err(db)?;
        let j = self.read(&mut tx, id).await?;
        type ActivityRow = (String, i32, i64, bool, bool, bool, Option<String>);
        let row: Option<ActivityRow> = sqlx::query_as(
            "SELECT s.effect,attempts,s.fence,stopped,
             coalesce(leased_until>statement_timestamp(),false),ready_at>statement_timestamp(),f.code
             FROM cohesive_schedule s LEFT JOIN cohesive_activity_failure f
             ON f.instance=s.instance AND f.fence=s.fence AND f.effect=s.effect
             WHERE s.instance=$1 AND s.effect IS NOT NULL")
            .bind(id).fetch_optional(&mut *tx).await.map_err(db)?;
        let Some((key, attempt, fence, stopped, leased, delayed, code)) = row else {
            return Ok(None);
        };
        let (_, status, _) = self.plan.advance(id, Some(j), None)?;
        let work = pending(status, &key)?;
        let state = if leased {
            ActivityState::Leased
        } else if stopped {
            ActivityState::Reconcile {
                lease: Box::new(ActivityLease {
                    instance: id.into(),
                    revision: self.plan.revision.clone(),
                    attempt,
                    fence,
                    work,
                }),
                code,
            }
        } else if delayed {
            ActivityState::Backoff
        } else {
            ActivityState::Ready
        };
        tx.commit().await.map_err(db)?;
        Ok(Some(state))
    }

    /// Trusted operator path. Obtain the result from the receiver by key
    /// before using this method. It never invokes the receiver.
    /// # Errors
    /// Rejects active work, changed fences, conflicting results and storage errors.
    pub async fn reconcile_activity(
        &self,
        lease: &ActivityLease,
        result: ActivityResult,
    ) -> Result<Value> {
        let action = lease.action(&self.plan, result)?;
        self.finish_action(lease.instance(), lease.fence, action, true)
            .await
    }
}

impl ActivityLease {
    /// Install the optional inbox in the receiver's PostgreSQL database.
    /// # Errors
    /// Returns a storage error if installation fails.
    pub async fn install_receiver(pool: &PgPool) -> Result<()> {
        sqlx::query(
            "CREATE TABLE IF NOT EXISTS cohesive_activity_inbox (
            work_key text PRIMARY KEY, payload_hash text NOT NULL, result text)",
        )
        .execute(pool)
        .await
        .map_err(db)?;
        Ok(())
    }

    /// Deduplicate a receiver's database changes and result atomically.
    /// The handler must use only the supplied transaction connection for
    /// effects. Do not commit it or perform external I/O inside the handler.
    /// # Errors
    /// A conflicting payload, wrong result type, handler or storage failure
    /// aborts the transaction. Retry ambiguous commits with the same key.
    pub async fn receive_once(
        &self,
        pool: &PgPool,
        handler: impl AsyncFnOnce(&mut PgConnection) -> Result<ActivityResult>,
    ) -> Result<ActivityResult> {
        // Only the stable work envelope participates. The attempt number and
        // lease fence necessarily differ after an ambiguous acknowledgement.
        let hash = crate::plan::fingerprint(&seal(&self.work)?);
        let mut tx = pool.begin().await.map_err(db)?;
        let inserted = sqlx::query(
            "INSERT INTO cohesive_activity_inbox(work_key,payload_hash)
            VALUES($1,$2) ON CONFLICT DO NOTHING",
        )
        .bind(self.key())
        .bind(&hash)
        .execute(&mut *tx)
        .await
        .map_err(db)?
        .rows_affected();
        let result = if inserted == 1 {
            let result = handler(&mut tx).await?;
            self.map_result(result.clone())?;
            sqlx::query("UPDATE cohesive_activity_inbox SET result=$2 WHERE work_key=$1")
                .bind(self.key())
                .bind(seal(&result)?)
                .execute(&mut *tx)
                .await
                .map_err(db)?;
            result
        } else {
            let raw: String = sqlx::query_scalar(
                "SELECT result FROM cohesive_activity_inbox
                WHERE work_key=$1 AND payload_hash=$2 AND result IS NOT NULL",
            )
            .bind(self.key())
            .bind(hash)
            .fetch_optional(&mut *tx)
            .await
            .map_err(db)?
            .ok_or("conflicting activity payload or incomplete inbox")?;
            let saved: ActivityResult = restore(raw.as_bytes())?;
            self.map_result(saved.clone())?;
            saved
        };
        tx.commit().await.map_err(db)?;
        Ok(result)
    }
}
