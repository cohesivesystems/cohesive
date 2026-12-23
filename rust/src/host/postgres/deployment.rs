//! Independent admission of the Lean deployment export. Inspect the application
//! using its original bytes so infrastructure edits do not change its digest.
mod advice;

use super::{Application, PostgresApplication, Result, database, infra, json, qualification};
use crate::plan::{Artifact, realization::RemotePlan, strict::Exact};
use infra::{DeploymentSpec, Durability, EntityExecution, Gap, Isolation, ProcessExecution};
use serde::Serialize;
use serde_json::value::RawValue;
use sqlx::{Postgres, Transaction};

impl Binding {
    // Include generated detail routes and deployment controls in the same namespace.
    pub(super) fn route_taken(
        &self,
        app: &Application,
        paths: &[(String, String)],
        name: &str,
        path: &str,
    ) -> bool {
        let conflicts = |other: &str| crate::plan::application::overlaps(other, path, true);
        app.routes
            .iter()
            .any(|r| r.name == name || conflicts(&r.path))
            || self.stream_gets.iter().flatten().any(|r| r.name == name)
            || self.controls.keys().any(|p| conflicts(p))
            || self
                .infrastructure
                .pages()
                .any(|p| p.control.as_deref().is_some_and(conflicts))
            || self
                .backfill
                .iter()
                .any(|b| b.paths.iter().any(|p| conflicts(p)))
            || paths
                .iter()
                .any(|(n, p): &(String, String)| n == name || conflicts(p))
    }
}

fn participant_pin<S: serde::Serializer>(
    receiver: &Option<std::sync::Arc<super::participant::Receiver>>,
    serializer: S,
) -> std::result::Result<S::Ok, S::Error> {
    receiver.as_ref().map(|r| &r.pin).serialize(serializer)
}

#[derive(Clone, Serialize)]
pub(super) struct Binding {
    profile: &'static str,
    pub(super) fingerprint: String,
    pub(super) infrastructure: crate::plan::publication::Stores,
    #[serde(rename = "streamGets", skip_serializing_if = "Option::is_none")]
    pub(super) stream_gets: Option<Vec<infra::MaterializedGet>>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) corrections: Vec<super::correction::Route>,
    #[serde(rename = "groupedReads", skip_serializing_if = "Vec::is_empty")]
    pub(super) grouped_reads: Vec<super::grouped::Route>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) lookups: Vec<super::lookup::Lookup>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub(super) flows: Vec<infra::FlowPlan>,
    #[serde(
        skip_serializing_if = "Option::is_none",
        serialize_with = "participant_pin"
    )]
    pub(super) participant: Option<std::sync::Arc<super::participant::Receiver>>,
    #[serde(skip)]
    pub(super) destinations: std::collections::BTreeMap<usize, crate::plan::flow::Flow>,
    #[serde(skip)]
    pub(super) stores: Vec<infra::StreamStore>,
    #[serde(skip)]
    pub(super) controls: std::collections::BTreeMap<String, super::changes::Control>,
    #[serde(skip)]
    pub(super) retained: super::retained::Plan,
    /// Admitted producer → event IDs and revisions. Never supplied by the operator.
    #[serde(skip)]
    pub(super) outbox: super::changes::Subscriptions,
    /// Prepared from the pinned declaration. Never infer an operation during a refresh.
    #[serde(skip)]
    pub(super) keyed: Vec<(usize, crate::KeyedEvaluator)>,
    #[serde(rename = "pageImpact", skip_serializing_if = "Option::is_none")]
    pub(super) page_impact:
        Option<std::collections::BTreeMap<String, crate::plan::query::impact::Impact>>,
    #[serde(rename = "entityImpact", skip_serializing_if = "Option::is_none")]
    pub(super) entity_impact:
        Option<std::collections::BTreeMap<String, crate::plan::query::impact::Impact>>,
    pub(super) publications: Vec<infra::PublicationPlan>,
    #[serde(rename = "materializedGets")]
    materialized_gets: Vec<infra::MaterializedGet>,
    #[serde(skip)]
    pub(super) readers: Vec<crate::plan::publication::Published>,
    #[serde(skip)]
    pub(super) backfill: Option<crate::plan::query::tables::BackfillSql>,
    witnesses: Vec<infra::Witness>,
    // Reconstructed from the linked application for inspection, never supplied by the operator.
    #[serde(rename = "durableWorkflows")]
    durable_workflows: Vec<crate::plan::Target>,
    #[serde(rename = "atomicWorkflows", skip_serializing_if = "Vec::is_empty")]
    atomic_workflows: Vec<(crate::plan::Target, Isolation)>,
    // Aligned with atomicWorkflows in a mixed deployment. Corrections
    // occupy their own slots even when they use the forward authority.
    #[serde(rename = "atomicResources", skip_serializing_if = "Vec::is_empty")]
    atomic_resources: Vec<String>,
    #[serde(skip)]
    pub(super) primary: infra::Postgres,
    #[serde(skip)]
    pub(super) imports: Vec<crate::plan::import::Prepared>,
}

