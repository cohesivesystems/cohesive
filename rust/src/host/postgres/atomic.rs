//! One PostgreSQL transaction per declared scope. No participant may
//! reconnect, commit independently or retry just one step on conflict.
use super::{
    Action, Json, Occurrence, Postgres, PostgresApplication, Result, Row, Step, StepExecutor,
    Transaction, concurrency, database, infra::Isolation,
};
use crate::plan::application::Request;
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
        isolation: Isolation,
        instance: &str,
        method: &str,
        args: &Json,
        request: &Request<'_>,
    ) -> Result<String> {
        let mut tx = self
            .begin_scope(isolation, request.subjects(&self.app))
            .await?;
        if let Some(outcome) = Self::claim(&mut tx, instance, method, args).await? {
            tx.rollback().await.map_err(database)?;
            return Ok(outcome);
        }
        let session = Session {
            db: self,
            instance,
            tx: Mutex::new(tx),
        };
        let (outcome, failed) = request
            .walk(
                &self.app,
                &session,
                &|i, args| session.query(i, args),
                &std::convert::identity,
            )
            .await?
            .ok_or("missing workflow outcome")?;
        let mut tx = session.tx.into_inner();
        if failed {
            tx.rollback().await.map_err(database)?;
        } else {
            Self::complete(&mut tx, instance, outcome).await?;
            tx.commit().await.map_err(database)?;
        }
        Ok(outcome.into())
    }
}

// StepExecutor shares its receiver with the query callback. Only serial
// programs are admitted. The mutex lends both callbacks the same connection.
struct Session<'a> {
    db: &'a PostgresApplication,
    instance: &'a str,
    tx: Mutex<Attempt>,
}

impl Session<'_> {
    async fn query(&self, i: usize, args: Row) -> Result<Vec<Json>> {
        let Action::Catalog(q) = &self.db.app.ops[i].action else {
            return Err("expected catalog query".into());
        };
        let mut tx = self.tx.lock().await;
        let rows = self.db.acquire_rows_in(i, q, args, Some(&mut tx)).await?;
        Ok(q.normalized_rows(rows))
    }
}

impl StepExecutor<String> for Session<'_> {
    fn immediate(&self) -> bool {
        false
    }

    async fn invoke(
        &self,
        slot: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
    ) -> Result<bool> {
        let mut tx = self.tx.lock().await;
        let Some(cmd) = command else {
            return Ok(self.db.point_in(op, key, Some(&mut tx)).await?.is_some());
        };
        let id = Occurrence {
            instance: self.instance,
            step: slot as i64,
        };
        let call = self.db.app.operation(id, op, key, cmd)?;
        let decision = call
            .execute(Step::in_scope(self.db, &mut tx))
            .await?
            .ok_or("missing atomic transition subject")?;
        Ok(decision["applied"] == true)
    }
}
