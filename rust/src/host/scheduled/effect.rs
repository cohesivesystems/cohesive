//! Leases and retry metadata are operational state. Only verified business
//! outcomes enter the Lean schedule, never transport failures.
use super::*;
use serde::Serialize;

/// The contract pair is the declared identifier and semantic revision.
#[derive(Debug)]
pub enum Effect<'a> {
    /// Invoke a request handler.
    Request {
        /// Versioned request contract.
        contract: (&'a str, u64),
        /// Admitted request fields.
        input: &'a serde_json::Map<String, Value>,
        /// Compensation scope.
        scope: &'a str,
        /// Expected receipt identity and revision.
        receipt_schema: (&'a str, u64),
    },
    /// Deliver a transition event.
    EmitEvent {
        /// Versioned event contract.
        contract: (&'a str, u64),
        /// Recorded event body.
        payload: &'a Value,
    },
    /// Publish a settled receipt.
    Publish {
        /// Versioned publication contract.
        contract: (&'a str, u64),
        /// Opaque receipt from settlement.
        receipt: &'a str,
    },
    /// Run a compensating child.
    Compensate {
        /// Child process identity.
        process: (&'a str, u64),
        /// Compensation contract.
        contract: (&'a str, u64),
        /// Scope being corrected.
        scope: &'a str,
        /// Original confirmed receipt.
        receipt: &'a str,
    },
}

/// Confirmed domain results. A timeout is never a refusal.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum EffectResult {
    /// Confirmed acceptance with an opaque receipt.
    Accepted(String),
    /// Accepted request with an independently typed public value.
    Replied {
        /// Opaque settlement receipt.
        receipt: String,
        /// Typed public response.
        value: Value,
    },
    /// Confirmed refusal.
    Refused,
    /// Publication acknowledged.
    Published,
    /// Correction succeeded.
    Compensated,
    /// Correction explicitly rejected.
    CompensationRejected,
}

type NamedEvent = crate::plan::runtime::NamedEvent<String, Value>;

// Keep historical schedule inbox fingerprints byte-for-byte stable.
#[derive(Debug, Serialize)]
#[serde(untagged)]
enum Payload {
    Scheduled(Pending),
    Emitted { key: String, event: NamedEvent },
}

/// A worker cannot change the operation, instance or lease generation.
#[derive(Debug, Serialize)]
pub struct EffectLease {
    instance: String,
    revision: String,
    fence: i64,
    attempt: i32,
    work: Payload,
}

impl EffectLease {
    /// Pinned application revision.
    pub fn revision(&self) -> &str {
        &self.revision
    }
    pub(crate) fn emitted(
        instance: String,
        revision: String,
        key: String,
        attempt: i32,
        event: NamedEvent,
    ) -> Self {
        Self {
            instance,
            revision,
            fence: i64::from(attempt),
            attempt,
            work: Payload::Emitted { key, event },
        }
    }
    pub(crate) fn serial(
        instance: String,
        revision: String,
        key: &str,
        attempt: i32,
        work: Pending,
    ) -> Result<Self> {
        if !matches!(&work,Pending::Request{key:k,..}|Pending::Event{key:k,..} if k==key) {
            return Err("invalid serial delivery".into());
        }
        Ok(Self {
            instance,
            revision,
            fence: i64::from(attempt),
            attempt,
            work: Payload::Scheduled(work),
        })
    }
    fn scheduled(&self) -> Result<&Pending> {
        match &self.work {
            Payload::Scheduled(p) => Ok(p),
            Payload::Emitted { .. } => Err("expected workflow effect".into()),
        }
    }
    /// Owning invocation identity.
    pub fn instance(&self) -> &str {
        &self.instance
    }
    /// Lease generation required for settlement.
    pub fn fence(&self) -> i64 {
        self.fence
    }
    /// Current delivery attempt.
    pub fn attempt(&self) -> i32 {
        self.attempt
    }
    /// Supply this key to the receiver on every invocation, including recovery.
    pub fn key(&self) -> &str {
        let work = match &self.work {
            Payload::Emitted { key, .. } => return key,
            Payload::Scheduled(work) => work,
        };
        match work {
            Pending::Request { key, .. }
            | Pending::Child { key, .. }
            | Pending::Event { key, .. } => key,
            Pending::Signal { .. } => unreachable!("waits are never leased"),
        }
    }
    /// Inspect the requested operation.
    pub fn effect(&self) -> Effect<'_> {
        let work = match &self.work {
            Payload::Emitted { event, .. } => {
                return Effect::EmitEvent {
                    contract: (&event.r#type, event.revision),
                    payload: &event.payload,
                };
            }
            Payload::Scheduled(work) => work,
        };
        match work {
            Pending::Request {
                request,
                input,
                scope,
                receipt_schema,
                ..
            } => Effect::Request {
                contract: request.effect_contract(),
                input,
                scope,
                receipt_schema: receipt_schema.effect_contract(),
            },
            Pending::Event { event, receipt, .. } => Effect::Publish {
                contract: event.effect_contract(),
                receipt,
            },
            Pending::Child {
                child,
                contract,
                receipt,
                scope,
                ..
            } => Effect::Compensate {
                process: child.effect_contract(),
                contract: contract.effect_contract(),
                receipt,
                scope,
            },
            Pending::Signal { .. } => unreachable!("waits are never leased"),
        }
    }

    fn action(&self, plan: &Schedule, result: EffectResult) -> Result<Action> {
        if self.scheduled().is_err() || self.revision != plan.revision {
            return Err("wrong effect revision".into());
        }
        self.map_result(result)
    }

    pub(crate) fn map_result(&self, result: EffectResult) -> Result<Action> {
        if matches!(self.work, Payload::Emitted { .. }) {
            return (result == EffectResult::Published)
                .then_some(Action::Published)
                .ok_or("expected publication".into());
        }
        Ok(match (self.scheduled()?, result) {
            (
                Pending::Request {
                    accept,
                    reply: Some(shape),
                    ..
                },
                EffectResult::Replied { receipt, value },
            ) if !receipt.is_empty() && receipt.len() <= 4096 && !receipt.contains('\0') => {
                shape.decode_reply(&value)?;
                Action::Replied {
                    case: accept.clone(),
                    receipt,
                    value,
                }
            }
            (
                Pending::Request {
                    accept,
                    reply: None,
                    ..
                },
                EffectResult::Accepted(token),
            ) if !token.is_empty() => Action::Settle {
                case: accept.clone(),
                receipt: Some(token),
            },
            (Pending::Request { refuse, .. }, EffectResult::Refused) => Action::Settle {
                case: refuse.clone(),
                receipt: None,
            },
            (Pending::Event { .. }, EffectResult::Published) => Action::Published,
            (Pending::Child { returned, .. }, EffectResult::Compensated) => {
                Action::Finalize(returned.clone())
            }
            (Pending::Child { failed, .. }, EffectResult::CompensationRejected) => {
                Action::Finalize(failed.clone())
            }
            _ => return Err("result does not match the leased effect".into()),
        })
    }
}

/// Current queue disposition. Reconciliation requires independent evidence
/// of the receiver's result before completing the parked operation.
#[derive(Debug)]
pub enum EffectState {
    /// Available for acquisition.
    Ready,
    /// Owned by a worker.
    Leased,
    /// Waiting for retry eligibility.
    Backoff,
    /// Parked for explicit reconciliation.
    Reconcile {
        /// Lease identifying the parked operation.
        lease: Box<EffectLease>,
        /// Last recorded failure code if present.
        code: Option<String>,
    },
}

fn pending(mut status: ScheduleStatus, key: &str) -> Result<Pending> {
    let (expected, _) = work(&status)?.effect.ok_or("missing effect")?;
    if expected != key {
        return Err("invalid work index".into());
    }
    let index = status
        .pending
        .iter()
        .position(|p| !matches!(p, Pending::Signal { .. }))
        .ok_or("missing effect")?;
    Ok(status.pending.swap_remove(index))
}

impl PostgresSchedule {
    /// Lease one eligible effect. Pre-schedule recovery from worker loss in
    /// the same transaction, relative to lease expiry on the database clock.
    /// # Errors
    /// Rejects invalid lease times, inconsistent work and storage errors.
    pub async fn claim_effect(&self, lease_ms: i32) -> Result<Option<EffectLease>> {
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
        Ok(Some(EffectLease {
            instance,
            revision: self.plan.revision.clone(),
            fence,
            attempt,
            work: Payload::Scheduled(work),
        }))
    }

    /// Commit a confirmed response. Exact duplicates return the current state.
    /// # Errors
    /// Rejects mismatched, stale or conflicting completions and storage failures.
    pub async fn complete_effect(
        &self,
        lease: &EffectLease,
        result: EffectResult,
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
    pub async fn fail_effect(&self, lease: &EffectLease, code: &str) -> Result<Option<i32>> {
        if !self.plan.managed()
            || lease.revision != self.plan.revision
            || code.is_empty()
            || code.len() > 128
            || code.contains('\0')
        {
            return Err("invalid effect policy, revision or failure code".into());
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
                return Err("conflicting effect failure".into());
            }
            return Ok(delay);
        }
        self.check_lease(&mut tx, id, lease.fence).await?;
        let delay = self
            .plan
            .next_delay(lease.scheduled()?, lease.attempt, Some(code))?;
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
    pub async fn effect_state(&self, id: &str) -> Result<Option<EffectState>> {
        let mut tx = self.pool.begin().await.map_err(db)?;
        let j = self.read(&mut tx, id).await?;
        type EffectRow = (String, i32, i64, bool, bool, bool, Option<String>);
        let row: Option<EffectRow> = sqlx::query_as(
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
            EffectState::Leased
        } else if stopped {
            EffectState::Reconcile {
                lease: Box::new(EffectLease {
                    instance: id.into(),
                    revision: self.plan.revision.clone(),
                    attempt,
                    fence,
                    work: Payload::Scheduled(work),
                }),
                code,
            }
        } else if delayed {
            EffectState::Backoff
        } else {
            EffectState::Ready
        };
        tx.commit().await.map_err(db)?;
        Ok(Some(state))
    }

    /// Trusted operator path. Obtain the result from the receiver by key
    /// before using this method. It never invokes the receiver.
    /// # Errors
    /// Rejects active work, changed fences, conflicting results and storage errors.
    pub async fn reconcile_effect(
        &self,
        lease: &EffectLease,
        result: EffectResult,
    ) -> Result<Value> {
        let action = lease.action(&self.plan, result)?;
        self.finish_action(lease.instance(), lease.fence, action, true)
            .await
    }
}

impl EffectLease {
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
        handler: impl AsyncFnOnce(&mut PgConnection) -> Result<EffectResult>,
    ) -> Result<EffectResult> {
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
            .ok_or("conflicting effect payload or incomplete inbox")?;
            let saved: EffectResult = restore(raw.as_bytes())?;
            self.map_result(saved.clone())?;
            saved
        };
        tx.commit().await.map_err(db)?;
        Ok(result)
    }
}
