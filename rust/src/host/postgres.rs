//! PostgreSQL interpretation for a single pinned application on an isolated
//! database. Direct and unscoped commands commit individually. A declared
//! transaction owns all participating reads, writes and receipts.
//! Catalog queries evaluate over one optionally filtered PostgreSQL snapshot,
//! optionally combined with an explicitly independent remote observation.
//! Automatic recovery retains serial observations. Direct commands always
//! leave uncertain mutation retries to the caller with a stable occurrence.
use super::storage::{Candidate, Occurrence, Receipt, Request, Result, Store, object, opaque};
use crate::{
    Application, Plan,
    plan::{
        Row,
        application::{Action, StepExecutor},
        infra,
        query::live::postgres_options,
    },
};
use serde_json::{Value as Json, json};
use sqlx::{ConnectOptions, PgPool, Postgres, Transaction, postgres::PgPoolOptions};
use std::collections::BTreeMap;

// The computation borrows the transaction. Only the common driver may
// publish it, including when the transaction contains an admission or receipt.
impl super::execution::Channel for PgPool {
    type State = ();
    type Writer = Transaction<'static, Postgres>;

    async fn acquire(&self) -> Result<((), Self::Writer)> {
        Ok(((), self.begin().await.map_err(database)?))
    }

    async fn commit(&self, writer: Self::Writer, _: &()) -> Result<()> {
        writer.commit().await.map_err(database)
    }
}

fn literal(name: &str) -> String {
    let mut text = String::with_capacity(name.len() + 3);
    crate::sql::Dialect::Postgres.push_literal(&mut text, name);
    text
}

// Confirmed writes must survive a server restart under PostgreSQL's normal
// durable-storage assumptions, including when a caller defaults to async commit.
pub(super) async fn synchronous_connection(url: &str) -> Result<sqlx::PgConnection> {
    let mut db = postgres_options(url)?.connect().await.map_err(database)?;
    sqlx::query("SET synchronous_commit = on")
        .execute(&mut db)
        .await
        .map_err(database)?;
    Ok(db)
}

pub(super) fn database(error: sqlx::Error) -> String {
    // Avoid including provider text, credentials or parameter values.
    let code = error.as_database_error().and_then(|e| e.code());
    format!(
        "PostgreSQL operation failed ({})",
        code.as_deref().unwrap_or("driver")
    )
}

// The database owns progress. Dropping the last host cancels local polling.
struct Worker(tokio::task::JoinHandle<()>);
impl Drop for Worker {
    fn drop(&mut self) {
        self.0.abort();
    }
}

mod admission;
mod atomic;
#[cfg(test)]
mod atomic_tests;
mod backfill;
mod catalog;
mod correction;
mod cosmos;
mod cutover;
mod deployment;
mod grouped;
mod http;
mod import;
mod indexes;
mod lookup;
pub use deployment::PostgresDeployment;
use deployment::{Binding, Settings};
mod changes;
mod concurrency;
#[cfg(unix)]
mod exchange;
#[cfg(test)]
mod flow_tests;
mod flows;
mod participant;
mod partition;
mod publication;
mod qualification;
mod recovery;
#[cfg(unix)]
mod selection;
#[cfg(unix)]
mod waits;
#[cfg(unix)]
pub use participant::WorkflowReplyAddress;
#[cfg(unix)]
pub use selection::WorkflowDestination;
#[cfg(unix)]
pub use waits::SignalRegistration;
#[cfg(test)]
mod recovery_tests;
mod retained;
mod rooted;
mod windows;
pub use rooted::BackfillSession;
#[cfg(test)]
mod saga_tests;
use concurrency::Step;
pub use recovery::{Admission, WorkflowStatus};
type Sources = BTreeMap<usize, catalog::Catalog>;
pub use qualification::StorageQualification;
#[cfg(test)]
mod concurrency_tests;
#[cfg(test)]
mod tests;

