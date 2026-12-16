//! PostgreSQL interpretation for a single pinned application on an isolated
//! database. Each command commits independently with an immutable receipt.
//! Catalog queries run in memory on one ordered, statement-consistent snapshot.
//! This profile has no recovery scheduler or transparent mutation retries.
use crate::{
    Application, Plan,
    plan::{
        Object, Row,
        application::{Action, StepExecutor},
        query::live::postgres_options,
    },
};
use futures_util::TryStreamExt;
use serde_json::{Value as Json, json};
use sqlx::{ConnectOptions, PgPool, Postgres, Transaction, postgres::PgPoolOptions};
use std::collections::BTreeMap;

type Result<T> = std::result::Result<T, String>;

// IDs are opaque data in bound parameters. URL route validation remains
// stricter in the original development host.
fn opaque(key: &str) -> bool {
    !key.trim().is_empty() && !key.contains('\0')
}

fn database(error: sqlx::Error) -> String {
    // Avoid including provider text, credentials or parameter values.
    let code = error.as_database_error().and_then(|e| e.code());
    format!(
        "PostgreSQL operation failed ({})",
        code.as_deref().unwrap_or("driver")
    )
}

fn object(value: Json) -> Result<Object> {
    match value {
        Json::Object(fields) => Ok(fields),
        _ => Err("expected record".into()),
    }
}

/// Bound adapter for declared, partitioned roots and serial workflows.
/// The embedding service controls the named methods exposed to callers.
pub struct PostgresApplication {
    app: Application,
    pool: PgPool,
    creates: BTreeMap<usize, usize>,
    sources: BTreeMap<usize, Vec<usize>>,
}

impl PostgresApplication {
    /// Prepare a catalog, including explicit (insert-only command, vacant
    /// initializer) pairs selected by their named application bindings.
    /// Use inside a Tokio runtime. The caller must initialize a fresh database
    /// or check the existing deployment with `verify` before accepting traffic.
    pub fn prepare(bytes: &[u8], url: &str, insert_only: &[(&str, &str)]) -> Result<Self> {
        let mut app = Application::load(bytes)?;
        if app.durable || !app.routes.is_empty() {
            return Err("expected named methods and independent entity commits".into());
        }
        let mut creates = BTreeMap::new();
        for &(command, initializer) in insert_only {
            let &cmd = app.lines.get(command).ok_or("missing insert command")?;
            let &create = app.lines.get(initializer).ok_or("missing initializer")?;
            if app.ops[cmd].root != app.ops[create].root
                || !matches!(app.ops[cmd].action, Action::Command(_))
                || !matches!(app.ops[create].action, Action::Create(_))
                || creates.insert(cmd, create).is_some()
            {
                return Err("expected a distinct command and initializer on the same root".into());
            }
        }
        for op in &mut app.ops {
            match &mut op.action {
                Action::Workflow(w) => w.check_serial()?,
                Action::Command(plan) => {
                    if !plan.seeds.is_empty() || !plan.has_domain() {
                        return Err("expected declared roots with exclusively offline seeds".into());
                    }
                    plan.valid_key = opaque;
                }
                _ => (),
            }
        }
        let sources = app
            .queries()
            .map(|(i, q)| Ok((i, q.storage_sources(&app)?)))
            .collect::<Result<_>>()?;
        let options = postgres_options(url)?.disable_statement_logging().options([
            ("search_path", "pg_catalog"),
            ("statement_timeout", "15000"),
        ]);
        let pool = PgPoolOptions::new()
            .max_connections(6)
            .connect_lazy_with(options);
        Ok(Self {
            app,
            pool,
            creates,
            sources,
        })
    }

    /// Application-owned partition for trusted offline provisioning.
    pub fn partition(&self) -> &str {
        &self.app.partition
    }

    fn method(&self, name: &str) -> Result<usize> {
        self.app
            .lines
            .get(name)
            .copied()
            .ok_or_else(|| format!("unknown method '{name}'"))
    }

    fn pin(&self) -> Json {
        json!({"model":self.app.revision,"insertOnly":self.creates,"format":1})
    }

