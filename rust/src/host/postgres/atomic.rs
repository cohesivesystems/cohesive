//! Local participants share a PostgreSQL transaction. An independent block
//! owns exactly one conditional item command, recovered by its receipt.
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
        self.enlist(&mut tx, subjects).await?;
        Ok(tx)
    }

    async fn enlist<'a>(
        &self,
        tx: &mut Attempt,
        subjects: impl Iterator<Item = (usize, &'a str)>,
    ) -> Result<()> {
        let mut gates = subjects
            .filter(|(root, _)| self.app.serialized_root(*root))
            .map(|(root, key)| (self.app.root(root).entity.as_str(), key))
            .collect::<Vec<_>>();
        gates.sort_unstable();
        gates.dedup();
        for (root, key) in gates {
            concurrency::lock(tx, self.partition(), root, key).await?;
        }
        Ok(())
    }

    // Each HTTP attempt is fresh. The model decides whether a repeat is a
    // replay. Project before commit so a later writer cannot change the reply.
    pub(super) async fn transaction_response(
        &self,
        route: &crate::plan::application::Route,
        query: usize,
        key: &str,
    ) -> Result<(u16, Json)> {
        let Action::Workflow(w) = &self.app.ops[route.operation].action else {
            return Err("expected atomic workflow".into());
        };
        let (request, args) = w.transaction_input(&self.app, key)?;
        let instance = if route.get {
            String::new()
        } else {
            self.identity().await?
        };
        let tx = self
            .begin_scope(
                w.atomic_isolation.ok_or("missing transaction")?,
                request.subjects(&self.app),
            )
            .await?;
        let session = Session::new(self, &instance, Some(tx), None);
        let (outcome, failed) = session
            .walk(&request)
            .await
            .map_err(TaskError::message)?
            .ok_or("missing transaction outcome")?;
        let code = route.statuses[w.outcome_index(outcome)?];
        if code != 200 {
            session.finish(TransactionEnd::Rollback).await?;
            return Ok((code, serde_json::json!({"code":outcome})));
        }
        if failed {
            return Err("aborted transaction mapped to success".into());
        }
        let mut rows = session.query(query, args).await?;
        if rows.len() != 1 {
            session.finish(TransactionEnd::Rollback).await?;
            return Ok((409, serde_json::json!({"code":"ExpectedSingleResult"})));
        }
        session.finish(TransactionEnd::Commit).await?;
        Ok((200, rows.swap_remove(0)))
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
                let mut active = session.active.lock().await;
                let Some(Participant::Local(tx)) = active.as_mut() else {
                    return Err("missing invocation transaction".into());
                };
                Self::complete(tx, instance, outcome).await?;
            }
            session
                .finish(if failed {
                    TransactionEnd::Rollback
                } else {
                    TransactionEnd::Commit
                })
                .await?;
        } else {
            if session.active.into_inner().is_some() {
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

// Only local scopes hold an open transaction. Independent participants
// publish the command and its receipt at the item authority.
enum Participant {
    Local(Attempt),
    Item,
}

// StepExecutor shares its receiver with the query callback. Only serial
// programs are admitted. The mutex lends both callbacks the same connection.
struct Session<'a> {
    db: &'a PostgresApplication,
    instance: &'a str,
    active: Mutex<Option<Participant>>,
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
            active: Mutex::new(tx.map(Participant::Local)),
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
        let mut active = self.active.lock().await;
        let connection = match active.as_mut() {
            Some(Participant::Local(tx)) => Some(&mut **tx),
            Some(Participant::Item) => return Err("unexpected query in item block".into()),
            None => None,
        };
        let rows = self.db.acquire_rows_in(i, q, args, connection).await?;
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
        let mut active = self.active.lock().await;
        if active.is_some() {
            return Err("nested atomic block".into());
        }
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
            if subjects.iter().any(|(root, _)| {
                self.db
                    .remotes
                    .contains_key(&self.db.app.root(*root).entity)
            }) {
                if !self.db.split_recovery() || subjects.len() != 1 {
                    return Err("invalid independent atomic participant".into());
                }
                *active = Some(Participant::Item);
                return Ok(());
            }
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
        *active = Some(Participant::Local(attempt));
        Ok(())
    }

    async fn enlist(&self, subjects: Vec<(usize, &str)>) -> Result<()> {
        let mut active = self.active.lock().await;
        let Some(Participant::Local(tx)) = active.as_mut() else {
            return Err("singleton requires an active transaction".into());
        };
        self.db.enlist(tx, subjects.into_iter()).await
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
        let active = self.active.lock().await.take();
        if let Some(replay) = self.replay {
            let block = self
                .trace
                .lock()
                .await
                .take()
                .ok_or("missing journal block")?;
            let record = SerialObservation {
                value: None,
                slot: block.slot,
                passed: matches!(end, TransactionEnd::Commit),
                scope: Some(block.decisions),
            };
            match (replay.current(), active) {
                (Some(saved), None) if saved == &record => (),
                (None, Some(Participant::Item)) => {
                    // A lost append re-enters the same command occurrence.
                    // The item owns the definitive decision, including refusal.
                    replay.append(&self.db.pool, self.instance, record).await?;
                }
                (None, Some(Participant::Local(mut tx))) => {
                    if !record.passed {
                        sqlx::query("ROLLBACK TO SAVEPOINT workflow_block")
                            .execute(&mut *tx)
                            .await
                            .map_err(database)?;
                    }
                    replay.append(&mut *tx, self.instance, record).await?;
                    tx.commit().await.map_err(database)?;
                }
                _ => return Err("atomic exit diverged from pinned program".into()),
            }
            replay.advance();
            return Ok(());
        }
        let Some(Participant::Local(tx)) = active else {
            return Err("missing atomic block".into());
        };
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
        let id = Occurrence {
            instance: self.instance,
            step: slot as i64,
        };
        let decision = match self.active.lock().await.as_mut() {
            Some(Participant::Local(tx)) => {
                let Some(cmd) = command else {
                    return Ok(self.db.point_in(op, key, Some(tx)).await?.is_some());
                };
                let call = self.db.app.operation(id, op, key, cmd)?;
                call.execute(Step::in_scope(self.db, tx)).await?
            }
            Some(Participant::Item) => {
                let cmd = command.ok_or_else(|| "expected independent command".to_owned())?;
                self.db.execute_step(id, op, key, cmd).await?
            }
            None => {
                return super::Execution(self.db, self.instance, None)
                    .invoke(slot, op, key, command)
                    .await;
            }
        }
        .ok_or_else(|| TaskError::Deferred("missing atomic transition subject".into()))?;
        decision["applied"]
            .as_bool()
            .ok_or_else(|| TaskError::Deferred("invalid atomic receipt decision".into()))
    }
}