impl Binding {
    // Offline admission already requires exactly one coordinator. Independent
    // projections are sinks and do not introduce a second capture authority.
    pub(super) fn local_capture(&self) -> bool {
        self.primary.durability == infra::Durability::Synchronous
            && !self
                .infrastructure
                .resources
                .iter()
                .any(|r| matches!(r, infra::Resource::Cosmos(_)))
    }

    pub(super) fn uses_journal(&self) -> bool {
        !matches!(self.infrastructure.processes, ProcessExecution::HostLocal)
    }

    pub(super) fn uses_receipt_journal(&self) -> bool {
        matches!(
            self.infrastructure.processes,
            ProcessExecution::PostgresReceiptJournal(_)
        )
    }

    pub(super) fn commit(&self) -> &'static str {
        match self.primary.durability {
            Durability::Synchronous => "on",
            Durability::Asynchronous => "off",
        }
    }

    // Validate the linked operations independently of the author's placement
    // check. Consent to independent query results supplies no atomic snapshot.
    fn plan_scopes(&mut self, app: &Application, remotes: &[RemotePlan]) -> Result<()> {
        if !self.uses_receipt_journal() {
            return Err("mixed atomic blocks require the independent receipt journal".into());
        }
        for op in &app.ops {
            let super::Action::Workflow(w) = &op.action else {
                continue;
            };
            let mut resources = vec![self.primary.connection.clone(); w.scopes.len()];
            w.visit_scopes(|slot, index, single| {
                let task = &app.ops[index];
                let remote = remotes.iter().find(|r| match task.action {
                    super::Action::Catalog(_) => r.reads.contains(&index),
                    _ => app.root(task.root).entity == r.root,
                });
                if let Some(r) = remote {
                    if !single || !matches!(task.action, super::Action::Command(_)) {
                        return Err(format!("{}: independent atomic block {slot} requires one command with an explicit abort", r.root));
                    }
                    resources[slot].clone_from(&r.spec.offer.connection);
                }
                Ok(())
            })?;
            self.atomic_resources.extend(resources);
        }
        Ok(())
    }

    fn validate(&self, app: &Application) -> Result<()> {
        let i = &self.infrastructure;
        let mut gaps = Vec::new();
        if i.backfill.is_some() && self.primary.durability != Durability::Synchronous {
            gaps.push(Gap::DurabilityConflict);
        }
        if i.id.trim_ascii().is_empty() || !(1..1 << 53).contains(&i.revision) {
            gaps.push(Gap::InvalidIdentity);
        }
        if !(1..1 << 53).contains(&self.primary.version) {
            gaps.push(Gap::InvalidVersion);
        }
        if self.primary.isolation != Isolation::ReadCommitted {
            gaps.push(Gap::UnsupportedIsolation);
        }
        // A transaction-level advisory lock takes a snapshot before it
        // waits. Serialized commands require a fresh observation afterwards.
        let fixed_snapshot = self
            .atomic_workflows
            .iter()
            .any(|(_, iso)| *iso != Isolation::ReadCommitted)
            || self.imports.iter().any(|m| {
                m.scope
                    .as_ref()
                    .is_some_and(|s| s.isolation != Isolation::ReadCommitted)
            });
        if app.has_serialized_roots() && fixed_snapshot {
            gaps.push(Gap::SnapshotBeforeSubjectLock);
        }
        match &app.receipts {
            None => gaps.push(Gap::ReceiptsRequired),
            Some(r) if r.durable && self.primary.durability != Durability::Synchronous => {
                gaps.push(Gap::DurabilityConflict)
            }
            Some(_) => {}
        }
        if app.has_serialized_roots() && i.entities != EntityExecution::KeyedTransactions {
            gaps.push(Gap::SerializedCommandsUnavailable);
        }
        if i.entities == EntityExecution::ExclusiveTurns {
            gaps.push(Gap::ExclusiveTurnsUnavailable);
        }
        if let ProcessExecution::PostgresJournal(connection)
        | ProcessExecution::PostgresReceiptJournal(connection) = &i.processes
            && (connection != &self.primary.connection
                || !app.receipts.as_ref().is_some_and(|r| r.durable)
                || self.primary.durability != Durability::Synchronous
                || i.placements.iter().any(|p| p.resource != *connection)
                    != self.uses_receipt_journal()
                || i.admission.accept_loss.is_some())
        {
            gaps.push(Gap::SchedulerUnavailable);
        }
        if !(1..=infra::ADMISSION_LIMIT).contains(&i.admission.capacity) {
            gaps.push(Gap::InvalidCapacity);
        }
        if !self.uses_journal()
            && !i.admission.accept_loss.as_ref().is_some_and(|a| {
                !a.owner.trim_ascii().is_empty() && !a.reason.trim_ascii().is_empty()
            })
        {
            gaps.push(Gap::AdmissionLossUnaccepted);
        }
        if !self.uses_journal() {
            gaps.extend(
                self.durable_workflows
                    .iter()
                    .cloned()
                    .map(Gap::WorkflowDurabilityUnavailable),
            );
        }
        if !gaps.is_empty() {
            return Err(format!("deployment blocked {}", json!(gaps)));
        }
        Ok(())
    }
}

