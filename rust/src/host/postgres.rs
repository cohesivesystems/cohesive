//! PostgreSQL interpretation for a single pinned application on an isolated
//! database. Each command commits independently with an immutable receipt.
//! Catalog queries run in memory on one ordered, statement-consistent snapshot.
//! This profile has no recovery scheduler or transparent mutation retries.
use super::storage::{Candidate, Occurrence, Receipt, Request, Result, Store, object, opaque};
use crate::{
    Application, Plan,
    plan::{
        Capability, Row,
        application::{Action, StepExecutor},
        query::live::postgres_options,
    },
};
use futures_util::TryStreamExt;
use serde_json::{Value as Json, json};
use sqlx::{ConnectOptions, PgPool, Postgres, Transaction, postgres::PgPoolOptions};
use std::collections::BTreeMap;

fn database(error: sqlx::Error) -> String {
    // Avoid including provider text, credentials or parameter values.
    let code = error.as_database_error().and_then(|e| e.code());
    format!(
        "PostgreSQL operation failed ({})",
        code.as_deref().unwrap_or("driver")
    )
}

#[cfg(test)]
mod tests;

/// Bound adapter for declared, partitioned roots and serial workflows.
/// The embedding service controls the named methods exposed to callers.
pub struct PostgresApplication {
    app: Application,
    pool: PgPool,
    sources: BTreeMap<usize, Vec<usize>>,
}

impl PostgresApplication {
    /// Resolve all command subject conditions and require one pinned storage
    /// scope. Use inside Tokio, then initialize or verify before serving.
    /// # Errors
    /// Rejects an invalid model, unsupported execution profile or invalid URL.
    pub fn prepare(bytes: &[u8], url: &str) -> Result<Self> {
        let app = Application::for_storage(
            bytes,
            &[
                Capability::AtomicReceipts,
                Capability::DurableReceipts,
                Capability::CreateIfAbsent,
            ],
        )?;
        for op in &app.ops {
            if let Action::Workflow(w) = &op.action {
                w.check_serial()?;
            }
        }
        let sources = app
            .queries()
            .map(|(i, q)| Ok((i, q.storage_sources(&app)?)))
            .collect::<Result<_>>()?;
        let options = postgres_options(url)?.disable_statement_logging().options([
            ("search_path", "pg_catalog"),
            ("statement_timeout", "15000"),
            ("synchronous_commit", "on"),
        ]);
        let pool = PgPoolOptions::new()
            .max_connections(6)
            .connect_lazy_with(options);
        Ok(Self { app, pool, sources })
    }

    /// Application-owned partition for trusted offline provisioning.
    pub fn partition(&self) -> &str {
        &self.app.partition
    }

    fn pin(&self) -> Json {
        json!({"model":self.app.revision,"partition":self.app.partition,"format":2})
    }

