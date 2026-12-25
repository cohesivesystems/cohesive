//! Link named operations once. Endpoints and finite workflow edges store indices.
//! No workflow step dispatches through HTTP or looks up a mutable revision.
#[cfg(feature = "host")]
mod process;
mod service;
use super::{
    Check, Plan, Repository,
    codec::{ApplicationSpec, Endpoint, ErrorBody, RequestBody, SubjectCondition},
    collection, frame, reads, valid_id, validate_path,
};
#[cfg(any(feature = "databases", all(unix, feature = "host")))]
pub(crate) use process::Request;
#[cfg(all(unix, feature = "host"))]
pub(crate) use process::Work;
#[cfg(feature = "host")]
pub(super) use process::dependencies as workflow_dependencies;
#[cfg(all(feature = "databases", unix))]
pub(crate) use process::{
    Activation, BoundScope, ChildMode, ChildRound, MAX_BLOCKS, MatchPlan, OutboundMessage,
    ProtocolSend, Saved, ScopeJournal, Serial, SerialExit, Snapshot,
};
#[cfg(feature = "databases")]
pub(crate) use process::{StepExecutor, TransactionEnd};
#[cfg(feature = "host")]
use serde_json::Value as Json;
use serde_json::value::RawValue;
use std::collections::{BTreeMap, BTreeSet};
#[cfg(feature = "host")]
use std::sync::Arc;

pub(super) use super::model::{Target, check_target};

// Borrow nested documents for the lifetime of admission. Query placement
// pins use the exact bytes, and process diagnostics need the target first.
// Wasm checks catalog presence before interpreting either native-only body.
type Spec<'a> = ApplicationSpec<&'a RawValue, &'a RawValue>;

fn catalog(model: &RawValue) -> Check<Spec<'_>> {
    serde_json::from_str(model.get()).map_err(|e| format!("application: {e}"))
}

pub(crate) enum Action {
    Command(Box<Plan>),
    Query(reads::Prepared),
    #[cfg(feature = "host")]
    Catalog(Arc<super::query::QueryPlan>),
    Create(collection::Prepared),
    #[cfg(feature = "host")]
    Workflow(Box<process::Prepared>),
}

/// Receipt requirements resolved once, independently of endpoint exposure.
/// The map contains command slot → initializer slot for absent subjects.
#[cfg(feature = "host")]
pub(crate) struct Receipts {
    pub(crate) durable: bool,
    pub(crate) creates: BTreeMap<usize, usize>,
    /// Root slots requiring serialization from observation through commit.
    pub(crate) serialized: BTreeSet<usize>,
}

pub(crate) struct Operation {
    #[cfg(feature = "databases")]
    pub(super) id: String,
    // Deployment imports link after the endpoint linker has been dropped.
    #[cfg(feature = "databases")]
    pub(super) revision: u64,
    pub(crate) root: usize,
    pub(crate) action: Action,
}

// The projection belongs to the endpoint, never to the transition.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum Projection {
    Standard,
    Decision,
    Row(usize),
}

/// One validated pair. Both routes reference the same operation and policy.
/// The journal key is private to this binding, independent of JSON Lines exposure.
#[cfg(feature = "databases")]
pub(crate) struct WorkflowHttp {
    pub(crate) key: String,
    pub(crate) identity: String,
    pub(crate) poll_path: String,
    pub(crate) results: Vec<(String, Option<String>)>,
}

/// Only receipt deployments can bind a workflow pair or a catalog view.
#[cfg(feature = "databases")]
pub(crate) enum HttpBinding {
    Direct,
    Workflow(Arc<WorkflowHttp>),
    View(Arc<super::view::View>),
    // The execution program retains its own digest. These routes are pinned
    // to the deployment that introduced the physical reader.
    Materialized { index: usize, revision: String },
    Lookup { index: usize, revision: String },
    Transaction { query: usize },
}

#[cfg(feature = "databases")]
impl Route {
    pub(crate) fn admission(&self) -> Option<&WorkflowHttp> {
        match &self.binding {
            HttpBinding::Workflow(pair) => Some(pair),
            _ => None,
        }
    }
}

