//! PostgreSQL journal for finite serial workflows. One deployment owns one
//! admission namespace and one active dispatcher. An admitted input and the
//! deployment pin determine every task address. The journal retains task decisions and
//! confirmed external outcomes. Progress is durable before the interpreter moves
//! beyond an unscoped task or an entire transaction block.
#[cfg(unix)]
mod cancellation;
#[cfg(unix)]
mod children;
use super::{
    Action, Execution, Json, PgPool, Postgres, PostgresApplication, Result, TaskError, TaskResult,
    Transaction, database, object,
};
#[cfg(unix)]
use crate::plan::application::SerialExit;
use sqlx::types::Json as Payload;
use std::sync::atomic::{AtomicUsize, Ordering};

use crate::{host::storage::opaque, plan::journal::SerialObservation};

pub(super) async fn install(tx: &mut Transaction<'_, Postgres>) -> Result<()> {
    sqlx::query(
        "ALTER TABLE cohesive.invocations
        ADD COLUMN request_id text COLLATE \"C\" NOT NULL,
        ADD COLUMN arrival bigint GENERATED ALWAYS AS IDENTITY,
        ADD COLUMN history jsonb NOT NULL DEFAULT '[]',
        ADD COLUMN failed boolean NOT NULL DEFAULT false,
        ADD CHECK (NOT failed OR outcome IS NULL)",
    )
    .execute(&mut **tx)
    .await
    .map_err(database)?;
    sqlx::query(include_str!("recovery/cancellation.sql"))
        .execute(&mut **tx)
        .await
        .map_err(database)?;
    Ok(())
}

// A matching deployment pin cannot substitute for a live journal. Keep
// inspection read-only even when the database has not been provisioned.
pub(super) async fn installed(tx: &mut Transaction<'_, Postgres>) -> Result<bool> {
    sqlx::query_scalar(
        "SELECT count(*) = 6 FROM pg_catalog.pg_attribute
         WHERE attrelid=to_regclass('cohesive.invocations') AND attnotnull AND NOT attisdropped
           AND ((attname='request_id' AND atttypid='text'::regtype)
             OR (attname='arrival' AND atttypid='bigint'::regtype AND attidentity='a')
             OR (attname='history' AND atttypid='jsonb'::regtype)
             OR (attname='cancel_state' AND atttypid='text'::regtype)
             OR (attname='cancellation' AND atttypid='jsonb'::regtype)
             OR (attname='failed' AND atttypid='boolean'::regtype))",
    )
    .fetch_one(&mut **tx)
    .await
    .map_err(database)
}

/// The durable admission transaction always checks identity before capacity.
pub enum Admission {
    /// Stable polling identity, including for a retry after a lost reply.
    Accepted(String),
    /// The request ID already names different input or a different method.
    Conflict,
    /// All retained slots are occupied. Existing requests still replay.
    Full,
}

/// Retained business results and engine failures have distinct meanings.
pub enum WorkflowStatus {
    /// The scheduler can resume this invocation.
    Pending,
    /// A durable cancellation command is awaiting closure or acknowledgement.
    Cancelling,
    /// All propagated children and any required finalizer have settled.
    Cancelled,
    /// Includes business rejections.
    Completed(String),
    /// The interpreter reached an authored failure exit.
    Failed,
}

/// One walk owns this cursor. A recurrence gives each pass separate slots.
/// A bounded fork appends decisions in branch order.
pub(super) struct Replay {
    saved: Vec<SerialObservation>,
    next: AtomicUsize,
}

impl Replay {
    pub(super) fn current(&self) -> Option<&SerialObservation> {
        self.saved.get(self.next.load(Ordering::Relaxed))
    }

    pub(super) fn advance(&self) {
        self.next.fetch_add(1, Ordering::Relaxed);
    }

    // The same compare-and-append fences both an ordinary observation
    // and an entire atomic block on the connection that owns its writes.
    pub(super) async fn append(
        &self,
        executor: impl sqlx::PgExecutor<'_>,
        instance: &str,
        record: SerialObservation,
    ) -> Result<()> {
        self.append_batch(executor, instance, &[record]).await
    }