    /// Install dedicated tables and load rows atomically. Each tuple names a
    /// point read for the root, the local identity and its complete state.
    /// A second initialization fails without replacing any existing data.
    pub async fn initialize(&self, rows: Vec<(&str, String, Json)>) -> Result<()> {
        let mut values = Vec::with_capacity(rows.len());
        for (method, id, value) in rows {
            let (root, body) = self.app.seed(method, &id, value)?;
            values.push(json!({"root":root,"key":id,"body":body}));
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::raw_sql(
            "
          CREATE SCHEMA cohesive;
          CREATE TABLE cohesive.deployment (pin jsonb NOT NULL);
          CREATE TABLE cohesive.entities (
            root text COLLATE \"C\" NOT NULL, key text COLLATE \"C\" NOT NULL, body jsonb NOT NULL,
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            ordinal bigint GENERATED ALWAYS AS IDENTITY, PRIMARY KEY(root,key));
          CREATE TABLE cohesive.invocations (
            instance text COLLATE \"C\" PRIMARY KEY, workflow text NOT NULL, input jsonb NOT NULL,
            outcome text);
          CREATE TABLE cohesive.receipts (
            instance text COLLATE \"C\" NOT NULL, step bigint NOT NULL, root text NOT NULL,
            key text NOT NULL, operation text NOT NULL, payload jsonb NOT NULL,
            decision jsonb NOT NULL, PRIMARY KEY(instance, step));",
        )
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        sqlx::query("INSERT INTO cohesive.deployment VALUES ($1)")
            .bind(self.pin())
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        sqlx::query(
            "INSERT INTO cohesive.entities(root,key,body)
            SELECT root,key,body FROM jsonb_to_recordset($1) AS t(root text,key text,body jsonb)",
        )
        .bind(Json::Array(values))
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        tx.commit().await.map_err(database)
    }

    /// Verify the exact deployment and the physical fences relied on by the
    /// provisioned schema. A durable profile also needs logged tables and
    /// synchronization enabled. The dedicated schema is trusted after startup.
    pub async fn verify(&self) -> Result<()> {
        let pin: Vec<Json> = sqlx::query_scalar("SELECT pin FROM cohesive.deployment LIMIT 2")
            .fetch_all(&self.pool)
            .await
            .map_err(database)?;
        if pin != [self.pin()] {
            return Err("database deployment mismatch".into());
        }
        // A matching pin alone cannot detect a dropped primary key or a
        // receipt table replaced with an unlogged one.
        let durable = self.app.receipts.as_ref().is_some_and(|r| r.durable);
        let qualified: bool = sqlx::query_scalar(
            "WITH required(name, keys) AS (VALUES
                ('entities', ARRAY['root','key']), ('receipts', ARRAY['instance','step']),
                ('invocations', ARRAY['instance']), ('deployment', ARRAY[]::text[]))
             SELECT count(*) = 4 AND (NOT $1 OR current_setting('fsync') = 'on')
             FROM required r JOIN pg_catalog.pg_class c ON c.relname = r.name
             WHERE c.relnamespace = 'cohesive'::regnamespace AND c.relkind = 'r'
               AND (NOT $1 OR c.relpersistence = 'p')
               AND (cardinality(r.keys) = 0 OR EXISTS (
                 SELECT FROM pg_catalog.pg_index i
                 WHERE i.indrelid = c.oid AND i.indisprimary AND i.indisvalid AND i.indimmediate
                   AND r.keys = ARRAY(
                     SELECT a.attname::text FROM unnest(i.indkey) WITH ORDINALITY AS k(num,pos)
                     JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attnum=k.num
                     ORDER BY k.pos)))",
        )
        .bind(durable)
        .fetch_one(&self.pool)
        .await
        .map_err(database)?;
        if !qualified {
            return Err("database cannot provide required receipt and subject guarantees".into());
        }
        Ok(())
    }

    /// Allocate an opaque occurrence key, independent of the caller's retry identity.
    pub async fn identity(&self) -> Result<String> {
        sqlx::query_scalar("SELECT gen_random_uuid()::text")
            .fetch_one(&self.pool)
            .await
            .map_err(database)
    }

    /// Read the declared projection. Absence is distinct from a failed read.
    pub async fn get(&self, method: &str, key: &str) -> Result<Option<Json>> {
        self.point(self.app.method(method)?, key).await
    }

    async fn point(&self, i: usize, key: &str) -> Result<Option<Json>> {
        let op = &self.app.ops[i];
        let Action::Query(q) = &op.action else {
            return Err("expected point read".into());
        };
        let plan = self.app.root(op.root);
        let value: Option<Json> =
            sqlx::query_scalar("SELECT body FROM cohesive.entities WHERE root=$1 AND key=$2")
                .bind(&plan.entity)
                .bind(key)
                .fetch_optional(&self.pool)
                .await
                .map_err(database)?;
        value
            .map(|v| Ok(json!(q.project(&self.app.decode(plan, key, v)?))))
            .transpose()
    }

    /// Evaluate a named catalog query in memory over one statement snapshot.
    /// Fail the whole read if its declared sources exceed 20,000 rows in total.
    pub async fn query(&self, method: &str, args: Json) -> Result<Vec<Json>> {
        let i = self.app.method(method)?;
        let Action::Catalog(q) = &self.app.ops[i].action else {
            return Err("expected catalog query".into());
        };
        self.acquire(i, q.arguments(&self.app.partition, object(args)?)?)
            .await
    }