pub(crate) struct Route {
    #[cfg(feature = "databases")]
    pub(crate) binding: HttpBinding,
    pub(crate) projection: Projection,
    pub(crate) name: String,
    pub(crate) path: String,
    pub(crate) operation: usize,
    pub(crate) get: bool,
    #[cfg(feature = "host")]
    pub(crate) statuses: Vec<u16>,
    /// Already validated, including all defaults and input rules. None consumes JSON.
    #[cfg(feature = "databases")]
    pub(crate) fixed: Option<super::Row>,
    #[cfg(feature = "databases")]
    pub(crate) errors: ErrorBody,
}

#[cfg(feature = "host")]
impl Route {
    pub(crate) fn revision<'a>(&'a self, app: &'a Application) -> &'a str {
        #[cfg(feature = "databases")]
        if let HttpBinding::Materialized { revision, .. } | HttpBinding::Lookup { revision, .. } =
            &self.binding
        {
            return revision;
        }
        &app.revision
    }
}

/// A verified application catalog with resolved operations and HTTP projections.
/// Native builds also support workflows and database queries.
pub struct Application {
    // Interface metadata is only retained for native inspection. Admission
    // enforces it on every target before publishing any dispatch table.
    #[cfg(feature = "host")]
    pub(crate) service: Option<super::codec::ServiceDefinition>,
    #[cfg(feature = "host")]
    pub(crate) id: String,
    pub(crate) revision: String,
    #[cfg(feature = "host")]
    pub(crate) partition: String,
    pub(crate) durable: bool,
    #[cfg(feature = "host")]
    pub(crate) receipts: Option<Receipts>,
    /// Exact workflow contracts requiring retained admissions and automatic resumption.
    #[cfg(feature = "host")]
    pub(crate) durable_workflows: Vec<Target>,
    /// Exact atomic participants for deployment diagnostics and inspection.
    #[cfg(feature = "host")]
    pub(crate) atomic_workflows: Vec<(Target, super::codec::Isolation)>,
    // One representative command per root provides the shared contract and seeds.
    pub(crate) roots: Vec<usize>,
    pub(crate) ops: Vec<Operation>,
    pub(crate) routes: Vec<Route>,
    pub(crate) lines: BTreeMap<String, usize>,
}

#[derive(Default)]
struct Linker {
    symbols: BTreeMap<String, (u64, usize)>,
    ops: Vec<Operation>,
}

impl Linker {
    fn add(&mut self, target: Target, root: usize, action: Action) -> Check<()> {
        check_target(&target)?;
        if self
            .symbols
            .insert(target.id.clone(), (target.revision, self.ops.len()))
            .is_some()
        {
            return Err(format!("duplicate operation '{}'", target.id));
        }
        self.ops.push(Operation {
            #[cfg(feature = "databases")]
            id: target.id,
            root,
            action,
            #[cfg(feature = "databases")]
            revision: target.revision,
        });
        Ok(())
    }

    fn resolve(&self, target: Target) -> Check<usize> {
        self.symbols
            .get(&target.id)
            .filter(|(r, _)| *r == target.revision)
            .map(|(_, i)| *i)
            .ok_or_else(|| format!("unresolved target '{}@{}'", target.id, target.revision))
    }

    fn command(&self, i: usize) -> &Plan {
        let Action::Command(plan) = &self.ops[i].action else {
            unreachable!("root command")
        };
        plan
    }
}

pub(crate) fn overlaps(a: &str, b: &str, opaque: bool) -> bool {
    let key = |s: &str| matches!(s, "{id}" | "{partition}");
    let literal = |s: &str| valid_id(s) || opaque && !s.is_empty();
    a.split('/').count() == b.split('/').count()
        && a.split('/')
            .zip(b.split('/'))
            .all(|(a, b)| a == b || (key(a) && (key(b) || literal(b))) || (key(b) && literal(a)))
}

pub(super) fn register_route(routes: &mut Vec<Route>, route: Route, receipts: bool) -> Check<()> {
    if route.name.is_empty()
        || routes.iter().any(|r| {
            r.name == route.name || (route.get == r.get && overlaps(&r.path, &route.path, receipts))
        })
    {
        return Err(format!(
            "duplicate name or ambiguous route '{}' at '{}'",
            route.name, route.path
        ));
    }
    routes.push(route);
    Ok(())
}