    async fn append_batch(
        &self,
        executor: impl sqlx::PgExecutor<'_>,
        instance: &str,
        records: &[SerialObservation],
    ) -> Result<()> {
        let index = self.next.load(Ordering::Relaxed);
        let written = sqlx::query("UPDATE cohesive.invocations
            SET history = history || $3::jsonb
            WHERE instance=$1 AND jsonb_array_length(history)=$2 AND outcome IS NULL AND NOT failed")
            .bind(instance).bind(index as i64).bind(Payload(records))
            .execute(executor).await.map_err(database)?;
        if written.rows_affected() != 1 {
            return Err("concurrent workflow progress".into());
        }
        Ok(())
    }

    /// Reuse the exact ordered slots of a completed round. A partial round
    /// cannot come from our atomic append and must not authorize new work.
    pub(super) async fn round(
        &self,
        pool: &PgPool,
        instance: &str,
        slots: &[usize],
        action: impl Future<Output = TaskResult<Vec<bool>>> + Send,
    ) -> TaskResult<Vec<bool>> {
        let index = self.next.load(Ordering::Relaxed);
        let decisions = if self.current().is_some() {
            let records = self
                .saved
                .get(index..index + slots.len())
                .ok_or_else(|| TaskError::Deferred("incomplete fork round".into()))?;
            if records.iter().zip(slots).any(|(entry, slot)| {
                entry.slot != *slot || entry.scope.is_some() || entry.value.is_some()
            }) {
                return Err(TaskError::Deferred(
                    "fork round diverged from pinned program".into(),
                ));
            }
            records.iter().map(|r| r.passed).collect()
        } else {
            let decisions = action.await?;
            if decisions.len() != slots.len() {
                return Err(TaskError::Deferred("missing fork decision".into()));
            }
            let records: Vec<_> = slots
                .iter()
                .zip(&decisions)
                .map(|(&slot, &passed)| SerialObservation {
                    value: None,
                    slot,
                    passed,
                    scope: None,
                })
                .collect();
            self.append_batch(pool, instance, &records).await?;
            decisions
        };
        self.next.fetch_add(slots.len(), Ordering::Relaxed);
        Ok(decisions)
    }

    // Never poll the read/command future on replay. A missing row records
    // absence. A rejected command still has a receipt with applied=false.
    pub(super) async fn capture(
        &self,
        pool: &PgPool,
        instance: &str,
        slot: usize,
        action: impl Future<Output = TaskResult<Option<Json>>> + Send,
    ) -> TaskResult<Option<Json>> {
        let value = if let Some(saved) = self.current() {
            if saved.slot != slot || saved.scope.is_some() || saved.passed != saved.value.is_some()
            {
                return Err(TaskError::Deferred("divergent result history".into()));
            }
            saved.value.clone()
        } else {
            let value = action.await?;
            self.append(
                pool,
                instance,
                SerialObservation {
                    slot,
                    passed: value.is_some(),
                    value: value.clone(),
                    scope: None,
                },
            )
            .await?;
            value
        };
        self.advance();
        Ok(value)
    }

    pub(super) async fn observe(
        &self,
        pool: &PgPool,
        instance: &str,
        slot: usize,
        action: impl Future<Output = TaskResult<bool>> + Send,
    ) -> TaskResult<bool> {
        // The final compare-and-set counts committed observations. A task
        // failing before its effect never consumes a position.
        if let Some(saved) = self.current() {
            if saved.slot != slot || saved.scope.is_some() || saved.value.is_some() {
                return Err(TaskError::Deferred(
                    "workflow observation diverged from pinned program".into(),
                ));
            }
            self.advance();
            return Ok(saved.passed);
        }

        // If the process dies after an entity commit but before this append,
        // invoke reuses the atomic (instance, slot) receipt on the next walk.
        let passed = action.await?;
        self.append(
            pool,
            instance,
            SerialObservation {
                value: None,
                slot,
                passed,
                scope: None,
            },
        )
        .await?;
        self.advance();
        Ok(passed)
    }
}

// Record before contacting either authority. This row is an immutable intent,
// never evidence that the command succeeded. Only its owner's receipt can
// resolve an ambiguous write. The deployment pin fixes revisions, resource
// names and partition functions, so root + key determine the point route.
pub(super) async fn install_intents(tx: &mut Transaction<'_, Postgres>) -> Result<()> {
    sqlx::query(
        r#"CREATE TABLE cohesive.command_intents (
            instance text COLLATE "C" NOT NULL, step bigint NOT NULL,
            root text COLLATE "C" NOT NULL, key text COLLATE "C" NOT NULL,
            operation text COLLATE "C" NOT NULL, payload jsonb NOT NULL,
            PRIMARY KEY(instance,step))"#,
    )
    .execute(&mut **tx)
    .await
    .map_err(database)?;
    Ok(())
}