/// A linked deployment, validated without opening a database or resolving a URL.
pub struct PostgresDeployment {
    binding: Binding,
    app: Application,
    rules: Vec<infra::Rule>,
    sources: super::Sources,
    remotes: Vec<RemotePlan>,
}

impl PostgresDeployment {
    pub(crate) fn into_application(self) -> Application {
        self.app
    }

    /// Render idempotent DDL for the declared optional point lookup tables.
    /// Apply with a migration role before verifying and serving the deployment.
    /// Existing objects are checked at verification, never altered by this script.
    pub fn lookup_schema_sql(&self) -> String {
        self.binding
            .lookups
            .iter()
            .map(|l| l.schema.as_str())
            .collect()
    }

    /// Render the incremental capture upgrade for the admitted deployment.
    /// Apply in a transaction against the matching pin while publication is stopped.
    /// # Errors
    /// Returns an error for deployments without incremental page capture.
    pub fn page_capture_sql(&self) -> Result<String> {
        super::cutover::capture_sql(&self.app, &self.binding)
    }

    /// Admit the online conversion extension supplied by the trusted migration host.
    /// # Errors
    /// Reject missing conversion guarantees before serving any requests.
    pub fn connect_online(
        self,
        primary: (&str, &str),
        gateways: &[(&str, u16)],
        migration: &[crate::PageSourceGuarantee],
    ) -> Result<PostgresApplication> {
        self.connect_online_databases(primary, gateways, &[], migration)
    }

    /// Bind online conversion evidence and all named projection databases together.
    /// Evidence belongs to the coordinator's migration host. Projection databases
    /// keep their independent bindings and durability checks.
    /// # Errors
    /// Rejects incomplete conversion evidence before validating connection settings.
    pub fn connect_online_databases(
        self,
        primary: (&str, &str),
        gateways: &[(&str, u16)],
        databases: &[(&str, &str)],
        migration: &[crate::PageSourceGuarantee],
    ) -> Result<PostgresApplication> {
        let mut observed = crate::host::pages::POSTGRES.to_vec();
        observed.extend_from_slice(migration);
        crate::host::pages::admit(&self.binding.infrastructure, &observed, true)?;
        self.bind_databases(primary, gateways, databases)
    }