fn literal_post(path: &str) -> bool {
    path.strip_prefix('/')
        .is_some_and(|p| p.split('/').all(valid_id))
}

#[cfg(feature = "databases")]
fn bind_admission(
    routes: &mut Vec<Route>,
    linker: &Linker,
    name: String,
    path: String,
    target: Target,
    policy: super::codec::AdmissionPolicy,
) -> Check<()> {
    let operation = linker.resolve(target)?;
    let Action::Workflow(w) = &linker.ops[operation].action else {
        return Err(format!("{name}: admission requires a workflow"));
    };
    w.check_serial()?;
    validate_path("GET", &policy.poll_path, false)?;
    if !literal_post(&path)
        || !valid_id(&name)
        || !valid_id(&policy.poll_name)
        || policy.poll_path.contains("//")
        || !valid_id(&policy.identity)
        || w.input.0.iter().any(|(field, _)| *field == policy.identity)
        || !policy
            .results
            .iter()
            .map(|(token, _)| token)
            .eq(&w.outcomes)
        || policy
            .results
            .iter()
            .any(|(_, status)| status.as_ref().is_some_and(|s| s.trim_ascii().is_empty()))
    {
        return Err(format!("{name}: invalid workflow HTTP binding"));
    }
    let pair = Arc::new(WorkflowHttp {
        key: format!("http:{name}"),
        identity: policy.identity,
        poll_path: policy.poll_path.clone(),
        results: policy.results,
    });
    for (get, name, path) in [
        (false, name, path),
        (true, policy.poll_name, policy.poll_path),
    ] {
        register_route(
            routes,
            Route {
                name,
                path,
                operation,
                get,
                binding: HttpBinding::Workflow(pair.clone()),
                statuses: vec![],
                projection: Projection::Standard,
                fixed: None,
                errors: ErrorBody::Code,
            },
            true,
        )?;
    }
    Ok(())
}

