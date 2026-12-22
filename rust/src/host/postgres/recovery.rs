//! PostgreSQL journal for finite serial workflows. One deployment owns one
//! admission namespace and one active dispatcher. An admitted input and the
//! deployment pin determine every task address. Only task decisions are
//! nondeterministic here. Progress is durable before the interpreter moves
//! beyond an unscoped task or an entire transaction block.
use super::{
    Action, Execution, Json, PgPool, Postgres, PostgresApplication, Result, TaskError, TaskResult,
    Transaction, database, object,
};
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
    Ok(())
}

// A matching deployment pin cannot substitute for a live journal. Keep
// inspection read-only even when the database has not been provisioned.
pub(super) async fn installed(tx: &mut Transaction<'_, Postgres>) -> Result<bool> {
    sqlx::query_scalar(
        "SELECT count(*) = 4 FROM pg_catalog.pg_attribute
         WHERE attrelid=to_regclass('cohesive.invocations') AND attnotnull AND NOT attisdropped
           AND ((attname='request_id' AND atttypid='text'::regtype)
             OR (attname='arrival' AND atttypid='bigint'::regtype AND attidentity='a')
             OR (attname='history' AND atttypid='jsonb'::regtype)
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
    /// Includes business rejections.
    Completed(String),
    /// The interpreter reached an authored failure exit.
    Failed,
}

/// One walk owns this cursor. The database profile rejects loops, children
/// and forks, so each observed slot is visited at most once per walk.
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
        let index = self.next.load(Ordering::Relaxed);
        let written = sqlx::query("UPDATE cohesive.invocations
            SET history = history || jsonb_build_array($3::jsonb)
            WHERE instance=$1 AND jsonb_array_length(history)=$2 AND outcome IS NULL AND NOT failed")
            .bind(instance).bind(index as i64).bind(Payload(record))
            .execute(executor).await.map_err(database)?;
        if written.rows_affected() != 1 {
            return Err("concurrent workflow progress".into());
        }
        Ok(())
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
            if saved.slot != slot || saved.scope.is_some() {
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
        let Action::Workflow(w) = &self.app.ops[operation].action else {
            return Err("expected workflow".into());
        };
        w.bind(&self.app, object(input.clone())?)?;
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
        let admission = self.admit_in(&mut tx, method, request, input).await?;
        tx.commit().await.map_err(database)?;
        Ok(admission)
    }

    /// Join an existing delivery transaction. Both callers validate the
    /// exact workflow input first and share the same retained capacity.
    pub(super) async fn admit_in(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        method: &str,
        request: &str,
        input: Json,
    ) -> Result<Admission> {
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
            let used: i64 = sqlx::query_scalar("SELECT count(*) FROM cohesive.invocations")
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
        let row: Option<(Option<String>, bool)> =
            sqlx::query_as("SELECT outcome, failed FROM cohesive.invocations WHERE instance=$1 AND ($2::text IS NULL OR workflow=$2)")
                .bind(instance)
                .bind(binding)
                .fetch_optional(&self.pool)
                .await
                .map_err(database)?;
        Ok(row.map(|(outcome, failed)| match (outcome, failed) {
            (_, true) => WorkflowStatus::Failed,
            (Some(value), false) => WorkflowStatus::Completed(value),
            (None, false) => WorkflowStatus::Pending,
        }))
    }

    /// Resume the oldest outstanding invocation. Call from one active worker.
    /// Returns false if idle. Completion and public result publication share a write.
    /// Definitive task failures retain Failed and allow the next dispatch.
    /// # Errors
    /// A failed observation or storage call leaves the invocation pending.
    /// The caller should retry with backoff. No later command runs on that walk.
    pub async fn dispatch_pending(&self) -> Result<bool> {
        if !self.automatic_recovery() {
            return Err("expected durable admission".into());
        }
        let next = sqlx::query_as::<_, (String, String, Json, Payload<Vec<SerialObservation>>)>(
            "SELECT instance,workflow,input,history FROM cohesive.invocations
             WHERE outcome IS NULL AND NOT failed ORDER BY arrival LIMIT 1",
        )
        .fetch_optional(&self.pool)
        .await
        .map_err(database)?;
        let Some((instance, method, input, Payload(saved))) = next else {
            return Ok(false);
        };
        // Resolve only the exact recorded binding. HTTP does not require
        // a JSON Lines alias. The linker rejects dispatch-key collisions.
        let slot = if let Some(flow) = self
            .deployment
            .as_ref()
            .and_then(|b| b.workflow_flow(&method))
        {
            flow.sink.operation
        } else if let Some(slot) = self
            .deployment
            .as_ref()
            .and_then(|b| b.participant.as_ref())
            .and_then(|p| p.workflow(&method))
        {
            slot
        } else {
            self.app
                .routes
                .iter()
                .find(|r| !r.get && r.admission().is_some_and(|p| p.key == method))
                .map_or_else(|| self.app.method(&method), |r| Ok(r.operation))?
        };
        let Action::Workflow(w) = &self.app.ops[slot].action else {
            return Err("missing durable workflow".into());
        };
        let request = w.bind(&self.app, object(input)?)?;
        let replay = Replay {
            saved,
            next: AtomicUsize::new(0),
        };
        let result = if !w.scopes.is_empty() {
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
        let written = sqlx::query("UPDATE cohesive.invocations SET outcome=$2,failed=$3
            WHERE instance=$1 AND outcome IS NULL AND NOT failed AND jsonb_array_length(history)=$4")
            .bind(instance).bind(outcome).bind(outcome.is_none()).bind(count as i64)
            .execute(&self.pool).await.map_err(database)?;
        if written.rows_affected() != 1 {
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