/// Bound adapter for declared, partitioned roots and serial workflows.
/// The embedding service controls the named methods exposed to callers.
pub struct PostgresApplication {
    app: Application,
    cutover: Vec<cutover::Publication>,
    stream_workers: std::sync::OnceLock<Vec<Worker>>,
    backfill_worker: std::sync::OnceLock<Worker>,
    publication_worker: std::sync::OnceLock<Vec<Worker>>,
    dispatcher: tokio::sync::OnceCell<admission::Dispatcher>,
    pool: PgPool,
    projections: BTreeMap<String, PgPool>,
    rules: Vec<infra::Rule>,
    sources: Sources,
    partitions: BTreeMap<String, Vec<infra::Component>>,
    deployment: Option<Binding>,
    remotes: BTreeMap<String, cosmos::Remote>,
}

impl PostgresApplication {
    /// Resolve all command subject conditions and require one pinned storage
    /// scope. Use inside Tokio. Initialize a new database offline, then verify before serving.
    /// # Errors
    /// Rejects an invalid model, unsupported execution profile or invalid URL.
    pub fn prepare(bytes: &[u8], url: &str) -> Result<Self> {
        let app = Application::load(bytes)?;
        app.check_host_local()?;
        let (app, rules) = qualification::bind(app)?;
        if app.has_serialized_roots() {
            return Err("serialized commands require a keyed transaction deployment".into());
        }
        let sources = Self::sources(&app, &[], None, &[])?;
        Self::connect(url, app, rules, sources, None)
    }

    fn sources(
        app: &Application,
        remotes: &[crate::plan::realization::RemotePlan],
        tables: Option<&[infra::ReadTable]>,
        placements: &[infra::Placement],
    ) -> Result<Sources> {
        let tables = crate::plan::query::tables::validate(app, tables)?;
        for op in &app.ops {
            if let Action::Workflow(w) = &op.action {
                w.check_serial()?;
                if w.durable_forks && !remotes.is_empty() {
                    return Err("durable forks require local PostgreSQL".into());
                }
            }
        }
        app.queries()
            .map(|(i, q)| {
                Ok((
                    i,
                    catalog::Catalog::prepare(
                        q.storage_sources(app, tables)?,
                        q,
                        app,
                        remotes,
                        tables,
                        placements,
                    )?,
                ))
            })
            .collect()
    }

    fn postgres_pool(url: &str, commit: &str) -> Result<PgPool> {
        let options = postgres_options(url)?.disable_statement_logging().options([
            ("search_path", "pg_catalog"),
            ("standard_conforming_strings", "on"),
            ("statement_timeout", "15000"),
            ("synchronous_commit", commit),
        ]);
        let pool = PgPoolOptions::new()
            .max_connections(6)
            .connect_lazy_with(options);
        Ok(pool)
    }

    fn connect(
        url: &str,
        app: Application,
        rules: Vec<infra::Rule>,
        sources: Sources,
        deployment: Option<Binding>,
    ) -> Result<Self> {
        let commit = deployment.as_ref().map_or("on", Binding::commit);
        let pool = Self::postgres_pool(url, commit)?;
        Ok(Self {
            cutover: Vec::new(),
            stream_workers: Default::default(),
            backfill_worker: Default::default(),
            publication_worker: Default::default(),
            dispatcher: tokio::sync::OnceCell::new(),
            app,
            pool,
            projections: BTreeMap::new(),
            sources,
            partitions: deployment
                .iter()
                .flat_map(|d| &d.infrastructure.placements)
                .map(|p| (p.root_id().to_owned(), p.components.clone()))
                .collect(),
            rules,
            deployment,
            remotes: BTreeMap::new(),
        })
    }

    /// Application-owned partition for trusted offline provisioning.
    pub fn partition(&self) -> &str {
        &self.app.partition
    }

    fn split_recovery(&self) -> bool {
        self.deployment
            .as_ref()
            .is_some_and(Binding::uses_receipt_journal)
    }