    async fn acquire(&self, i: usize, args: Row) -> Result<Vec<Json>> {
        let Action::Catalog(q) = &self.app.ops[i].action else {
            return Err("expected catalog query".into());
        };
        let roots = &self.sources[&i];
        let names: Vec<_> = roots
            .iter()
            .map(|&r| self.app.root(r).entity.as_str())
            .collect();
        let mut tables = vec![Vec::new(); roots.len()];
        // Separate acquisition budget from endpoint result limits. Never
        // expose a prefix when either bound or a stored invariant fails.
        const SNAPSHOT_ROWS: usize = 20_000;
        let mut stream = sqlx::query_as::<_, (String, String, Json)>(
            "SELECT root,key,body FROM cohesive.entities WHERE root=ANY($1) ORDER BY ordinal LIMIT $2",
        )
        .bind(&names)
        .bind(SNAPSHOT_ROWS as i64 + 1)
        .fetch(&self.pool);
        let mut remaining = SNAPSHOT_ROWS;
        while let Some((root, key, body)) = stream.try_next().await.map_err(database)? {
            remaining = remaining
                .checked_sub(1)
                .ok_or_else(|| format!("{}: snapshot exceeds {SNAPSHOT_ROWS} rows", q.id()))?;
            let j = names
                .iter()
                .position(|n| *n == root)
                .ok_or("unexpected query source")?;
            tables[j].push(self.app.decode(self.app.root(roots[j]), &key, body)?);
        }
        q.evaluate_rows(&args, &tables)
    }

    /// Commit one initialization under a newly allocated key.
    pub async fn create(&self, method: &str) -> Result<String> {
        let i = self.app.method(method)?;
        if self
            .app
            .receipts
            .as_ref()
            .is_some_and(|r| r.creates.values().any(|&v| v == i))
        {
            return Err("private initializer".into());
        }
        let Action::Create(create) = &self.app.ops[i].action else {
            return Err("expected create".into());
        };
        let plan = self.app.root(self.app.ops[i].root);
        let key = self.identity().await?;
        let row = create.candidate(plan, &key).ok_or("unsafe initializer")?;
        let body = json!(plan.state.object(&row));
        let mut tx = self.pool.begin().await.map_err(database)?;
        insert(&mut tx, plan, &key, &body).await?;
        let request = Request {
            occurrence: Occurrence {
                instance: &key,
                step: -2,
            },
            root: &plan.entity,
            key: &key,
            operation: method,
            payload: json!({}),
        };
        if !record(&mut tx, &request, &body).await? {
            return Err("generated occurrence conflict".into());
        }
        tx.commit().await.map_err(database)?;
        Ok(key)
    }

    /// Execute one direct command. The returned decision includes the
    /// committed candidate or the unchanged row on domain rejection.
    pub async fn command(&self, method: &str, key: &str, args: Json) -> Result<Option<Json>> {
        self.command_once(&self.identity().await?, method, key, args)
            .await
    }

    /// Apply or recover a direct command under the caller's stable occurrence.
    /// None means missing state for an update. Retry uncertain commits only
    /// with the same occurrence and identical normalized intent.
    /// # Errors
    /// Returns validation, identity, version, creation or database failures.
    pub async fn command_once(
        &self,
        instance: &str,
        method: &str,
        key: &str,
        args: Json,
    ) -> Result<Option<Json>> {
        let (i, cmd) = self.app.direct(method, args)?;
        self.app
            .operation(Occurrence::direct(instance), i, key, &cmd)?
            .execute(self)
            .await
    }

    /// Run a finite serial workflow once under a durable occurrence. A
    /// completed invocation replays its outcome. An interrupted traversal
    /// requires recovery and must never re-evaluate reads or pick new steps.
    pub async fn workflow(&self, method: &str, instance: &str, args: Json) -> Result<String> {
        let Action::Workflow(w) = &self.app.ops[self.app.method(method)?].action else {
            return Err("expected workflow".into());
        };
        if !opaque(instance) {
            return Err("invalid workflow instance".into());
        }
        let request = w.bind(&self.app, object(args.clone())?)?;
        // Claim once before evaluating any reads. Per-step idempotence alone
        // cannot make a second traversal of a changed database safe.
        if sqlx::query("INSERT INTO cohesive.invocations(instance,workflow,input) VALUES ($1,$2,$3) ON CONFLICT DO NOTHING")
            .bind(instance).bind(method).bind(&args).execute(&self.pool).await.map_err(database)?.rows_affected() == 0 {
            let (workflow, input, outcome): (String, Json, Option<String>) =
                sqlx::query_as("SELECT workflow,input,outcome FROM cohesive.invocations WHERE instance=$1")
                    .bind(instance).fetch_one(&self.pool).await.map_err(database)?;
            if workflow != method || input != args {
                return Err("workflow occurrence reused with different intent".into());
            }
            return outcome.ok_or("workflow occurrence incomplete, recovery required".into());
        }
        let (outcome, failed) = request
            .walk(
                &self.app,
                &Execution(self, instance),
                &|i, a| self.acquire(i, a),
                &std::convert::identity,
            )
            .await?
            .ok_or("missing workflow outcome")?;
        if failed {
            return Err("workflow failed".into());
        }
        sqlx::query("UPDATE cohesive.invocations SET outcome=$2 WHERE instance=$1")
            .bind(instance)
            .bind(outcome)
            .execute(&self.pool)
            .await
            .map_err(database)?;
        Ok(outcome.into())
    }
}