impl Application {
    /// Decode the original envelope bytes and link every definition before use.
    /// # Errors
    /// Rejects digest mismatches, unsupported capabilities, invalid state,
    /// unresolved references and incompatible endpoint bindings.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        Self::admit(frame::decode(bytes)?, None)
    }

    /// A standalone host has no admission ledger or startup dispatcher.
    #[cfg(feature = "host")]
    pub(crate) fn check_host_local(&self) -> Check<()> {
        if let Some((target, _)) = self.atomic_workflows.first() {
            return Err(format!(
                "{}@{} requires a transaction-capable deployment",
                target.id, target.revision
            ));
        }
        if let Some(target) = self.durable_workflows.first() {
            return Err(format!(
                "{}@{} requires a durable workflow deployment",
                target.id, target.revision
            ));
        }
        Ok(())
    }

    /// Report the exact deployment pin and verified manifest without starting
    /// a server. Legacy artifacts have no semantic fingerprint.
    /// # Errors
    /// Requires the same full admission as [Self::load].
    #[cfg(feature = "host")]
    pub fn inspect(bytes: &[u8]) -> Check<Json> {
        let mut decoded = frame::decode(bytes)?;
        let manifest = decoded.manifest.take();
        let app = Self::admit(decoded, None)?;
        let mut document = serde_json::json!({
            "revision": app.revision,
            "manifest": manifest,
            "decisionEndpoints": app.requires_preview()
        });
        if let Some(service) = app.service {
            document["service"] = serde_json::json!(service);
        }
        Ok(document)
    }

    /// Project the sample page inputs only for a distributable decision
    /// catalog. Keep seeds out of ordinary HTTP clients and inspection output.
    /// # Errors
    /// Rejects invalid applications and unsupported browser profiles.
    #[cfg(feature = "host")]
    pub fn preview_data(bytes: &[u8]) -> Check<Json> {
        let decoded = frame::decode(bytes)?;
        let raw = decoded.model;
        let app = Self::admit(decoded, None)?;
        if !app.requires_preview() {
            return Err("expected a decision endpoint".into());
        }
        app.typescript()?;
        // The sample starts on the first authored row. The live repository
        // indexes rows by address, which loses declaration order.
        let model = catalog(raw)?;
        let module = model.entities.first().ok_or("missing preview root")?;
        let command = module
            .transitions
            .first()
            .ok_or("missing preview command")?;
        Ok(serde_json::json!({
            "revision": app.revision,
            "seeds": module.state.seeds,
            "initial": module.creates.first().map(|(_, initial)| initial),
            "fields": command.command,
            "enums": command.enums
        }))
    }

    /// Only a linked deployment can consume a private program without endpoints.
    #[cfg(feature = "databases")]
    pub(crate) fn for_publication(bytes: &[u8], query: &Target) -> Check<Self> {
        Self::admit(frame::decode(bytes)?, Some(query))
    }

    fn admit(decoded: frame::Decoded<'_>, private_query: Option<&Target>) -> Check<Self> {
        let spec = catalog(decoded.model)?;
        check_target(&spec.application)?;
        let queries = spec.queries.unwrap_or_default();
        if !valid_id(&spec.partition)
            || (spec.entities.is_empty() && queries.is_empty())
            || (spec.endpoints.is_empty() && private_query.is_none() && spec.service.is_none())
        {
            return Err(
                "application requires a partition, roots or queries, and a service or endpoints"
                    .into(),
            );
        }
        // A journal owns the whole application. Never mix volatile and
        // replayed roots or admit this model to an in-memory serving path.
        let repository = spec
            .entities
            .first()
            .map_or(Repository::AtomicEntity, |m| m.state.repository);
        let durable = repository == Repository::DurableAtomicEntity;
        let receipts = matches!(
            repository,
            Repository::AtomicReceipts | Repository::DurableReceipts
        );
        let mut creates = BTreeMap::new();
        #[cfg(feature = "host")]
        let mut serialized = BTreeSet::new();
        #[cfg(not(feature = "host"))]
        if durable || receipts || !queries.is_empty() || !spec.workflows.is_empty() {
            return Err(
                "workflows, receipts, journals and catalog queries require a native host".into(),
            );
        }
        #[cfg(feature = "host")]
        let mut durable_workflows = Vec::new();
        #[cfg(feature = "host")]
        let mut atomic_workflows = Vec::new();
        let mut linker = Linker::default();
        let mut roots = Vec::new();
        let mut seen = BTreeSet::new();
        for module in spec.entities {
            let root = roots.len();
            if let Some(concurrency) = module.concurrency {
                if !receipts || concurrency != super::codec::Concurrency::Serialized {
                    return Err("serialized commands require a receipt repository".into());
                }
                #[cfg(feature = "host")]
                serialized.insert(root);
            }
            let first = linker.ops.len();
            if module.transitions.is_empty() {
                return Err("entity requires at least one transition".into());
            }
            // Each plan owns its state. repeat_n moves the last copy, so
            // a single-command module needs no shared-state clone.
            let states = std::iter::repeat_n(module.state, module.transitions.len());
            let mut vacant = Vec::new();
            for (mut command, shared) in module.transitions.into_iter().zip(states) {
                match (receipts, command.subject.take()) {
                    (true, Some(SubjectCondition::Absent(target))) => {
                        vacant.push((linker.ops.len(), target))
                    }
                    (true, Some(SubjectCondition::Present)) | (false, None) => (),
                    _ => {
                        return Err(format!(
                            "{}: subject condition and repository disagree",
                            command.operation
                        ));
                    }
                }
                let target = Target {
                    id: command.operation.clone(),
                    revision: command.revision,
                };
                let source = command.source.clone();
                let plan = command
                    .prepare(shared, repository)
                    .map_err(|e| format!("{source}: {e}"))?;
                if linker.ops.len() == first {
                    if !seen.insert(plan.entity.clone()) {
                        return Err(format!("duplicate entity '{}'", plan.entity));
                    }
                } else if !linker.command(first).same_state(&plan) {
                    return Err(format!("{}: inconsistent state contract", plan.entity));
                }
                linker.add(target, root, Action::Command(Box::new(plan)))?;
            }
            roots.push(first);
            for q in module.queries {
                let p = linker.command(first);
                let target = Target {
                    id: q.id.clone(),
                    revision: q.revision,
                };
                let query = q.prepare(&p.entity, p.domain.as_ref(), &p.state, &p.enums)?;
                linker.add(target, root, Action::Query(query))?;
            }
            for (target, initial) in module.creates {
                let create = collection::Prepared::initializer(
                    linker.command(first),
                    &spec.partition,
                    initial,
                )?;
                linker.add(target, root, Action::Create(create))?;
            }
            for (command, target) in vacant {
                let init = linker.resolve(target)?;
                if linker.ops[init].root != root
                    || !matches!(linker.ops[init].action, Action::Create(_))
                {
                    return Err("expected initializer on the command's own root".into());
                }
                creates.insert(command, init);
            }
        }
        #[cfg(feature = "host")]
        {
            for model in queries {
                let query = super::query::QueryPlan::embedded(model.get())?;
                linker.add(query.target.clone(), 0, Action::Catalog(Arc::new(query)))?;
            }
            // Journal entry points are declared by the transport bindings. A
            // malformed coordinator must still be diagnosed as a coordinator.
            use process::Scope;
            let exposed: BTreeSet<_> = spec
                .endpoints
                .iter()
                .filter_map(|endpoint| match endpoint {
                    Endpoint::JsonLines(_, target) => Some((target.id.as_str(), target.revision)),
                    Endpoint::Http(..)
                    | Endpoint::Decision(..)
                    | Endpoint::Action(..)
                    | Endpoint::Transaction(..)
                    | Endpoint::View(..)
                    | Endpoint::Admission(..) => None,
                })
                .collect();
            let scope = |target: &Target| {
                if !durable {
                    Scope::Request
                } else if exposed.contains(&(target.id.as_str(), target.revision)) {
                    Scope::Coordinator
                } else {
                    Scope::DurableChild
                }
            };
            // Link local child definitions before durable callers regardless
            // of declaration order. Transport-owned coordinators still follow
            // their private journal children.
            let mut workflows = Vec::with_capacity(spec.workflows.len());
            for (target, raw) in spec.workflows {
                let body: process::Process = serde_json::from_str(raw.get()).map_err(|e| {
                    format!("{}: unsupported or invalid process node: {e}", target.id)
                })?;
                workflows.push((target, body));
            }
            workflows.sort_by_key(|(target, body)| {
                (
                    scope(target) == Scope::Coordinator,
                    body.durability.is_some(),
                    body.owns_partitions(),
                )
            });
            for (target, body) in workflows {
                if body.durability.is_some() {
                    durable_workflows.push(target.clone());
                }
                let prepared = body
                    .prepare(&linker, scope(&target))
                    .map_err(|e| format!("{}: {e}", target.id))?;
                if prepared.record_result()?.is_some()
                    && spec.endpoints.iter().any(|ep| match ep {
                        Endpoint::JsonLines(_, id)
                        | Endpoint::Admission(_, _, id, _)
                        | Endpoint::Transaction(_, _, _, id, ..) => id == &target,
                        _ => false,
                    })
                {
                    return Err("structured results require a private child".into());
                }
                for isolation in prepared
                    .atomic_isolation
                    .into_iter()
                    .chain(prepared.scopes.iter().copied())
                {
                    if !receipts {
                        return Err(format!(
                            "{}: atomic workflow requires a transaction-capable receipt repository",
                            target.id
                        ));
                    }
                    atomic_workflows.push((target.clone(), isolation));
                }
                linker.add(target, 0, Action::Workflow(Box::new(prepared)))?;
            }
        }
        // A referenced entity in one root can also be independently hosted.
        // Identity must mean the same contract in every component.
        let mut entities = BTreeMap::new();
        let mut events = BTreeMap::new();
        let mut enums: BTreeMap<_, _> = decoded.results.iter().collect();
        let mut refinements = BTreeMap::new();
        for op in &linker.ops {
            // A query result may supply a command argument. Equal enum IDs
            // must have identical revisions and wire cases in both catalogs.
            let catalog = match &op.action {
                Action::Command(p) => &p.enums,
                #[cfg(feature = "host")]
                Action::Catalog(q) => &q.enums,
                _ => continue,
            };
            for (id, schema) in catalog {
                if enums.insert(id, schema).is_some_and(|old| old != schema) {
                    return Err(format!("conflicting enum '{id}'"));
                }
            }
            if let Action::Command(p) = &op.action {
                if let Some(specs) = p.outputs.as_ref().and_then(|o| o.events.as_ref()) {
                    for spec in specs {
                        if events
                            .insert(&spec.0.id, spec)
                            .is_some_and(|old| old != spec)
                        {
                            return Err(format!("conflicting event contract '{}'", spec.0.id));
                        }
                    }
                }
                for entity in p.domain.iter().flat_map(|d| &d.domain.entities) {
                    if entities
                        .insert(&entity.id, entity)
                        .is_some_and(|old| old != entity)
                    {
                        return Err(format!("conflicting entity '{}'", entity.id));
                    }
                }
            }
        }
        for op in &linker.ops {
            let input = match &op.action {
                Action::Command(p) => &p.refinements,
                #[cfg(feature = "host")]
                Action::Workflow(w) => &w.refinements,
                _ => continue,
            };
            for spec in &input.schemas {
                if refinements
                    .insert(&spec.id, spec)
                    .is_some_and(|old| old != spec)
                {
                    return Err(format!("conflicting refinement '{}'", spec.id));
                }
            }
        }
        #[cfg(feature = "databases")]
        if let Some(query) = private_query {
            let operation = linker.resolve(query.clone())?;
            if !matches!(linker.ops[operation].action, Action::Catalog(_)) {
                return Err("publication requires a catalog query".into());
            }
        }
        // Preserve target, shape and policy diagnostics from the protocol linker.
        // Only after those checks can a binding be compared to the service.
        let mut offered = Vec::new();
        let mut routes: Vec<Route> = Vec::new();
        let mut lines = BTreeMap::new();
        for endpoint in spec.endpoints {
            if spec.service.is_some() {
                offered.push(endpoint.service_call());
            }
            let (name, path, target, responses, projection, input, _errors) = match endpoint {
                #[cfg(not(feature = "databases"))]
                Endpoint::Transaction(..) => {
                    return Err("HTTP transactions require the databases feature".into());
                }
                #[cfg(feature = "databases")]
                Endpoint::Transaction(name, method, path, target, statuses, projection) => {
                    let get = matches!(method, super::codec::Method::Get);
                    validate_path(if get { "GET" } else { "POST" }, &path, false)?;
                    let operation = linker.resolve(target)?;
                    let query = linker.resolve(projection)?;
                    let (Action::Workflow(w), Action::Catalog(q)) =
                        (&linker.ops[operation].action, &linker.ops[query].action)
                    else {
                        return Err(format!(
                            "{name}: transaction requires a workflow and a result query"
                        ));
                    };
                    if !receipts
                        || !valid_id(&name)
                        || path.contains("//")
                        || q.params.0 != w.input.0
                        || !statuses.iter().map(|s| &s.0).eq(&w.outcomes)
                        || statuses.iter().any(|s| !matches!(s.1, 200 | 400..=499))
                    {
                        return Err(format!("{name}: invalid transaction binding"));
                    }
                    w.check_transaction(get, &statuses)?;
                    register_route(
                        &mut routes,
                        Route {
                            name,
                            path,
                            operation,
                            get,
                            binding: HttpBinding::Transaction { query },
                            statuses: statuses.into_iter().map(|s| s.1).collect(),
                            projection: Projection::Standard,
                            fixed: None,
                            errors: ErrorBody::Code,
                        },
                        receipts,
                    )?;
                    continue;
                }
                #[cfg(not(feature = "databases"))]
                Endpoint::View(..) => return Err("HTTP views require the databases feature".into()),
                #[cfg(feature = "databases")]
                Endpoint::View(name, path, target, policy) => {
                    if !receipts || !valid_id(&name) || path.contains("//") {
                        return Err(format!("{name}: invalid receipt view binding"));
                    }
                    validate_path("GET", &path, false)?;
                    let operation = linker.resolve(target)?;
                    let Action::Catalog(q) = &linker.ops[operation].action else {
                        return Err(format!("{name}: view requires a catalog query"));
                    };
                    let view = super::view::View::prepare(&q.params, &q.result, policy)
                        .map_err(|e| format!("{name}: {e}"))?;
                    register_route(
                        &mut routes,
                        Route {
                            name,
                            path,
                            operation,
                            get: true,
                            binding: HttpBinding::View(Arc::new(view)),
                            statuses: vec![],
                            projection: Projection::Standard,
                            fixed: None,
                            errors: ErrorBody::Code,
                        },
                        receipts,
                    )?;
                    continue;
                }
                #[cfg(not(feature = "databases"))]
                Endpoint::Admission(..) => {
                    return Err("workflow admission requires the databases feature".into());
                }
                #[cfg(feature = "databases")]
                Endpoint::Admission(name, path, target, policy) => {
                    if !receipts {
                        return Err("workflow HTTP admission requires a receipt repository".into());
                    }
                    bind_admission(&mut routes, &linker, name, path, target, policy)?;
                    continue;
                }
                Endpoint::JsonLines(name, target) => {
                    if name.is_empty()
                        || lines
                            .insert(name.clone(), linker.resolve(target)?)
                            .is_some()
                    {
                        return Err(format!("invalid or duplicate JSON Lines method '{name}'"));
                    }
                    continue;
                }
                Endpoint::Http(name, path, target, responses) => (
                    name,
                    path,
                    target,
                    responses,
                    Projection::Standard,
                    None,
                    ErrorBody::Code,
                ),
                Endpoint::Decision(name, path, target, responses, query) => {
                    let projection = match query {
                        Some(q) => Projection::Row(linker.resolve(q)?),
                        None => Projection::Decision,
                    };
                    (
                        name,
                        path,
                        target,
                        responses,
                        projection,
                        None,
                        ErrorBody::Code,
                    )
                }
                Endpoint::Action(name, path, target, responses, query, input, errors) => {
                    if !receipts {
                        return Err("HTTP actions require a receipt repository".into());
                    }
                    (
                        name,
                        path,
                        target,
                        responses,
                        Projection::Row(linker.resolve(query)?),
                        Some(input),
                        errors,
                    )
                }
            };
            let operation = linker.resolve(target)?;
            let action = &linker.ops[operation].action;
            let statuses = match action {
                Action::Command(plan) => super::transitions::statuses(&plan.outcomes, responses)
                    .map_err(|e| format!("{name}: {e}"))?,
                _ if responses.is_empty() => Vec::new(),
                _ => return Err(format!("{name}: only commands accept a response table")),
            };
            let get = matches!(action, Action::Query(_));
            let mut _fixed = None;
            if let Action::Command(plan) = action {
                if let Projection::Row(query) = projection {
                    if linker.ops[query].root != linker.ops[operation].root
                        || !matches!(linker.ops[query].action, Action::Query(_))
                    {
                        return Err("projected command requires a point read on its root".into());
                    }
                    collection::check_projection(plan, &statuses)?;
                    #[cfg(feature = "host")]
                    if creates.contains_key(&operation) {
                        return Err(format!(
                            "{name}: projected command requires a present subject"
                        ));
                    }
                    _fixed = match input {
                        Some(RequestBody::Json) => None,
                        Some(RequestBody::Fixed(value)) => {
                            let row = plan
                                .command_row(value.clone())
                                .map_err(|_| format!("{name}: invalid fixed command"))?;
                            if serde_json::Value::Object(plan.command.normalized(row.clone()))
                                != value
                            {
                                return Err(format!("{name}: expected complete fixed command"));
                            }
                            Some(row)
                        }
                        None if plan.command.0.is_empty() => Some(Vec::new()),
                        None => return Err("collection command must be empty".into()),
                    };
                }
                validate_path(
                    "POST",
                    &path,
                    projection == Projection::Decision && plan.domain.is_some(),
                )?;
            } else if projection != Projection::Standard {
                return Err("decision endpoint requires a command".into());
            } else if get {
                validate_path("GET", &path, false)?;
            } else if !literal_post(&path) {
                return Err(format!("invalid literal POST path '{path}'"));
            }
            register_route(
                &mut routes,
                Route {
                    #[cfg(feature = "databases")]
                    binding: HttpBinding::Direct,
                    projection,
                    name,
                    path,
                    operation,
                    get,
                    #[cfg(feature = "host")]
                    statuses,
                    #[cfg(feature = "databases")]
                    fixed: _fixed,
                    #[cfg(feature = "databases")]
                    errors: _errors,
                },
                receipts,
            )?;
        }
        if let Some(service) = &spec.service {
            linker.check_service(service, &offered, &creates)?;
        }
        #[cfg(feature = "databases")]
        for binding in routes.iter().filter_map(Route::admission) {
            if lines.contains_key(&binding.key) {
                return Err(format!("reserved workflow dispatch key '{}'", binding.key));
            }
        }
        #[cfg(feature = "host")]
        if durable
            && (!routes.is_empty()
                || !lines
                    .values()
                    .any(|&i| matches!(linker.ops[i].action, Action::Workflow(_)))
                || lines.values().any(|&i| match &linker.ops[i].action {
                    Action::Query(_) => false,
                    Action::Workflow(w) => w.partition().is_err(),
                    _ => true,
                }))
        {
            return Err("journal requires workflow and optional point-read methods only".into());
        }
        let app = Self {
            durable,
            #[cfg(feature = "host")]
            service: spec.service,
            #[cfg(feature = "host")]
            durable_workflows,
            #[cfg(feature = "host")]
            atomic_workflows,
            #[cfg(feature = "host")]
            receipts: receipts.then_some(Receipts {
                durable: repository == Repository::DurableReceipts,
                creates,
                serialized,
            }),
            #[cfg(feature = "host")]
            id: spec.application.id,
            revision: decoded.revision,
            #[cfg(feature = "host")]
            partition: spec.partition,
            roots,
            ops: linker.ops,
            routes,
            lines,
        };
        #[cfg(feature = "host")]
        app.effect_calls()?;
        Ok(app)
    }

    #[cfg(feature = "host")]
    pub(crate) fn queries(&self) -> impl Iterator<Item = (usize, &Arc<super::query::QueryPlan>)> {
        self.ops
            .iter()
            .enumerate()
            .filter_map(|(i, op)| match &op.action {
                Action::Catalog(q) => Some((i, q)),
                _ => None,
            })
    }

    pub(crate) fn root(&self, root: usize) -> &Plan {
        self.command(self.roots[root])
    }

    pub(super) fn command(&self, index: usize) -> &Plan {
        let Action::Command(plan) = &self.ops[index].action else {
            unreachable!("root command")
        };
        plan
    }
}