    /// Compatibility entry for the original page snapshot API.
    /// # Errors
    /// Propagates the admission errors of [Self::bind_keyed].
    pub fn bind_page(
        self,
        observed: &[crate::PageSourceGuarantee],
        online: bool,
    ) -> Result<crate::PageEvaluator> {
        self.bind_keyed(observed, online)
    }

    /// Extract the keyed computation for a trusted external snapshot provider.
    /// # Errors
    /// Fails before evaluation if this adapter cannot support the requested plan.
    pub fn bind_keyed(
        self,
        observed: &[crate::PageSourceGuarantee],
        online: bool,
    ) -> Result<crate::KeyedEvaluator> {
        let spec = &self.binding.infrastructure;
        crate::host::pages::admit(spec, observed, online)?;
        let mut evaluators = self.binding.keyed.into_iter();
        let (_, evaluator) = evaluators.next().ok_or("no page publication")?;
        if evaluators.next().is_some() {
            return Err("multiple publications require bind_materialization".into());
        }
        Ok(evaluator)
    }

    /// Select an exact logical revision without consuming the other bindings.
    /// # Errors
    /// Rejects incomplete source evidence or an unknown materialization.
    pub fn bind_materialization(
        &self,
        id: &str,
        revision: u64,
        observed: &[crate::PageSourceGuarantee],
        online: bool,
    ) -> Result<crate::KeyedEvaluator> {
        crate::host::pages::admit(&self.binding.infrastructure, observed, online)?;
        self.binding
            .keyed
            .iter()
            .find(|(_, k)| k.identity() == Some((id, revision)))
            .map(|(_, k)| k.clone())
            .ok_or_else(|| format!("unknown materialization {id}@{revision}"))
    }