async fn insert(
    tx: &mut Transaction<'_, Postgres>,
    plan: &Plan,
    key: &str,
    body: &Json,
) -> Result<()> {
    sqlx::query("INSERT INTO cohesive.entities(root,key,body) VALUES ($1,$2,$3)")
        .bind(&plan.entity)
        .bind(key)
        .bind(body)
        .execute(&mut **tx)
        .await
        .map_err(database)?;
    Ok(())
}

// The row and its receipt share this transaction. A collision rolls back
// the tentative mutation before the shared protocol resolves the winner.
async fn record(
    tx: &mut Transaction<'_, Postgres>,
    req: &Request<'_>,
    decision: &Json,
) -> Result<bool> {
    Ok(sqlx::query(
        "INSERT INTO cohesive.receipts(instance,step,root,key,operation,payload,decision)
        VALUES ($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(instance,step) DO NOTHING",
    )
    .bind(req.occurrence.instance)
    .bind(req.occurrence.step)
    .bind(req.root)
    .bind(req.key)
    .bind(req.operation)
    .bind(&req.payload)
    .bind(decision)
    .execute(&mut **tx)
    .await
    .map_err(database)?
    .rows_affected()
        == 1)
}

impl Store for PostgresApplication {
    async fn lookup(&self, id: Occurrence<'_>) -> Result<Option<Receipt>> {
        let row: Option<(String, String, String, Json, Json)> = sqlx::query_as(
            "SELECT root,key,operation,payload,decision FROM cohesive.receipts WHERE instance=$1 AND step=$2")
            .bind(id.instance).bind(id.step).fetch_optional(&self.pool).await.map_err(database)?;
        Ok(
            row.map(|(root, key, operation, payload, decision)| Receipt {
                root,
                key,
                operation,
                payload,
                decision,
            }),
        )
    }

    async fn read(&self, req: &Request<'_>) -> Result<Option<(i64, Json)>> {
        sqlx::query_as("SELECT version,body FROM cohesive.entities WHERE root=$1 AND key=$2")
            .bind(req.root)
            .bind(req.key)
            .fetch_optional(&self.pool)
            .await
            .map_err(database)
    }

    async fn publish(&self, req: &Request<'_>, change: &Candidate) -> Result<bool> {
        let mut tx = self.pool.begin().await.map_err(database)?;
        let fenced = match (change.version, change.write()) {
            (Some(version), Some(body)) => sqlx::query(
                "UPDATE cohesive.entities SET body=$3,version=version+1 WHERE root=$1 AND key=$2 AND version=$4")
                .bind(req.root).bind(req.key).bind(body).bind(version)
                .execute(&mut *tx).await.map_err(database)?.rows_affected() == 1,
            (None, Some(body)) => sqlx::query(
                "INSERT INTO cohesive.entities(root,key,body) VALUES ($1,$2,$3) ON CONFLICT(root,key) DO NOTHING")
                .bind(req.root).bind(req.key).bind(body)
                .execute(&mut *tx).await.map_err(database)?.rows_affected() == 1,
            // A domain rejection publishes only a receipt. Its observation
            // must still hold at the decision's serialization point.
            (expected, None) => {
                let observed: Option<i64> = sqlx::query_scalar(
                    "SELECT version FROM cohesive.entities WHERE root=$1 AND key=$2 FOR UPDATE")
                    .bind(req.root).bind(req.key).fetch_optional(&mut *tx).await.map_err(database)?;
                observed == expected
            }
        };
        if !fenced || !record(&mut tx, req, &change.decision).await? {
            tx.rollback().await.map_err(database)?;
            return Ok(false);
        }
        tx.commit().await.map_err(database)?;
        Ok(true)
    }
}

struct Execution<'a>(&'a PostgresApplication, &'a str);

impl StepExecutor<String> for Execution<'_> {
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
        match command {
            Some(cmd) => Ok(self
                .0
                .app
                .operation(
                    Occurrence {
                        instance: self.1,
                        step: slot as i64,
                    },
                    op,
                    key,
                    cmd,
                )?
                .execute(self.0)
                .await?
                .is_some_and(|v| v["applied"] == true)),
            None => Ok(self.0.point(op, key).await?.is_some()),
        }
    }
}