impl PostgresApplication {
    pub(super) async fn claim_intent(&self, req: &super::Request<'_>) -> Result<()> {
        let id = req.occurrence;
        let inserted = sqlx::query(
            "INSERT INTO cohesive.command_intents(instance,step,root,key,operation,payload)
             VALUES ($1,$2,$3,$4,$5,$6) ON CONFLICT DO NOTHING",
        )
        .bind(id.instance)
        .bind(id.step)
        .bind(req.root)
        .bind(req.key)
        .bind(req.operation)
        .bind(&req.payload)
        .execute(&self.pool)
        .await
        .map_err(database)?;
        if inserted.rows_affected() == 0 {
            let (root, key, operation, payload): (String, String, String, Json) = sqlx::query_as(
                "SELECT root,key,operation,payload FROM cohesive.command_intents
                 WHERE instance=$1 AND step=$2",
            )
            .bind(id.instance)
            .bind(id.step)
            .fetch_one(&self.pool)
            .await
            .map_err(database)?;
            if root != req.root || key != req.key {
                return Err("operation occurrence reused with different authority".into());
            }
            if operation != req.operation || payload != req.payload {
                return Err("operation occurrence reused with different intent".into());
            }
        }
        Ok(())
    }

    /// Whether the pinned deployment retains admission and requires a dispatcher.
    pub fn automatic_recovery(&self) -> bool {
        self.deployment
            .as_ref()
            .is_some_and(super::Binding::uses_journal)
    }

    /// Admit one logical request. A successful response survives host restart.
    /// Retry an uncertain acknowledgment with exactly the same key and input.
    /// # Errors
    /// Rejects invalid inputs, unsupported profiles and database failures.
    pub async fn admit_workflow(
        &self,
        method: &str,
        request: &str,
        input: Json,
    ) -> Result<Admission> {
        self.admit_at(self.app.method(method)?, method, request, input)
            .await
    }

