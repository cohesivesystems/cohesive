//! One PostgreSQL transaction per declared scope. No participant may
//! reconnect, commit independently or retry just one step on conflict.
use super::{
    Action, Json, Occurrence, Postgres, PostgresApplication, Result, Row, Step, StepExecutor,
    Transaction, concurrency, database, infra::Isolation,
};
use super::{TaskError, TaskResult, recovery::Replay};
use crate::plan::{
    application::{Request, TransactionEnd},
    journal::SerialObservation,
};
use sqlx::PgConnection;
use tokio::sync::Mutex;

type Attempt = Transaction<'static, Postgres>;

impl PostgresApplication {
    // Transaction settings must precede the first snapshot. Lock in stable
    // address order even when two programs visit their subjects in reverse.
    pub(super) async fn begin_scope<'a>(
        &self,
        isolation: Isolation,
        subjects: impl Iterator<Item = (usize, &'a str)>,
    ) -> Result<Attempt> {
        let mut gates = subjects
            .filter(|(root, _)| self.app.serialized_root(*root))
            .map(|(root, key)| (self.app.root(root).entity.as_str(), key))
            .collect::<Vec<_>>();
        gates.sort_unstable();
        gates.dedup();
        let mut tx = self.pool.begin().await.map_err(database)?;
        let setting = match isolation {
            Isolation::ReadCommitted => "SET TRANSACTION ISOLATION LEVEL READ COMMITTED",
            Isolation::Snapshot => "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ",
            Isolation::Serializable => "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
        };
        sqlx::query(setting)
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        for (root, key) in gates {
            concurrency::lock(&mut tx, self.partition(), root, key).await?;
        }
        Ok(tx)
    }

    // Unscoped execution publishes this claim immediately. An atomic
    // process keeps the claim provisional until its successful terminal.
    pub(super) async fn claim(
        conn: &mut PgConnection,
        instance: &str,
        method: &str,
        args: &Json,
    ) -> Result<Option<String>> {
        if sqlx::query("INSERT INTO cohesive.invocations(instance,workflow,input) VALUES ($1,$2,$3) ON CONFLICT DO NOTHING")
            .bind(instance).bind(method).bind(args).execute(&mut *conn).await.map_err(database)?.rows_affected() == 1 {
            return Ok(None);
        }
        let (workflow, input, outcome): (String, Json, Option<String>) = sqlx::query_as(
            "SELECT workflow,input,outcome FROM cohesive.invocations WHERE instance=$1",
        )
        .bind(instance)
        .fetch_one(conn)
        .await
        .map_err(database)?;
        if workflow != method || input != *args {
            return Err("workflow occurrence reused with different intent".into());
        }
        outcome
            .map(Some)
            .ok_or("workflow occurrence incomplete, recovery required".into())
    }

    pub(super) async fn complete(
        conn: &mut PgConnection,
        instance: &str,
        outcome: &str,
    ) -> Result<()> {
        if sqlx::query(
            "UPDATE cohesive.invocations SET outcome=$2 WHERE instance=$1 AND outcome IS NULL",
        )
        .bind(instance)
        .bind(outcome)
        .execute(conn)
        .await
        .map_err(database)?
        .rows_affected()
            != 1
        {
            return Err("workflow claim missing or already completed".into());
        }
        Ok(())
    }

    pub(super) async fn atomic_workflow(
        &self,
        isolation: Option<Isolation>,
        instance: &str,
        method: &str,
        args: &Json,
        request: &Request<'_>,
    ) -> Result<String> {
        // Only a whole-attempt transaction may discard the invocation claim.
        // A lexical block can follow an earlier commit. An interrupted walk
        // must remain claimed so redelivery cannot repeat its prefix.
        let tx = if let Some(level) = isolation {
            let mut tx = self.begin_scope(level, request.subjects(&self.app)).await?;
            if let Some(outcome) = Self::claim(&mut tx, instance, method, args).await? {
                tx.rollback().await.map_err(database)?;
                return Ok(outcome);
            }
            Some(tx)
        } else {
            if let Some(outcome) = Self::claim(
                &mut *self.pool.acquire().await.map_err(database)?,
                instance,
                method,
                args,
            )
            .await?
            {
                return Ok(outcome);
            }
            None
        };
        let session = Session::new(self, instance, tx, None);
        let (outcome, failed) = session
            .walk(request)
            .await
            .map_err(TaskError::message)?
            .ok_or("missing workflow outcome")?;
        if isolation.is_some() {
            if !failed {
                let mut tx = session.tx.lock().await;
                Self::complete(
                    tx.as_mut().ok_or("missing invocation transaction")?,
                    instance,
                    outcome,
                )
                .await?;
            }
            session
                .finish(if failed {
                    TransactionEnd::Rollback
                } else {
                    TransactionEnd::Commit
                })
                .await?;
        } else {
            if session.tx.into_inner().is_some() {
                return Err("unterminated atomic block".into());
            }
            Self::complete(
                &mut *self.pool.acquire().await.map_err(database)?,
                instance,
                outcome,
            )
            .await?;
        }
        Ok(outcome.into())
    }

    pub(super) async fn recover_scopes<'a>(
        &self,
        instance: &str,
        request: &Request<'a>,
        replay: &Replay,
    ) -> TaskResult<Option<(&'a str, bool)>> {
        Session::new(self, instance, None, Some(replay))
            .walk(request)
            .await
    }
}

// Only the current block is buffered. On replay the buffer length is
// the cursor into its recorded decisions. No task future is polled.
struct Trace {
    slot: usize,
    decisions: Vec<(usize, bool)>,
}