    /// Check the envelope, policies, linked catalog and supported execution profile.
    /// # Errors
    /// Invalid declarations or unsupported workflows cannot be published or run.
    pub fn load(bytes: &[u8]) -> Result<Self> {
        let (fingerprint, raw) = Artifact::verified_parts(bytes)?;
        let Exact(value) = serde_json::from_str(raw).map_err(|e| format!("deployment: {e}"))?;
        let spec: DeploymentSpec<&RawValue> =
            serde_json::from_str(raw).map_err(|e| format!("deployment: {e}"))?;
        let profile = if spec
            .infrastructure
            .read_tables
            .iter()
            .flatten()
            .any(|t| t.scaled.is_some())
        {
            infra::SCALED_DEPLOYMENT
        } else {
            infra::DEPLOYMENT
        };
        if spec.profile != profile
            || value["infrastructure"] != json!(spec.infrastructure)
            || value["witnesses"] != json!(spec.witnesses)
        {
            return Err("unsupported deployment profile or malformed infrastructure".into());
        }
        let mut coordinators = spec
            .infrastructure
            .resources
            .iter()
            .filter_map(|r| match r {
                infra::Resource::Postgres(pg) => Some(pg),
                _ => None,
            });
        let primary = coordinators
            .next()
            .filter(|_| coordinators.next().is_none())
            .ok_or_else(|| format!("deployment blocked {}", json!([Gap::InvalidCoordinator])))?
            .clone();
        let program = crate::plan::package_raw(spec.program)?;
        let mut app = match spec
            .infrastructure
            .pages()
            .find_map(|p| p.computation.as_ref())
        {
            Some(plan) => Application::for_publication(program.as_bytes(), &plan.query)?,
            None => Application::load(program.as_bytes())?,
        };
        if app.service.is_some()
            && (!spec.materialized_gets.is_empty()
                || spec.stream_gets.is_some()
                || spec.grouped_reads.is_some()
                || spec.corrections.is_some())
        {
            return Err("deployment-only endpoints cannot extend an explicit service".into());
        }
        let readers = crate::plan::publication::Published::link(
            &mut app,
            &spec.infrastructure,
            &primary,
            &spec.publications,
            &spec.materialized_gets,
            &fingerprint,
        )?;
        if value["flows"] != json!(spec.flows) {
            return Err("malformed deployment flows".into());
        }
        if value["participant"] != json!(spec.participant)
            || (spec.participant.is_none() && value.get("participant").is_some())
        {
            return Err("malformed participant binding".into());
        }
        if spec.flows.as_ref().is_some_and(Vec::is_empty) {
            return Err("empty flow binding".into());
        }
        let mut binding = Binding {
            flows: spec.flows.unwrap_or_default(),
            participant: None,
            destinations: Default::default(),
            stores: spec
                .infrastructure
                .stream_stores
                .clone()
                .unwrap_or_default(),
            atomic_resources: Vec::new(),
            durable_workflows: app.durable_workflows.clone(),
            atomic_workflows: app.atomic_workflows.clone(),
            readers,
            corrections: Vec::new(),
            grouped_reads: Vec::new(),
            lookups: Vec::new(),
            stream_gets: spec.stream_gets,
            controls: Default::default(),
            outbox: Default::default(),
            retained: Default::default(),
            keyed: Vec::new(),
            page_impact: None,
            entity_impact: None,
            publications: spec.publications,
            materialized_gets: spec.materialized_gets,
            primary,
            witnesses: spec.witnesses,
            profile,
            fingerprint,
            backfill: spec
                .infrastructure
                .backfill
                .as_ref()
                .map(|b| {
                    crate::plan::query::tables::backfill(
                        &app,
                        b,
                        spec.infrastructure.read_tables.as_deref(),
                    )
                })
                .transpose()?,
            imports: app.prepare_imports(&spec.infrastructure.imports)?,
            infrastructure: spec.infrastructure,
        };
        binding.validate(&app)?;
        super::flows::link(&app, &mut binding)?;
        super::changes::link(&app, &mut binding)?;
        super::cutover::validate(&app, &mut binding)?;
        binding.retained = super::retained::Plan::link(&binding)?;
        let (mut app, rules) = qualification::bind(app)?;
        let (expected, remotes) =
            app.storage_plan(&binding.infrastructure, &binding.primary, &rules)?;
        if let Some(plan) = spec.participant {
            if !remotes.is_empty() {
                return Err("participant.wrongAuthority".into());
            }
            binding.participant = Some(super::participant::Receiver::link(
                &app,
                &value["program"]["application"],
                &binding,
                plan,
            )?);
        }
        for (slot, op) in app.ops.iter().enumerate() {
            if matches!(&op.action,super::Action::Workflow(w) if w.exchanges().next().is_some()) {
                if binding.participant.is_none() {
                    return Err("participant.unbound".into());
                }
                if app.lines.values().any(|s| *s == slot)
                    || app.routes.iter().any(|r| r.operation == slot)
                    || binding
                        .destinations
                        .values()
                        .any(|f| f.sink.operation == slot)
                {
                    return Err("participant.exclusiveStart".into());
                }
            }
        }
        if binding.uses_journal() && app.ops.iter().any(|op| {
            matches!(&op.action, super::Action::Workflow(w) if w.atomic_isolation.is_some())
        }) {
            return Err("whole-attempt atomic workflows require host-local admission".into());
        }
        if !binding.publications.is_empty() && !remotes.is_empty() {
            return Err("publication requires a single PostgreSQL authority".into());
        }
        if !binding.atomic_workflows.is_empty() && !remotes.is_empty() {
            binding.plan_scopes(&app, &remotes)?;
        }
        if !remotes.is_empty()
            && binding
                .imports
                .iter()
                .any(|m| m.mode != infra::ImportMode::Seed)
        {
            return Err("insert, upsert and invoke require a single PostgreSQL authority".into());
        }
        if expected != binding.witnesses {
            return Err("deployment storage witness mismatch".into());
        }
        let mut sources = PostgresApplication::sources(
            &app,
            &remotes,
            binding.infrastructure.read_tables.as_deref(),
        )?;
        if spec.lookups.is_some() && !remotes.is_empty() {
            return Err("point lookups require one PostgreSQL authority".into());
        }
        binding.lookups = super::lookup::link(&mut app, &binding, spec.lookups)?;
        let mut paths = Vec::new();
        binding.corrections =
            super::correction::link(&app, &binding, &mut paths, spec.corrections)?;
        if spec.grouped_reads.is_some() && !remotes.is_empty() {
            return Err("grouped reads require one PostgreSQL authority".into());
        }
        binding.grouped_reads =
            super::grouped::link(&app, &binding, &mut paths, spec.grouped_reads)?;
        let infra = &binding.infrastructure;
        if binding.page_impact.is_some()
            && let Some(page) = &infra.page_publication
            && let Some((operation, keyed)) = binding.keyed.first()
            && let Some(sql) = crate::plan::query::tables::page_statement(
                &keyed.query,
                infra.read_tables.as_deref().unwrap_or_default(),
                page,
                &infra.placements,
                &app.partition,
            )?
        {
            sources
                .get_mut(operation)
                .ok_or("missing page source")?
                .bind_page(sql);
        }
        Ok(Self {
            binding,
            app,
            rules,
            sources,
            remotes,
        })
    }