    /// Install dedicated tables and load rows atomically. Each tuple names a
    /// point read for the root, the local identity and its complete state.
    /// A second initialization fails without replacing any existing data.
    pub async fn initialize(&self, rows: Vec<(&str, String, Json)>) -> Result<()> {
        let mut values = Vec::with_capacity(rows.len());
        for (method, id, value) in rows {
            let op = &self.app.ops[self.method(method)?];
            if !matches!(op.action, Action::Query(_)) {
                return Err("expected seed point read".into());
            }
            let plan = self.app.root(op.root);
            let row = self.decode(plan, &id, value)?;
            values.push(json!({"root":plan.entity,"key":id,"body":plan.state.object(&row)}));
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::raw_sql(
            "
          CREATE SCHEMA cohesive;
          CREATE TABLE cohesive.deployment (pin jsonb NOT NULL);
          CREATE TABLE cohesive.entities (
            root text COLLATE \"C\" NOT NULL, key text COLLATE \"C\" NOT NULL, body jsonb NOT NULL,
            ordinal bigint GENERATED ALWAYS AS IDENTITY, PRIMARY KEY(root,key));
          CREATE TABLE cohesive.receipts (
            instance text NOT NULL, step bigint NOT NULL, root text NOT NULL,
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

    /// Refuse an uninitialized database or a different application or
    /// initializer mapping. Changing a retained definition requires migration.
    pub async fn verify(&self) -> Result<()> {
        let pin: Vec<Json> = sqlx::query_scalar("SELECT pin FROM cohesive.deployment LIMIT 2")
            .fetch_all(&self.pool)
            .await
            .map_err(database)?;
        if pin != [self.pin()] {
            return Err("database deployment mismatch".into());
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

    fn decode(&self, plan: &Plan, id: &str, value: Json) -> Result<Row> {
        plan.stored(&self.app.partition, id, object(value)?)
    }

    /// Read the declared projection. Absence is distinct from a failed read.
    pub async fn get(&self, method: &str, key: &str) -> Result<Option<Json>> {
        self.point(self.method(method)?, key).await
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
            .map(|v| Ok(json!(q.project(&self.decode(plan, key, v)?))))
            .transpose()
    }

    /// Evaluate a named catalog query in memory over one statement snapshot.
    /// Fail the whole read if its declared sources exceed 20,000 rows in total.
    pub async fn query(&self, method: &str, args: Json) -> Result<Vec<Json>> {
        let i = self.method(method)?;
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
            tables[j].push(self.decode(self.app.root(roots[j]), &key, body)?);
        }
        q.evaluate_rows(&args, &tables)
    }

    /// Commit one initialization under a newly allocated key.
    pub async fn create(&self, method: &str) -> Result<String> {
        let i = self.method(method)?;
        if self.creates.values().any(|&v| v == i) {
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
        Receipt {
            instance: &key,
            step: 0,
            plan,
            key: &key,
            operation: method,
            payload: json!({}),
            decision: body,
        }
        .commit(tx)
        .await?;
        Ok(key)
    }

    /// Execute one direct command. The returned decision includes the
    /// committed candidate or the unchanged row on domain rejection.
    pub async fn command(&self, method: &str, key: &str, args: Json) -> Result<Option<Json>> {
        let i = self.method(method)?;
        let Action::Command(plan) = &self.app.ops[i].action else {
            return Err("expected command".into());
        };
        let cmd = plan.command_row(args).map_err(|_| "invalid command")?;
        let instance = self.identity().await?;
        self.commit(&instance, 0, i, key, &cmd).await
    }

    async fn commit(
        &self,
        instance: &str,
        step: usize,
        i: usize,
        key: &str,
        cmd: &Row,
    ) -> Result<Option<Json>> {
        let Action::Command(plan) = &self.app.ops[i].action else {
            return Err("expected command".into());
        };
        let mut tx = self.pool.begin().await.map_err(database)?;
        let current: Option<Json> = sqlx::query_scalar(
            "SELECT body FROM cohesive.entities WHERE root=$1 AND key=$2 FOR UPDATE",
        )
        .bind(&plan.entity)
        .bind(key)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        let before = match (current, self.creates.get(&i)) {
            (Some(value), None) => self.decode(plan, key, value)?,
            (None, Some(&ix)) => {
                let Action::Create(c) = &self.app.ops[ix].action else {
                    unreachable!()
                };
                c.candidate(plan, key).ok_or("invalid initial candidate")?
            }
            (None, None) => return Ok(None),
            (Some(_), Some(_)) => return Err("insert-only identity already exists".into()),
        };
        let decision = plan.decide(&before, cmd)?;
        let result = json!(decision.response(plan));
        if decision.applied {
            if self.creates.contains_key(&i) {
                insert(&mut tx, plan, key, &result["after"]).await?;
            } else {
                sqlx::query("UPDATE cohesive.entities SET body=$3 WHERE root=$1 AND key=$2")
                    .bind(&plan.entity)
                    .bind(key)
                    .bind(&result["after"])
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
            }
        }
        Receipt {
            instance,
            step,
            plan,
            key,
            operation: &plan.operation,
            payload: json!(plan.command.object(cmd)),
            decision: result.clone(),
        }
        .commit(tx)
        .await?;
        Ok(Some(result))
    }

    /// Interpret a serial workflow with independent atomic step receipts.
    /// The host must allocate a fresh instance per admission and deduplicate
    /// before calling this method. A receipt conflict is an execution error.
    pub async fn workflow(&self, method: &str, instance: &str, args: Json) -> Result<String> {
        let Action::Workflow(w) = &self.app.ops[self.method(method)?].action else {
            return Err("expected workflow".into());
        };
        if !opaque(instance) {
            return Err("invalid workflow instance".into());
        }
        let request = w.bind(&self.app, object(args)?)?;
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

struct Receipt<'a> {
    instance: &'a str,
    step: usize,
    plan: &'a Plan,
    key: &'a str,
    operation: &'a str,
    payload: Json,
    decision: Json,
}

impl Receipt<'_> {
    async fn commit(self, mut tx: Transaction<'_, Postgres>) -> Result<()> {
        sqlx::query("INSERT INTO cohesive.receipts(instance,step,root,key,operation,payload,decision) VALUES ($1,$2,$3,$4,$5,$6,$7)")
            .bind(self.instance).bind(self.step as i64).bind(&self.plan.entity).bind(self.key)
            .bind(self.operation).bind(self.payload).bind(self.decision)
            .execute(&mut *tx).await.map_err(database)?;
        tx.commit().await.map_err(database)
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
                .commit(self.1, slot, op, key, cmd)
                .await?
                .is_some_and(|v| v["applied"] == true)),
            None => Ok(self.0.point(op, key).await?.is_some()),
        }
    }
}