    fn pin(&self) -> Json {
        let mut pin = json!({"model":self.app.revision,"partition":self.app.partition,"format":3});
        if let Some(binding) = &self.deployment {
            // Changes to queue settings do not invalidate durable rows. Changes to
            // an authority, its connection or its placements require fresh storage.
            let i = &binding.infrastructure;
            if !binding.publications.is_empty() {
                // Routing aliases and API paths can evolve without moving data.
                pin["publication"] =
                    json!({"queries":binding.publications,"tables":i.materializations});
            }
            if !self.projections.is_empty() {
                pin["publication"]["targets"] = json!(
                    i.resources
                        .iter()
                        .filter(|r| matches!(r, infra::Resource::Projection(_)))
                        .collect::<Vec<_>>()
                );
            }
            if let Some(plan) = &i.page_publication {
                pin["pagePublication"] = json!(plan);
            }
            if let Some(plans) = &i.keyed_publications {
                pin["keyedPublications"] = json!(plans);
                pin["keyedSources"] = json!(
                    binding
                        .keyed
                        .iter()
                        .zip(plans)
                        .map(|((_, evaluator), plan)| {
                            let mut sources = std::collections::BTreeSet::new();
                            for id in evaluator.query.source_ids() {
                                let entry = match i
                                    .read_tables
                                    .iter()
                                    .flatten()
                                    .find(|t| t.subject.id() == id)
                                {
                                    Some(t) => {
                                        ("public", t.table.as_str(), t.subject == plan.subject)
                                    }
                                    None => ("cohesive", "entities", false),
                                };
                                sources.insert(entry);
                            }
                            sources
                        })
                        .collect::<Vec<_>>()
                );
            }
            // Preserve the original update trigger ordinals independently of
            // event subscriptions, which are captured by the receipt writer.
            binding.pin_streams(&mut pin);
            if let Some(receiver) = &binding.participant {
                pin["participant"] = receiver.pin.clone();
            }
            if !binding.flows.is_empty() {
                // Keep all contracts and channel evidence pinned by default.
                // Only scheduling may change across a restart with pending work.
                pin["flows"] = Json::Array(
                    binding
                        .flows
                        .iter()
                        .map(|spec| {
                            let mut contract = json!(spec);
                            if let Json::Object(fields) = &mut contract {
                                fields.remove("execution");
                            }
                            contract
                        })
                        .collect(),
                );
            }
            if let Some(routes) = &binding.entity_impact {
                pin["entityImpact"] = json!(routes);
            }
            if let Some(routes) = &binding.page_impact {
                pin["pageImpact"] = json!(routes);
            }
            if let Some(plan) = &i.backfill {
                pin["backfill"] = json!(plan);
            }
            if let Some(tables) = &i.read_tables {
                pin["readTables"] = json!(tables);
            }
            pin["resources"] = json!(
                i.resources
                    .iter()
                    .filter(|r| matches!(r, infra::Resource::Cosmos(_)))
                    .collect::<Vec<_>>()
            );
            // An index can be installed offline without moving a single
            // subject. Keep the original address pin for the implicit route.
            let placements: Vec<_> = i
                .placements
                .iter()
                .filter_map(|p| {
                    if p.indexes.is_some() && p.components == [infra::Component::Scope] {
                        return None;
                    }
                    Some(infra::Placement {
                        indexes: None,
                        ..p.clone()
                    })
                })
                .collect();
            pin["placements"] = json!(placements);
            pin["coordinator"] = json!(binding.primary.connection);
            if self.automatic_recovery() {
                pin["journal"] = json!(if self.app.atomic_workflows.is_empty() {
                    crate::plan::journal::SERIAL
                } else {
                    crate::plan::journal::SCOPED
                });
                pin["capacity"] = json!(i.admission.capacity);
                if binding.uses_receipt_journal() {
                    pin["execution"] = json!(i.processes);
                }
            }
        }
        pin
    }