    /// Project read-only catalog views into a pinned TypeScript client.
    /// # Errors
    /// Returns an error when no views were declared.
    pub fn view_typescript(&self) -> Result<String> {
        self.app.view_typescript()
    }

    /// Project the admitted workflow POST and GET pairs for this deployment.
    /// # Errors
    /// Returns an error when no such bindings were declared.
    pub fn workflow_typescript(&self) -> Result<String> {
        self.app.workflow_typescript()
    }

    /// Maximum retained request identities for this deployment's polling host.
    pub fn admission_capacity(&self) -> usize {
        self.binding.infrastructure.admission.capacity as usize
    }

    /// Logical connection name of the sole PostgreSQL coordinator.
    pub fn coordinator_name(&self) -> &str {
        &self.binding.primary.connection
    }

    /// Supply the operator secret at runtime. Initialize offline or verify before serving.
    /// # Errors
    /// Rejects unsupported connection settings.
    pub fn connect(self, url: &str) -> Result<PostgresApplication> {
        let name = self.coordinator_name().to_owned();
        self.connect_resources((&name, url), &[])
    }

    /// Bind the named coordinator and every declared item to a loopback gateway.
    /// Each entry supplies a logical name and port. Order has no meaning.
    /// # Errors
    /// Reject missing, duplicated, extra or zero-port bindings before creating a pool.
    pub fn connect_resources(
        self,
        primary: (&str, &str),
        gateways: &[(&str, u16)],
    ) -> Result<PostgresApplication> {
        self.connect_databases(primary, gateways, &[])
    }

    /// PostgreSQL projection URLs required in addition to the coordinator.
    pub fn projection_names(&self) -> impl Iterator<Item = &str> {
        self.binding
            .infrastructure
            .resources
            .iter()
            .filter_map(|r| match r {
                infra::Resource::Projection(db) => Some(db.connection.as_str()),
                _ => None,
            })
    }

    /// Resolve every named database and gateway before starting a worker.
    /// # Errors
    /// Reject missing, extra or duplicate bindings and unsupported URL settings.
    pub fn connect_databases(
        self,
        primary: (&str, &str),
        gateways: &[(&str, u16)],
        databases: &[(&str, &str)],
    ) -> Result<PostgresApplication> {
        crate::host::pages::admit(
            &self.binding.infrastructure,
            crate::host::pages::POSTGRES,
            false,
        )?;
        self.bind_databases(primary, gateways, databases)
    }