#[cfg(feature = "databases")]
impl super::infra::Stream {
    pub(crate) fn target(&self) -> &Target {
        match self {
            Self::Updates(s) => &s.target,
            Self::Published(target, _) | Self::Changes(target) => target,
        }
    }

    pub(crate) fn id(&self) -> &str {
        &self.target().id
    }

    pub(crate) fn valid_target(&self) -> bool {
        super::model::check_target(self.target()).is_ok()
    }
}

#[cfg(feature = "databases")]
impl Application {
    /// Match the checked output catalog, never a payload that merely resembles
    /// a named emission. Application admission already unified event schemas.
    pub(crate) fn publishers<'a>(
        &'a self,
        event: &'a Target,
        producer: Option<&'a Target>,
    ) -> impl Iterator<Item = (&'a str, u64)> {
        self.ops.iter().filter_map(move |op| {
            let Action::Command(command) = &op.action else {
                return None;
            };
            if producer.is_some_and(|p| p.id != op.id || p.revision != op.revision) {
                return None;
            }
            command
                .outputs
                .as_ref()?
                .events
                .as_ref()?
                .iter()
                .any(|(declared, _)| declared == event)
                .then_some((op.id.as_str(), event.revision))
        })
    }
}

#[cfg(feature = "databases")]
impl super::infra::StreamView {
    pub(crate) fn target(&self) -> &Target {
        self.subscription
            .as_ref()
            .unwrap_or_else(|| self.stream.target())
    }

    pub(crate) fn subscriber(&self) -> &str {
        &self.target().id
    }

    pub(crate) fn valid_subscription(&self) -> bool {
        super::model::check_target(self.target()).is_ok() && !self.subscriber().contains('\0')
    }
}