    pub(super) async fn admit_at(
        &self,
        operation: usize,
        method: &str,
        request: &str,
        input: Json,
    ) -> Result<Admission> {
        if !self.automatic_recovery() || !opaque(request) {
            return Err("expected durable deployment and nonempty request identity".into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        // Scope public keys separately when this store also admits private
        // flows. Adding/removing flows changes the installation pin.
        let external;
        let request = if self
            .deployment
            .as_ref()
            .is_some_and(|b| !b.flows.is_empty() || b.participant.is_some())
        {
            external = format!("public:{request}");
            &external
        } else {
            request
        };
        let admission = self
            .admit_in(&mut tx, operation, method, request, input)
            .await?;
        tx.commit().await.map_err(database)?;
        Ok(admission)
    }

    /// Join an existing delivery transaction. Both callers validate the
    /// exact workflow input first and share the same retained capacity.
    pub(super) async fn admit_in(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        operation: usize,
        method: &str,
        request: &str,
        input: Json,
    ) -> Result<Admission> {
        let Action::Workflow(w) = &self.app.ops[operation].action else {
            return Err("expected workflow".into());
        };
        let _bound = w.bind(&self.app, object(input.clone())?)?;
        #[cfg(unix)]
        if self.has_suspensions() {
            let bound: bool = sqlx::query_scalar(
                "SELECT EXISTS(SELECT FROM cohesive.effect_binding WHERE model=$1)",
            )
            .bind(&self.app.revision)
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
            if !bound {
                return Err("install effect policy before admission".into());
            }
        }
        let capacity = self
            .deployment
            .as_ref()
            .expect("automatic deployment")
            .infrastructure
            .admission
            .capacity;
        // Serialize admission alone on the singleton deployment row. At Read
        // Committed the next statement sees a preceding admitter's commit.
        // A bounded scan avoids imposing a B-tree key size on HTTP IDs.
        sqlx::query_scalar::<_, Json>("SELECT pin FROM cohesive.deployment FOR UPDATE")
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
        let prior: Option<(String, String, Json)> = sqlx::query_as(
            "SELECT instance,workflow,input FROM cohesive.invocations WHERE request_id=$1",
        )
        .bind(request)
        .fetch_optional(&mut **tx)
        .await
        .map_err(database)?;
        let admission = if let Some((id, workflow, args)) = prior {
            if workflow == method && args == input {
                Admission::Accepted(id)
            } else {
                Admission::Conflict
            }
        } else {
            #[cfg(unix)]
            if let Some(hi) = _bound.last_deadline()? {
                let now = super::waits::now_ms(tx).await?;
                if hi > now + 86_400_000 {
                    return Err("deadline must be positive and within 24 hours".into());
                }
            }
            let used: i64 = sqlx::query_scalar(
                "SELECT count(*) FROM cohesive.invocations WHERE request_id<>''",
            )
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
            if used as u64 >= capacity {
                Admission::Full
            } else {
                let id = sqlx::query_scalar(
                    "INSERT INTO cohesive.invocations
                    (instance,workflow,input,request_id) VALUES (gen_random_uuid()::text,$1,$2,$3)
                    RETURNING instance",
                )
                .bind(method)
                .bind(input)
                .bind(request)
                .fetch_one(&mut **tx)
                .await
                .map_err(database)?;
                Admission::Accepted(id)
            }
        };
        Ok(admission)
    }

    /// Read the retained result without rescheduling or repeating work.
    /// # Errors
    /// Storage faults are separate from an engine failure or unknown ID.
    pub async fn workflow_status(&self, instance: &str) -> Result<Option<WorkflowStatus>> {
        self.status_for(instance, None).await
    }

    pub(super) async fn status_for(
        &self,
        instance: &str,
        binding: Option<&str>,
    ) -> Result<Option<WorkflowStatus>> {
        if !self.automatic_recovery() {
            return Err("expected durable admission".into());
        }
        let row: Option<(Option<String>, bool, String)> =
            sqlx::query_as("SELECT outcome, failed, cancel_state FROM cohesive.invocations WHERE instance=$1 AND request_id<>'' AND ($2::text IS NULL OR workflow=$2)")
                .bind(instance)
                .bind(binding)
                .fetch_optional(&self.pool)
                .await
                .map_err(database)?;
        Ok(row.map(|(outcome, failed, state)| match state.as_str() {
            "cancelled" => WorkflowStatus::Cancelled,
            "requested" | "active" => WorkflowStatus::Cancelling,
            _ => match (outcome, failed) {
                (_, true) => WorkflowStatus::Failed,
                (Some(value), false) => WorkflowStatus::Completed(value),
                (None, false) => WorkflowStatus::Pending,
            },
        }))
    }

    // Ordinal zero is the workflow's own effect journal. A history index
    // ties each result to exactly the task prefix that issued the call.
    #[cfg(unix)]
    async fn activate_serial<'a>(
        &self,
        instance: &str,
        args: &crate::plan::Object,
        request: &crate::plan::application::Request<'a>,
        replay: &Replay,
        reconcile: Option<&str>,
        barrier: bool,
    ) -> TaskResult<Option<SerialExit<'a>>> {
        use crate::plan::{
            application::{Activation, MAX_BLOCKS, Saved, Serial},
            journal::Pending,
        };
        let rows = sqlx::query_as::<_, (i64, i64, Json, Json, Option<bool>, String)>(
            "SELECT step,history_index,event,resolution,enabled,effect FROM cohesive.effect_outbox
                WHERE instance=$1 AND ordinal=0 AND done ORDER BY step LIMIT $2",
        )
        .bind(instance)
        .bind((MAX_BLOCKS + 1) as i64)
        .fetch_all(&self.pool)
        .await
        .map_err(database)?;
        let mut effects = Vec::new();
        let mut last_response: Option<u64> = None;
        let mut switched = false;
        for (step, prefix, mut work, action, enabled, registration) in rows {
            if step != effects.len() as i64 {
                return Err(TaskError::Deferred("missing serial effect".into()));
            }
            let prefix = usize::try_from(prefix).map_err(|_| "bad history index".to_owned())?;
            effects.push((
                prefix,
                match enabled {
                    Some(flag) => Saved::Wait(
                        serde_json::from_value(work).map_err(|e| e.to_string())?,
                        flag,
                        serde_json::from_value(action).map_err(|e| e.to_string())?,
                    ),
                    None if work == "repeatAcrossActivation" => {
                        if prefix > replay.saved.len() {
                            return Err(TaskError::Deferred("divergent recurrence history".into()));
                        }
                        Saved::Repeat(action)
                    }
                    None if work.get("protocolTurn").is_some() => {
                        use crate::plan::conversation::{self, Intent, Observation};
                        let sent: Box<Intent> = conversation::exact(&work["protocolTurn"])?;
                        if sent.registration()?.registration != registration
                            || last_response.is_some_and(|position| {
                                position.checked_add(1) != Some(sent.ticket.position)
                            })
                        {
                            return Err(TaskError::Deferred("participant.invalidTurn".into()));
                        }
                        let response: Option<Box<Observation>> = conversation::exact(&action)?;
                        last_response = response.as_ref().map(|o| o.ticket.position);
                        Saved::Turn { sent, response }
                    }
                    None if work == "sendExchange" => {
                        let (contract, payload) =
                            serde_json::from_value(action).map_err(|e| e.to_string())?;
                        Saved::Protocol(contract, payload)
                    }
                    None if work.get("exchange").is_some() => {
                        if barrier && action["timeout"] == true {
                            return Err(TaskError::Terminal("unresolved group receipt".into()));
                        }
                        let switch = switched || reconcile == Some(registration.as_str());
                        let request: crate::plan::application::OutboundMessage =
                            serde_json::from_value(work["exchange"].take())
                                .map_err(|e| e.to_string())?;
                        if switch {
                            if !request.reconcilable || work.get("normalRoute").is_some() {
                                return Err(TaskError::Deferred(
                                    "invalid cancellation emission".into(),
                                ));
                            }
                            switched = true;
                        } else if !barrier
                            && request.reconcilable
                            && work.get("normalRoute").is_none()
                        {
                            if reconcile.is_some() {
                                return Err(TaskError::Deferred("unrouted prior exchange".into()));
                            }
                            if !self.claim_normal_route(instance, &registration).await? {
                                return Ok(None);
                            }
                        }
                        Saved::Exchange(
                            Box::new(request),
                            work["issued"]
                                .as_i64()
                                .ok_or("missing request start".to_owned())?,
                            work["withinMs"]
                                .as_u64()
                                .ok_or("missing request budget".to_owned())?,
                            action,
                            switch,
                        )
                    }
                    None if work == "sendSignal" => {
                        Saved::Send(serde_json::from_value(action).map_err(|e| e.to_string())?)
                    }
                    None if work == "inboundReply" => Saved::Reply(action),
                    None if work.get("eventScope").is_some() => Saved::Scope(
                        serde_json::from_value(work["eventScope"].take())
                            .map_err(|e| e.to_string())?,
                        serde_json::from_value(action).map_err(|e| e.to_string())?,
                    ),
                    None if work.get("awaitMatch").is_some() => Saved::Match(
                        serde_json::from_value(work["awaitMatch"].take())
                            .map_err(|e| e.to_string())?,
                        registration,
                        serde_json::from_value(action).map_err(|e| e.to_string())?,
                    ),
                    None => Saved::Call(
                        serde_json::from_value(work).map_err(|e| e.to_string())?,
                        serde_json::from_value(action).map_err(|e| e.to_string())?,
                    ),
                },
            ));
        }
        if reconcile.is_some() && !switched {
            return Err(TaskError::Deferred(
                "missing cancellation settlement".into(),
            ));
        }
        let position = || replay.next.load(Ordering::Relaxed);
        let journal = Serial {
            instance,
            input: args,
            saved: &effects,
            recorded: replay.saved.len(),
            child: &|slot| {
                let item = replay.current().ok_or("missing child observation")?;
                if item.slot != slot || !item.passed || item.scope.is_some() {
                    return Err("unexpected child observation".into());
                }
                let value = item.value.clone().ok_or("missing child resolution")?;
                replay.advance();
                Ok(value)
            },
            position: &position,
        };
        let activation = request
            .resume_serial(
                &self.app,
                &Execution(self, instance, Some(replay)),
                &|i, args| async move { Ok(self.acquire(i, args).await?) },
                &TaskError::Deferred,
                journal,
            )
            .await;
        match activation {
            // The committed round itself is the checkpoint. No external wait.
            Ok(Activation::Unresolved) => Err(TaskError::Terminal(
                "request unresolved at cancellation deadline".into(),
            )),
            Ok(Activation::Yield) => Ok(None),
            Ok(Activation::Compensation(levels)) => {
                Box::pin(self.drive_scope(instance, replay, &levels)).await?;
                Ok(None)
            }
            Ok(Activation::Children(round)) => {
                Box::pin(self.drive_children(instance, replay, &round)).await?;
                Ok(None)
            }
            Ok(
                cut @ (Activation::Protocol(_)
                | Activation::Exchange(..)
                | Activation::Repeat(_)
                | Activation::Reply(_)
                | Activation::Send(_)),
            ) => {
                use super::selection::Publication;
                if position() < replay.saved.len() {
                    return Err(TaskError::Deferred(
                        "workflow observation past internal cut".into(),
                    ));
                }
                let publication = match &cut {
                    Activation::Protocol(send) => Publication::Protocol(send, last_response),
                    Activation::Exchange(s, ms) => Publication::Exchange(s, *ms, reconcile),
                    Activation::Repeat(value) => Publication::Repeat(value),
                    Activation::Reply(envelope) => Publication::Reply(envelope),
                    Activation::Send(signal) => Publication::Signal(signal),
                    _ => unreachable!(),
                };
                self.publish_step(instance, effects.len(), position(), publication)
                    .await?;
                Ok(None)
            }
            Ok(cut @ (Activation::Match(_) | Activation::Scope(_))) => {
                use super::selection::Registration;
                let plan = match cut {
                    Activation::Match(plan) => Registration::AwaitMatch(plan),
                    Activation::Scope(scope) => Registration::EventScope(scope),
                    _ => unreachable!(),
                };
                if position() < replay.saved.len() {
                    return Err(TaskError::Deferred(
                        "workflow observation past match".into(),
                    ));
                }
                self.register_match(instance, effects.len(), position(), plan)
                    .await?;
                Ok(None)
            }
            Ok(Activation::Wait(wait, enabled)) => {
                if position() < replay.saved.len() {
                    return Err(TaskError::Deferred("workflow observation past wait".into()));
                }
                self.register_wait(instance, effects.len(), position(), wait, enabled)
                    .await?;
                Ok(None)
            }
            Ok(Activation::Suspend(work)) => {
                if position() < replay.saved.len() {
                    return Err(TaskError::Deferred(
                        "workflow observation past suspension".into(),
                    ));
                }
                let key = match work.as_ref() {
                    Pending::Event { key, .. } | Pending::Request { key, .. } => key,
                    _ => return Err(TaskError::Deferred("unsupported suspension".into())),
                };
                let insert = "INSERT INTO cohesive.effect_outbox
                    (instance,step,ordinal,effect,event,history_index,expires_at)
                    SELECT instance,$2,0,$3,$4,$5,statement_timestamp()+interval '24 hours'
                    FROM cohesive.invocations WHERE instance=$1 AND outcome IS NULL AND NOT failed
                    AND jsonb_array_length(history)=$5::bigint ON CONFLICT DO NOTHING";
                let inserted = sqlx::query(insert)
                    .bind(instance)
                    .bind(effects.len() as i64)
                    .bind(key)
                    .bind(serde_json::json!(work))
                    .bind(position() as i64)
                    .execute(&self.pool)
                    .await
                    .map_err(database)?;
                if inserted.rows_affected() != 1 {
                    return Err(TaskError::Deferred("concurrent suspension".into()));
                }
                Ok(None)
            }
            Ok(Activation::Finished(exit)) => Ok(Some(exit)),
            Err(error) => Err(error),
        }
    }