    fn bind_databases(
        self,
        primary: (&str, &str),
        gateways: &[(&str, u16)],
        databases: &[(&str, &str)],
    ) -> Result<PostgresApplication> {
        let mut projections = std::collections::BTreeMap::new();
        for &(name, url) in databases {
            if !self.projection_names().any(|n| n == name) || projections.contains_key(name) {
                return Err("unknown or duplicate projection database".into());
            }
            projections.insert(
                name.to_owned(),
                PostgresApplication::postgres_pool(url, "on")?,
            );
        }
        if self.projection_names().count() != projections.len() {
            return Err("missing projection database".into());
        }
        if primary.0 != self.binding.primary.connection {
            return Err("wrong coordinator connection".into());
        }
        let mut ports = std::collections::BTreeMap::new();
        for &(name, port) in gateways {
            if port == 0 || ports.insert(name, port).is_some() {
                return Err("invalid or duplicate gateway connection".into());
            }
        }
        let mut targets = Vec::new();
        for plan in self.remotes {
            let port = ports
                .remove(plan.spec.offer.connection.as_str())
                .ok_or("missing Cosmos connection")?;
            targets.push((plan, port));
        }
        let mut publications = Vec::with_capacity(self.binding.keyed.len());
        for (slot, plan) in self.binding.infrastructure.pages().enumerate() {
            let port = *ports
                .get(plan.connection.as_str())
                .ok_or("missing Elasticsearch connection")?;
            let scope = self
                .binding
                .infrastructure
                .keyed_publications
                .as_ref()
                .map(|_| slot as i32);
            publications.push(super::cutover::Publication::new(port, plan.clone(), scope));
        }
        for plan in self.binding.infrastructure.pages() {
            ports.remove(plan.connection.as_str());
        }
        if !ports.is_empty() {
            return Err("undeclared gateway connection".into());
        }
        let mut app = PostgresApplication::connect(
            primary.1,
            self.app,
            self.rules,
            self.sources,
            Some(self.binding),
        )?;
        app.cutover = publications;
        app.projections = projections;
        for (plan, port) in targets {
            let remote = super::cosmos::Remote::new(plan, app.partition(), port);
            if !app.split_recovery() {
                remote.bind(&app.pin())?;
            }
            app.remotes.insert(remote.root.clone(), remote);
        }
        Ok(app)
    }
}

/// Session observations are distinct from declared policy. Probe in the same
/// transaction as initialization or catalog inspection, using the session default for serving.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Settings {
    pub(super) writable: bool,
    pub(super) fsync: bool,
    pub(super) transaction_locks: bool,
    pub(super) synchronous_commit: String,
    version: i32,
    isolation: String,
}

impl Settings {
    pub(super) async fn read(tx: &mut Transaction<'_, Postgres>) -> Result<Self> {
        let (writable, fsync, synchronous_commit, version, isolation, transaction_locks) =
            sqlx::query_as(
                "SELECT current_setting('transaction_read_only') = 'off',
                    current_setting('fsync') = 'on', current_setting('synchronous_commit'),
                    current_setting('server_version_num')::integer / 10000,
                    current_setting('default_transaction_isolation'),
                    has_function_privilege('pg_catalog.pg_advisory_xact_lock(bigint)', 'EXECUTE')",
            )
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
        Ok(Self {
            writable,
            fsync,
            transaction_locks,
            synchronous_commit,
            version,
            isolation,
        })
    }

    pub(super) fn check_projection(&self, version: u64) -> Result<()> {
        if self.writable
            && self.fsync
            && self.synchronous_commit == "on"
            && self.isolation == "read committed"
            && self.version as u64 == version
        {
            Ok(())
        } else {
            Err("incompatible projection database settings".into())
        }
    }

    pub(super) fn gaps(&self, binding: &Binding) -> Vec<Gap> {
        let mut gaps = Vec::new();
        if self.version as u64 != binding.primary.version {
            gaps.push(Gap::ServerVersion);
        }
        if self.isolation != "read committed" {
            gaps.push(Gap::TransactionIsolation);
        }
        if self.synchronous_commit != binding.commit()
            || ((binding.backfill.is_some()
                || !binding.streams().is_empty()
                || !binding.keyed.is_empty()
                || !binding.publications.is_empty())
                && !self.fsync)
        {
            gaps.push(Gap::CommitMode);
        }
        gaps
    }
}