// StepExecutor shares its receiver with the query callback. Only serial
// programs are admitted. The mutex lends both callbacks the same connection.
struct Session<'a> {
    db: &'a PostgresApplication,
    instance: &'a str,
    tx: Mutex<Option<Attempt>>,
    replay: Option<&'a Replay>,
    trace: Mutex<Option<Trace>>,
}

impl<'db> Session<'db> {
    fn new(
        db: &'db PostgresApplication,
        instance: &'db str,
        tx: Option<Attempt>,
        replay: Option<&'db Replay>,
    ) -> Self {
        Self {
            db,
            instance,
            tx: Mutex::new(tx),
            replay,
            trace: Mutex::new(None),
        }
    }

    async fn walk<'a>(&self, request: &Request<'a>) -> TaskResult<Option<(&'a str, bool)>> {
        request
            .walk(
                &self.db.app,
                self,
                &|i, args| async move { Ok(self.query(i, args).await?) },
                &TaskError::Deferred,
            )
            .await
    }

    async fn query(&self, i: usize, args: Row) -> Result<Vec<Json>> {
        let Action::Catalog(q) = &self.db.app.ops[i].action else {
            return Err("expected catalog query".into());
        };
        let mut tx = self.tx.lock().await;
        let rows = self
            .db
            .acquire_rows_in(i, q, args, tx.as_deref_mut())
            .await?;
        Ok(q.normalized_rows(rows))
    }
}

impl StepExecutor<TaskError> for Session<'_> {
    async fn begin(
        &self,
        slot: usize,
        isolation: Isolation,
        subjects: Vec<(usize, &str)>,
    ) -> Result<()> {
        if let Some(replay) = self.replay {
            let mut trace = self.trace.lock().await;
            if trace.is_some() {
                return Err("nested journal block".into());
            }
            *trace = Some(Trace {
                slot,
                decisions: vec![],
            });
            if let Some(saved) = replay.current() {
                if saved.slot != slot || saved.scope.is_none() {
                    return Err("atomic scope diverged from pinned program".into());
                }
                return Ok(());
            }
        }
        let mut tx = self.tx.lock().await;
        if tx.is_some() {
            return Err("nested atomic block".into());
        }
        let mut attempt = self.db.begin_scope(isolation, subjects.into_iter()).await?;
        if self.replay.is_some() {
            // On domain abort, discard provisional effects and still publish
            // the negative decision before the handler or compensation runs.
            sqlx::query("SAVEPOINT workflow_block")
                .execute(&mut *attempt)
                .await
                .map_err(database)?;
        }
        *tx = Some(attempt);
        Ok(())
    }

    async fn observe<F: Future<Output = TaskResult<bool>> + Send>(
        &self,
        slot: usize,
        action: F,
    ) -> TaskResult<bool> {
        let Some(replay) = self.replay else {
            return action.await;
        };
        let mut trace = self.trace.lock().await;
        let Some(block) = trace.as_mut() else {
            return replay
                .observe(&self.db.pool, self.instance, slot, action)
                .await;
        };
        let passed = if let Some(saved) = replay.current() {
            let &(expected, passed) = saved
                .scope
                .as_ref()
                .and_then(|steps| steps.get(block.decisions.len()))
                .ok_or_else(|| TaskError::Deferred("incomplete atomic observation".into()))?;
            if expected != slot {
                return Err(TaskError::Deferred(
                    "atomic task diverged from pinned program".into(),
                ));
            }
            passed
        } else {
            action.await?
        };
        block.decisions.push((slot, passed));
        Ok(passed)
    }

    async fn finish(&self, end: TransactionEnd) -> Result<()> {
        let tx = self.tx.lock().await.take();
        if let Some(replay) = self.replay {
            let block = self
                .trace
                .lock()
                .await
                .take()
                .ok_or("missing journal block")?;
            let record = SerialObservation {
                slot: block.slot,
                passed: matches!(end, TransactionEnd::Commit),
                scope: Some(block.decisions),
            };
            if let Some(saved) = replay.current() {
                if saved != &record || tx.is_some() {
                    return Err("atomic exit diverged from pinned program".into());
                }
            } else {
                let mut tx = tx.ok_or("missing scope transaction")?;
                if !record.passed {
                    sqlx::query("ROLLBACK TO SAVEPOINT workflow_block")
                        .execute(&mut *tx)
                        .await
                        .map_err(database)?;
                }
                replay.append(&mut *tx, self.instance, record).await?;
                tx.commit().await.map_err(database)?;
            }
            replay.advance();
            return Ok(());
        }
        let tx = tx.ok_or("missing atomic block")?;
        match end {
            TransactionEnd::Commit => tx.commit().await,
            TransactionEnd::Rollback => tx.rollback().await,
        }
        .map_err(database)
    }

    fn immediate(&self) -> bool {
        false
    }

    async fn invoke(
        &self,
        slot: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
    ) -> TaskResult<bool> {
        let mut tx = self.tx.lock().await;
        let Some(tx) = tx.as_mut() else {
            return super::Execution(self.db, self.instance, None)
                .invoke(slot, op, key, command)
                .await;
        };
        let Some(cmd) = command else {
            return Ok(self.db.point_in(op, key, Some(tx)).await?.is_some());
        };
        let id = Occurrence {
            instance: self.instance,
            step: slot as i64,
        };
        let call = self.db.app.operation(id, op, key, cmd)?;
        let decision = call
            .execute(Step::in_scope(self.db, tx))
            .await?
            .ok_or_else(|| TaskError::Deferred("missing atomic transition subject".into()))?;
        Ok(decision["applied"] == true)
    }
}