    /// Validate the complete declared JSON snapshot before any writes. The
    /// target must be fresh. PostgreSQL and remote provisioning commit separately.
    /// # Errors
    /// Reject undeclared imports, invalid rows, duplicates, dangling references,
    /// incompatible authorities and storage failures. Discard partial stores.
    pub async fn initialize_json(&self, bytes: &[u8]) -> Result<()> {
        let binding = self.deployment.as_ref().ok_or("expected deployment")?;
        if binding
            .imports
            .iter()
            .any(|m| m.mode != infra::ImportMode::Seed)
        {
            return Err("seed requires fresh-store mappings".into());
        }
        let batch = self.app.import_rows(&binding.imports, bytes)?;
        self.install_rows(
            batch
                .rows
                .into_iter()
                .map(|row| (self.app.root(row.root).entity.clone(), row.key, row.body))
                .collect(),
        )
        .await
    }

    /// Install the PostgreSQL tables atomically. Remote provisioning is separate. Each tuple names a
    /// point read for the root, the local identity and its complete state.
    /// A second initialization fails without replacing any existing data.
    pub async fn initialize(&self, rows: Vec<(&str, String, Json)>) -> Result<()> {
        let rows = rows
            .into_iter()
            .map(|(method, id, value)| {
                let (root, body) = self.app.seed(method, &id, value)?;
                Ok((root, id, body))
            })
            .collect::<Result<Vec<_>>>()?;
        self.install_rows(rows).await
    }