    pub(super) fn workflow_slot(&self, method: &str) -> Result<usize> {
        // Resolve only the exact recorded binding. HTTP does not require
        // a JSON Lines alias. The linker rejects dispatch-key collisions.
        if let Some(binding) = &self.deployment {
            if let Some(flow) = binding.workflow_flow(method) {
                return Ok(flow.sink.operation);
            }
            if let Some(slot) = binding
                .participant
                .as_ref()
                .and_then(|p| p.workflow(method))
            {
                return Ok(slot);
            }
        }
        self.app
            .routes
            .iter()
            .find(|r| !r.get && r.admission().is_some_and(|p| p.key == method))
            .map_or_else(|| self.app.method(method), |r| Ok(r.operation))
    }

    /// Resume the oldest runnable invocation. Call from one active worker.
    /// Returns false if idle. Completion and public result publication share a write.
    /// Definitive task failures retain Failed and allow the next dispatch.
    /// # Errors
    /// A failed observation or storage call leaves the invocation pending.
    /// The caller should retry with backoff. No later command runs on that walk.
    pub async fn dispatch_pending(&self) -> Result<bool> {
        if !self.automatic_recovery() {
            return Err("expected durable admission".into());
        }
        let select = "SELECT instance,workflow,input,history,cancel_state,cancellation->>'reconcile' FROM cohesive.invocations
             WHERE outcome IS NULL AND NOT failed AND cancel_state IN ('none','requested')
             ORDER BY (cancel_state='requested') DESC,arrival LIMIT 1";
        #[cfg(unix)]
        let select = if self.has_suspensions() {
            self.wake_due().await?;
            // External call timeouts are engine failures. They cannot prove a receiver refused.
            if sqlx::query(
                "UPDATE cohesive.invocations i SET failed=true
                WHERE i.outcome IS NULL AND NOT i.failed AND i.cancel_state='none' AND EXISTS
                (SELECT FROM cohesive.effect_outbox q WHERE q.instance=i.instance
                 AND ordinal=0 AND NOT done AND expires_at<=statement_timestamp() FOR UPDATE)",
            )
            .execute(&self.pool)
            .await
            .map_err(database)?
            .rows_affected()
                > 0
            {
                return Ok(true);
            }
            if self
                .app
                .ops
                .iter()
                .any(|op| matches!(&op.action,Action::Workflow(w) if w.owns_partitions))
            {
                include_str!("recovery/runnable.sql")
            } else {
                "SELECT instance,workflow,input,history,cancel_state,cancellation->>'reconcile' FROM cohesive.invocations i
                 WHERE outcome IS NULL AND NOT failed AND cancel_state<>'cancelled'
                 AND ((cancel_state='requested' AND NOT (cancellation ? 'reconcile')) OR NOT EXISTS
                 (SELECT FROM cohesive.effect_outbox q WHERE q.instance=i.instance AND ordinal=0
                  AND NOT done AND (i.cancel_state<>'active' OR expires_at>statement_timestamp())))
                 ORDER BY (cancel_state='requested') DESC,arrival LIMIT 1"
            }
        } else {
            select
        };
        let next = sqlx::query_as::<
            _,
            (
                String,
                String,
                Json,
                Payload<Vec<SerialObservation>>,
                String,
                Option<String>,
            ),
        >(select)
        .fetch_optional(&self.pool)
        .await
        .map_err(database)?;
        let Some((instance, method, input, Payload(saved), state, reconcile)) = next else {
            return Ok(false);
        };
        let slot = self.workflow_slot(&method)?;
        let Action::Workflow(w) = &self.app.ops[slot].action else {
            return Err("missing durable workflow".into());
        };
        if state != "none" && state != "settling" && reconcile.is_none() {
            #[cfg(unix)]
            return self.advance_cancellation(&instance, slot).await;
            #[cfg(not(unix))]
            return Err("cancellation requires Unix".into());
        }
        let input = object(input)?;
        #[cfg(unix)]
        if w.owns_partitions && !saved.is_empty() {
            self.verify_children(&instance, &saved).await?;
        }
        #[cfg(unix)]
        let external = w.suspends().then(|| input.clone());
        let request = w.bind(&self.app, input)?;
        let replay = Replay {
            saved,
            next: AtomicUsize::new(0),
        };
        #[cfg(unix)]
        let resumed = if let Some(args) = external {
            match self
                .activate_serial(
                    &instance,
                    &args,
                    &request,
                    &replay,
                    reconcile.as_deref(),
                    false,
                )
                .await
            {
                Ok(None) => return Ok(true),
                Ok(Some(SerialExit::Record(..))) => {
                    return Err("record completion requires a child owner".into());
                }
                Ok(Some(SerialExit::Token(token, failed, _))) => Some(Ok(Some((token, failed)))),
                Err(err) => Some(Err(err)),
            }
        } else {
            None
        };
        #[cfg(not(unix))]
        let resumed = None;
        let result = if let Some(result) = resumed {
            result
        } else if !w.scopes.is_empty() {
            self.recover_scopes(&instance, &request, &replay).await
        } else {
            request
                .walk(
                    &self.app,
                    &Execution(self, &instance, Some(&replay)),
                    &|i, args| async move { Ok(self.acquire(i, args).await?) },
                    &TaskError::Deferred,
                )
                .await
        };
        let outcome = match result {
            // A rolled-back block has a typed business result, just as it
            // does under host-local execution.
            Ok(Some((value, failed))) => (!failed || !w.scopes.is_empty()).then_some(value),
            Ok(None) => return Err("missing workflow outcome".into()),
            Err(TaskError::Deferred(reason)) => return Err(reason),
            Err(TaskError::Terminal(reason)) => {
                eprintln!("terminal workflow task failure: {reason}");
                None
            }
        };
        let count = replay.next.into_inner();
        if count < replay.saved.len() {
            return Err("workflow observation past exit".into());
        }
        if let Some(emission) = reconcile {
            // Failure or an unresolved request cannot acknowledge cancellation.
            let failed = outcome.is_none();
            sqlx::query(
                "UPDATE cohesive.invocations SET failed=$3,
                cancel_state=CASE WHEN $3 THEN 'failed' ELSE 'cancelled' END
                WHERE instance=$1 AND cancel_state='requested' AND cancellation->>'reconcile'=$2
                AND jsonb_array_length(history)=$4 RETURNING instance",
            )
            .bind(&instance)
            .bind(emission)
            .bind(failed)
            .bind(count as i64)
            .fetch_one(&self.pool)
            .await
            .map_err(database)?;
            return Ok(true);
        }
        let written = sqlx::query("UPDATE cohesive.invocations SET outcome=$2,failed=$3
            WHERE instance=$1 AND outcome IS NULL AND NOT failed AND cancel_state='none' AND jsonb_array_length(history)=$4")
            .bind(&instance).bind(outcome).bind(outcome.is_none()).bind(count as i64)
            .execute(&self.pool).await.map_err(database)?;
        if written.rows_affected() != 1 {
            // An intent can win the row lock while this activation is running.
            if matches!(
                self.workflow_status(&instance).await?,
                Some(WorkflowStatus::Cancelling)
            ) {
                return Ok(true);
            }
            return Err("concurrent workflow completion".into());
        }
        Ok(true)
    }
}

#[cfg(test)]
#[tokio::test]
async fn pre_effect_failure_leaves_the_journal_cursor_at_the_committed_prefix() {
    let pool = sqlx::postgres::PgPoolOptions::new()
        .connect_lazy("postgres://localhost/unused")
        .unwrap();
    let replay = Replay {
        saved: vec![SerialObservation {
            value: None,
            slot: 2,
            passed: true,
            scope: None,
        }],
        next: AtomicUsize::new(0),
    };
    assert!(
        replay
            .observe(&pool, "test", 2, async { panic!("must replay") })
            .await
            .unwrap()
    );
    let error = replay
        .observe(&pool, "test", 3, async {
            Err(TaskError::Terminal("before command".into()))
        })
        .await
        .unwrap_err();
    assert!(matches!(error, TaskError::Terminal(_)));
    assert_eq!(replay.next.load(Ordering::Relaxed), 1);
    let error = replay
        .observe(&pool, "test", 3, async {
            Err("lost reply".to_string().into())
        })
        .await
        .unwrap_err();
    assert!(matches!(error, TaskError::Deferred(_)));
    assert_eq!(replay.next.into_inner(), 1);
}

#[cfg(test)]
#[tokio::test]
async fn fork_replay_is_atomic_and_never_polls_saved_tasks() {
    let pool = sqlx::postgres::PgPoolOptions::new()
        .connect_lazy("postgres://localhost/unused")
        .unwrap();
    let replay = Replay {
        saved: [(4, true), (7, false)]
            .into_iter()
            .map(|(slot, passed)| SerialObservation {
                value: None,
                slot,
                passed,
                scope: None,
            })
            .collect(),
        next: AtomicUsize::new(0),
    };
    for slots in [&[4, 7, 8][..], &[7, 4][..]] {
        assert!(
            replay
                .round(&pool, "id", slots, async {
                    panic!("invalid round was executed")
                })
                .await
                .is_err()
        );
        assert_eq!(replay.next.load(Ordering::Relaxed), 0);
    }
    assert_eq!(
        replay
            .round(&pool, "id", &[4, 7], async {
                panic!("replayed tasks ran twice")
            })
            .await
            .unwrap(),
        [true, false]
    );
    assert!(
        replay
            .round(&pool, "id", &[5], async {
                Err(TaskError::Deferred("lost response".into()))
            })
            .await
            .is_err()
    );
    assert_eq!(replay.next.load(Ordering::Relaxed), 2);
}

#[cfg(test)]
#[tokio::test]
async fn captured_false_is_present_and_replay_never_reissues_the_command() {
    let pool = sqlx::postgres::PgPoolOptions::new()
        .connect_lazy("postgres://localhost/unused")
        .unwrap();
    let replay = Replay {
        saved: vec![
            SerialObservation {
                slot: 2,
                passed: true,
                value: Some(Json::Bool(false)),
                scope: None,
            },
            SerialObservation {
                slot: 3,
                passed: false,
                value: None,
                scope: None,
            },
        ],
        next: AtomicUsize::new(0),
    };
    assert!(
        replay
            .observe(&pool, "test", 2, async { panic!("unexpected call") })
            .await
            .is_err()
    );
    assert_eq!(
        replay
            .capture(&pool, "test", 2, async { panic!("duplicate command") })
            .await
            .unwrap(),
        Some(Json::Bool(false))
    );
    assert_eq!(
        replay
            .capture(&pool, "test", 3, async { panic!("repeated query") })
            .await
            .unwrap(),
        None
    );
    assert_eq!(replay.next.into_inner(), 2);
}