    async fn install_rows(&self, rows: Vec<(String, String, Json)>) -> Result<()> {
        let mut values = Vec::with_capacity(rows.len());
        let mut secondary = BTreeMap::<String, Vec<_>>::new();
        for (root, id, body) in rows {
            if self.remotes.contains_key(&root) {
                secondary.entry(root).or_default().push((id, body));
            } else {
                values
                    .push(json!({"root":root,"key":id,"route":self.route(&root,&id),"body":body}));
            }
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        // Refuse a mismatched target before creating the first object.
        if let Some(binding) = &self.deployment {
            let settings = Settings::read(&mut tx).await?;
            let gaps = settings.gaps(binding);
            let mut missing = Vec::new();
            if !settings.writable {
                missing.push(infra::Check::Writable);
            }
            if self.app.receipts.as_ref().is_some_and(|r| r.durable) && !settings.fsync {
                missing.push(infra::Check::Fsync);
            }
            if self.app.has_serialized_roots() && !settings.transaction_locks {
                missing.push(infra::Check::TransactionLocks);
            }
            if !gaps.is_empty() || !missing.is_empty() {
                return Err(format!(
                    "incompatible initialization settings {}",
                    json!({"drift": gaps, "missing": missing})
                ));
            }
        }
        sqlx::raw_sql(
            "
          CREATE SCHEMA cohesive;
          CREATE TABLE cohesive.deployment (pin jsonb NOT NULL);
          CREATE TABLE cohesive.entities (
            root text COLLATE \"C\" NOT NULL, key text COLLATE \"C\" NOT NULL, body jsonb NOT NULL,
            route text[] COLLATE \"C\" NOT NULL,
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            ordinal bigint GENERATED ALWAYS AS IDENTITY, PRIMARY KEY(root,route,key));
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
        if self.automatic_recovery() {
            recovery::install(&mut tx).await?;
        }
        if self.backfill().is_some() {
            sqlx::raw_sql(backfill::INSTALL)
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        self.install_publication(&mut tx).await?;
        let mut pin = self.pin();
        if self.split_recovery() {
            // A fresh pair must not reuse an earlier installation's receipts.
            pin["installation"] = json!(
                sqlx::query_scalar::<_, String>("SELECT gen_random_uuid()::text")
                    .fetch_one(&mut *tx)
                    .await
                    .map_err(database)?
            );
            for remote in self.remotes.values() {
                remote.bind(&pin)?;
            }
        }
        sqlx::query("INSERT INTO cohesive.deployment VALUES ($1)")
            .bind(&pin)
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        sqlx::query(
            "INSERT INTO cohesive.entities(root,key,route,body)
            SELECT root,key,route,body FROM jsonb_to_recordset($1) AS t(root text,key text,route text[],body jsonb)",
        )
        .bind(Json::Array(values))
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        if !self.cutover.is_empty() {
            let install = if self.cutover[0].scope.is_some() {
                include_str!("postgres/keyed.sql")
            } else {
                include_str!("postgres/cutover.sql")
            };
            sqlx::raw_sql(install)
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        if pin.get("pageImpact").is_some() {
            let sql = cutover::capture_sql(
                &self.app,
                self.deployment.as_ref().ok_or("missing deployment")?,
            )?;
            // capture_sql quotes each table identifier and trigger literal via the SQL dialect.
            sqlx::raw_sql(sqlx::AssertSqlSafe(sql.as_str()))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        if ["changeStreams", "eventStreams", "externalStreams"]
            .iter()
            .any(|k| pin.get(k).is_some())
        {
            sqlx::raw_sql(include_str!("postgres/changes.sql"))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        if self.deployment.as_ref().is_some_and(|b| b.uses_scan()) {
            sqlx::raw_sql(include_str!("postgres/scan.sql"))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        if self.deployment.as_ref().is_some_and(|b| b.uses_windows()) {
            sqlx::raw_sql(include_str!("postgres/windows.sql"))
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        self.initialize_deferred(&mut tx).await?;
        self.create_indexes(&mut tx).await?;
        if self
            .inspect_indexes(&mut tx)
            .await?
            .iter()
            .any(|i| !i.valid)
        {
            return Err("secondary index installation mismatch".into());
        }
        if self
            .deployment
            .as_ref()
            .is_some_and(|b| b.participant.is_some())
        {
            super::publication::postgres::install(&mut tx).await?;
        }
        if self.split_recovery() {
            recovery::install_intents(&mut tx).await?;
        }
        if !self.remotes.is_empty() {
            // Direct occurrence IDs share one namespace across stores. Fence the
            // route before dispatch so a lost response cannot be retried elsewhere.
            sqlx::query(
                "CREATE TABLE cohesive.direct_routes (
                instance text COLLATE \"C\" PRIMARY KEY, root text COLLATE \"C\" NOT NULL, key text COLLATE \"C\" NOT NULL)",
            )
            .execute(&mut *tx)
            .await
            .map_err(database)?;
            for (id, remote) in &self.remotes {
                remote
                    .initialize(secondary.remove(id).unwrap_or_default())
                    .await?;
            }
        }
        tx.commit().await.map_err(database)?;
        self.resync_projections().await.map_err(|e| {
            format!("source committed, run resync to finish projection installation: {e}")
        })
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
        self.point_in(i, key, None).await
    }

    async fn point_in(
        &self,
        i: usize,
        key: &str,
        conn: Option<&mut sqlx::PgConnection>,
    ) -> Result<Option<Json>> {
        let op = &self.app.ops[i];
        let Action::Query(q) = &op.action else {
            return Err("expected point read".into());
        };
        let plan = self.app.root(op.root);
        let value: Option<Json> = if let Some(remote) = self.remotes.get(&plan.entity) {
            remote.point(key).await?
        } else {
            let query = sqlx::query_scalar(
                "SELECT body FROM cohesive.entities WHERE root=$1 AND key=$2 AND route=$3",
            )
            .bind(&plan.entity)
            .bind(key)
            .bind(self.route(&plan.entity, key));
            match conn {
                Some(c) => query.fetch_optional(c).await,
                None => query.fetch_optional(&self.pool).await,
            }
            .map_err(database)?
        };
        value
            .map(|v| Ok(json!(q.project(&self.app.decode(plan, key, v)?)?)))
            .transpose()
    }

    /// Evaluate the catalog over a PostgreSQL snapshot and any approved independent read.
    /// Fail the whole read if acquisition exceeds 20,000 rows, after any proven filters.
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
        Ok(q.normalized_rows(self.acquire_rows(i, q, args).await?))
    }

    // HTTP views consume typed rows directly. Only the general query boundary
    // needs a complete JSON copy of the unprojected result.
    async fn acquire_rows(
        &self,
        i: usize,
        q: &crate::plan::query::QueryPlan,
        args: Row,
    ) -> Result<Vec<Row>> {
        self.acquire_rows_in(i, q, args, None).await
    }

    /// Commit one initialization under a newly allocated key.
    pub async fn create(&self, method: &str) -> Result<String> {
        self.create_at(self.app.method(method)?, method).await
    }

    async fn create_at(&self, i: usize, method: &str) -> Result<String> {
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
        let mut tx = self.pool.begin().await.map_err(database)?;
        if self.app.serialized_root(self.app.ops[i].root) {
            concurrency::lock(&mut tx, self.partition(), &plan.entity, &key).await?;
        }
        let row = create.candidate(plan, &key).ok_or("unsafe initializer")?;
        let body = json!(plan.state.object(&row));
        sqlx::query("INSERT INTO cohesive.entities(root,key,route,body) VALUES ($1,$2,$3,$4)")
            .bind(&plan.entity)
            .bind(&key)
            .bind(self.route(&plan.entity, &key))
            .bind(&body)
            .execute(&mut *tx)
            .await
            .map_err(database)?;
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
        self.execute_step(Occurrence::direct(instance), i, key, &cmd)
            .await
            .map_err(TaskError::message)
    }

    async fn execute_step(
        &self,
        id: Occurrence<'_>,
        index: usize,
        key: &str,
        cmd: &Row,
    ) -> TaskResult<Option<Json>> {
        // Preparation is a pure function of pinned input and the command contract.
        // Once storage is involved a lost reply may hide a committed effect.
        let op = self
            .app
            .operation(id, index, key, cmd)
            .map_err(TaskError::Terminal)?;
        if !self.remotes.is_empty() && id.is_direct() {
            let claimed = sqlx::query(
                "INSERT INTO cohesive.direct_routes(instance,root,key)
                VALUES ($1,$2,$3) ON CONFLICT DO NOTHING",
            )
            .bind(id.instance)
            .bind(op.request.root)
            .bind(key)
            .execute(&self.pool)
            .await
            .map_err(database)?;
            if claimed.rows_affected() == 0 {
                let (root, claimed_key): (String, String) =
                    sqlx::query_as("SELECT root,key FROM cohesive.direct_routes WHERE instance=$1")
                        .bind(id.instance)
                        .fetch_one(&self.pool)
                        .await
                        .map_err(database)?;
                if root != op.request.root || claimed_key != key {
                    return Err(TaskError::Deferred(
                        "operation occurrence reused with different authority".into(),
                    ));
                }
            }
        } else if self.split_recovery() {
            self.claim_intent(&op.request).await?;
        }
        if let Some(remote) = self.remotes.get(op.request.root) {
            let Some(item) = remote.session(key).await? else {
                return Ok(None);
            };
            op.execute(item).await.map_err(TaskError::Deferred)
        } else {
            let mut step = Step::new(self);
            if self.app.serialized_root(self.app.ops[index].root) {
                step.acquire(self.partition(), op.request.root, key).await?;
            }
            op.execute(step).await.map_err(TaskError::Deferred)
        }
    }

    /// Run a finite serial workflow once under a durable occurrence. A
    /// completed invocation replays its outcome. An interrupted traversal
    /// requires recovery and must never re-evaluate reads or pick new steps.
    pub async fn workflow(&self, method: &str, instance: &str, args: Json) -> Result<String> {
        self.workflow_at(self.app.method(method)?, method, instance, args)
            .await
    }

    async fn workflow_at(
        &self,
        operation: usize,
        method: &str,
        instance: &str,
        args: Json,
    ) -> Result<String> {
        if self.automatic_recovery() {
            return Err("use admit_workflow for automatic recovery".into());
        }
        let Action::Workflow(w) = &self.app.ops[operation].action else {
            return Err("expected workflow".into());
        };
        if !opaque(instance) {
            return Err("invalid workflow instance".into());
        }
        let request = w.bind(&self.app, object(args.clone())?)?;
        if w.atomic_isolation.is_some() || !w.scopes.is_empty() {
            return self
                .atomic_workflow(w.atomic_isolation, instance, method, &args, &request)
                .await;
        }
        // Unscoped invocations must publish the claim before the first read.
        if let Some(found) = Self::claim(
            &mut *self.pool.acquire().await.map_err(database)?,
            instance,
            method,
            &args,
        )
        .await?
        {
            return Ok(found);
        }
        let (outcome, failed) = request
            .walk(
                &self.app,
                &Execution(self, instance, None),
                &|i, a| async move { Ok(self.acquire(i, a).await?) },
                &TaskError::Deferred,
            )
            .await
            .map_err(TaskError::message)?
            .ok_or("missing workflow outcome")?;
        if failed {
            return Err("workflow failed".into());
        }
        Self::complete(
            &mut *self.pool.acquire().await.map_err(database)?,
            instance,
            outcome,
        )
        .await?;
        Ok(outcome.into())
    }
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

/// Only a definitive task failure may close a durable invocation. Storage,
/// inspection and journal errors leave the original occurrence pending.
#[derive(Debug)]
enum TaskError {
    Terminal(String),
    Deferred(String),
}

type TaskResult<T> = std::result::Result<T, TaskError>;

impl From<String> for TaskError {
    fn from(reason: String) -> Self {
        Self::Deferred(reason)
    }
}

impl TaskError {
    fn message(self) -> String {
        match self {
            Self::Terminal(reason) | Self::Deferred(reason) => reason,
        }
    }
}

struct Execution<'a>(
    &'a PostgresApplication,
    &'a str,
    Option<&'a recovery::Replay>,
);

impl StepExecutor<TaskError> for Execution<'_> {
    fn invalid_binding(
        &self,
        reason: String,
        _: &(impl Fn(String) -> TaskError + Sync),
    ) -> TaskError {
        TaskError::Terminal(reason)
    }

    fn immediate(&self) -> bool {
        false
    }
    async fn observe<F: Future<Output = TaskResult<bool>> + Send>(
        &self,
        slot: usize,
        action: F,
    ) -> TaskResult<bool> {
        match self.2 {
            Some(replay) => replay.observe(&self.0.pool, self.1, slot, action).await,
            None => action.await,
        }
    }

    async fn round(
        &self,
        slots: &[usize],
        action: impl Future<Output = TaskResult<Vec<bool>>> + Send,
    ) -> TaskResult<Vec<bool>> {
        let replay = self
            .2
            .ok_or_else(|| TaskError::Deferred("fork requires durable dispatch".into()))?;
        replay.round(&self.0.pool, self.1, slots, action).await
    }

    async fn capture(
        &self,
        slot: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
        field: Option<&str>,
        _invalid: &(impl Fn(String) -> TaskError + Sync),
    ) -> TaskResult<Option<Json>> {
        let replay = self.2.ok_or("missing result journal".to_owned())?;
        let action = async {
            let Some(mut row) = self.result(slot, op, key, command).await? else {
                return Ok(None);
            };
            if let Some(field) = field {
                return Ok(Some(
                    row.get_mut(field)
                        .ok_or("missing captured field".to_owned())?
                        .take(),
                ));
            }
            if command.is_some() {
                // Never expose the private snapshot, events or attestation.
                return Ok(Some(
                    serde_json::json!({"applied":row["applied"],"outcome":row["outcome"]}),
                ));
            }
            Ok(Some(row))
        };
        replay.capture(&self.0.pool, self.1, slot, action).await
    }

    async fn invoke(
        &self,
        slot: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
    ) -> TaskResult<bool> {
        Ok(self
            .result(slot, op, key, command)
            .await?
            .is_some_and(|v| command.is_none() || v["applied"] == true))
    }
}

impl Execution<'_> {
    async fn result(
        &self,
        slot: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
    ) -> TaskResult<Option<Json>> {
        match command {
            Some(cmd) => {
                self.0
                    .execute_step(
                        Occurrence {
                            instance: self.1,
                            step: slot as i64,
                        },
                        op,
                        key,
                        cmd,
                    )
                    .await
            }
            None => Ok(self.0.point(op, key).await?),
        }
    }
}

#[cfg(unix)]
mod effects;
