//! Link named operations once. Endpoints and finite workflow edges store indices.
//! No workflow step dispatches through HTTP or looks up a mutable revision.
#[cfg(feature = "host")]
mod process;
use super::{
    Artifact, Check, Model, Object, Plan, RepositoryKind, collection, reads, valid_id,
    validate_path,
};
#[cfg(feature = "databases")]
pub(crate) use process::StepExecutor;
#[cfg(feature = "host")]
pub(super) use process::dependencies as workflow_dependencies;
#[cfg(all(unix, feature = "host"))]
pub(crate) use process::{ChildRequest, ChildStep, Observation, Request, Wait, Work};
use serde::Deserialize;
use serde_json::Value as Json;
use std::collections::{BTreeMap, BTreeSet};
#[cfg(feature = "host")]
use std::sync::Arc;

pub(super) use super::model::{Target, check_target};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Spec {
    application: Target,
    partition: String,
    entities: Vec<Module>,
    #[serde(default)]
    queries: Vec<Box<serde_json::value::RawValue>>,
    #[cfg(feature = "host")]
    workflows: Vec<(Target, Box<serde_json::value::RawValue>)>,
    #[cfg(not(feature = "host"))]
    workflows: Vec<serde::de::IgnoredAny>,
    endpoints: Vec<Endpoint>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Module {
    state: Object,
    transitions: Vec<Object>,
    queries: Vec<reads::Query>,
    creates: Vec<(Target, Object)>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
enum Endpoint {
    Http(String, String, Target, Vec<(String, u16)>),
    Decision(String, String, Target, Vec<(String, u16)>, Option<Target>),
    JsonLines(String, Target),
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

pub(crate) struct Operation {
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

pub(crate) struct Route {
    pub(crate) projection: Projection,
    pub(crate) name: String,
    pub(crate) path: String,
    pub(crate) operation: usize,
    pub(crate) get: bool,
    #[cfg(feature = "host")]
    pub(crate) statuses: Vec<u16>,
}

/// A verified application catalog with resolved operations and HTTP projections.
/// Native builds also support workflows and database queries.
pub struct Application {
    #[cfg(feature = "host")]
    pub(crate) id: String,
    pub(crate) revision: String,
    #[cfg(feature = "host")]
    pub(crate) partition: String,
    pub(crate) durable: bool,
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
        self.ops.push(Operation { root, action });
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

// Reassemble the input of the existing strict transition decoder. State fields
// have a single owner in the envelope and cannot be overridden by an operation.
fn command(
    state: &Object,
    mut fields: Object,
    repository: RepositoryKind,
) -> Check<(Target, Plan)> {
    let layout = if state.contains_key("domain") {
        "domain"
    } else {
        "state"
    };
    let shared = ["entity", layout, "seeds", "invariant", "repository"];
    if state.len() != shared.len()
        || !shared.iter().all(|k| state.contains_key(*k))
        || state.keys().any(|k| fields.contains_key(k))
        || ["state", "domain"].iter().any(|k| fields.contains_key(*k))
    {
        return Err("invalid shared state or operation override".into());
    }
    let revision = fields
        .remove("revision")
        .and_then(|v| v.as_u64())
        .ok_or("missing operation revision")?;
    fields.extend(state.clone());
    let model: Model =
        serde_json::from_value(Json::Object(fields)).map_err(|e| format!("operation: {e}"))?;
    let source = model.source.clone();
    let plan = model
        .prepare(repository)
        .map_err(|e| format!("{source}: {e}"))?;
    Ok((
        Target {
            id: plan.operation.clone(),
            revision,
        },
        plan,
    ))
}

fn overlaps(a: &str, b: &str) -> bool {
    let key = |s: &str| matches!(s, "{id}" | "{partition}");
    a.split('/').count() == b.split('/').count()
        && a.split('/')
            .zip(b.split('/'))
            .all(|(a, b)| a == b || (key(a) && (key(b) || valid_id(b))) || (key(b) && valid_id(a)))
}

impl Application {
    /// Decode the original envelope bytes and link every definition before use.
    /// # Errors
    /// Rejects digest mismatches, unsupported capabilities, invalid state,
    /// unresolved references and incompatible endpoint bindings.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let decoded = super::frame::decode(bytes)?;
        Self::admit(decoded.artifact, decoded.results)
    }

    /// Report the exact deployment pin and verified manifest without starting
    /// a server. Legacy artifacts have no semantic fingerprint.
    /// # Errors
    /// Requires the same full admission as [Self::load].
    #[cfg(feature = "host")]
    pub fn inspect(bytes: &[u8]) -> Check<Json> {
        let decoded = super::frame::decode(bytes)?;
        let app = Self::admit(decoded.artifact, decoded.results)?;
        Ok(serde_json::json!({
            "revision": app.revision,
            "manifest": decoded.manifest,
            "decisionEndpoints": app.requires_preview()
        }))
    }

    /// Project the sample page inputs only for a distributable decision
    /// catalog. Keep seeds out of ordinary HTTP clients and inspection output.
    /// # Errors
    /// Rejects invalid applications and unsupported browser profiles.
    #[cfg(feature = "host")]
    pub fn preview_data(bytes: &[u8]) -> Check<Json> {
        let decoded = super::frame::decode(bytes)?;
        let raw = decoded.artifact.model;
        let app = Self::admit(decoded.artifact, decoded.results)?;
        if !app.requires_preview() {
            return Err("expected a decision endpoint".into());
        }
        app.typescript()?;
        // The sample starts on the first authored row. The live repository
        // indexes rows by address, which loses declaration order.
        let model: Json = serde_json::from_str(raw.get()).map_err(|e| e.to_string())?;
        let module = &model["entities"][0];
        let command = &module["transitions"][0];
        Ok(serde_json::json!({
            "revision": app.revision,
            "seeds": module["state"]["seeds"],
            "initial": module["creates"][0][1],
            "fields": command["command"],
            "enums": command["enums"]
        }))
    }

    fn admit(artifact: Artifact<'_>, results: super::Catalog) -> Check<Self> {
        let spec: Spec =
            serde_json::from_str(artifact.model.get()).map_err(|e| format!("application: {e}"))?;
        check_target(&spec.application)?;
        if !valid_id(&spec.partition)
            || (spec.entities.is_empty() && spec.queries.is_empty())
            || spec.endpoints.is_empty()
        {
            return Err("application requires a partition, roots or queries, and endpoints".into());
        }
        // A journal owns the whole application. Never mix volatile and
        // replayed roots or admit this model to an in-memory serving path.
        let repository = match spec.entities.first() {
            Some(m) => {
                RepositoryKind::deserialize(m.state.get("repository").ok_or("missing repository")?)
                    .map_err(|e| e.to_string())?
            }
            None => RepositoryKind::AtomicEntity,
        };
        let durable = repository == RepositoryKind::DurableAtomicEntity;
        #[cfg(not(feature = "host"))]
        if durable || !spec.queries.is_empty() || !spec.workflows.is_empty() {
            return Err("workflows, journals and catalog queries require a native host".into());
        }
        let mut linker = Linker::default();
        let mut roots = Vec::new();
        let mut seen = BTreeSet::new();
        for module in spec.entities {
            let root = roots.len();
            let first = linker.ops.len();
            if module.transitions.is_empty() {
                return Err("entity requires at least one transition".into());
            }
            for fields in module.transitions {
                let (target, plan) = command(&module.state, fields, repository)?;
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
        }
        #[cfg(feature = "host")]
        {
            for model in spec.queries {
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
                    Endpoint::Http(..) | Endpoint::Decision(..) => None,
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
            // Private children have no child dependencies and must link first.
            let mut workflows = spec.workflows;
            workflows.sort_by_key(|(target, _)| scope(target) == Scope::Coordinator);
            for (target, raw) in workflows {
                // Decode the complete tree once the target is known, so even
                // malformed nested blocks carry the workflow identity.
                let body: process::Process = serde_json::from_str(raw.get()).map_err(|e| {
                    format!("{}: unsupported or invalid process node: {e}", target.id)
                })?;
                let prepared = body
                    .prepare(&linker, scope(&target))
                    .map_err(|e| format!("{}: {e}", target.id))?;
                linker.add(target, 0, Action::Workflow(Box::new(prepared)))?;
            }
        }
        // A referenced entity in one root can also be independently hosted.
        // Identity must mean the same contract in every component.
        let mut entities = BTreeMap::new();
        let mut enums: BTreeMap<_, _> = results.iter().collect();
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
        let mut routes: Vec<Route> = Vec::new();
        let mut lines = BTreeMap::new();
        for endpoint in spec.endpoints {
            let projection = match &endpoint {
                Endpoint::Decision(_, _, _, _, Some(q)) => {
                    Projection::Row(linker.resolve(q.clone())?)
                }
                Endpoint::Decision(..) => Projection::Decision,
                _ => Projection::Standard,
            };
            match endpoint {
                Endpoint::JsonLines(name, target) => {
                    if name.is_empty()
                        || lines
                            .insert(name.clone(), linker.resolve(target)?)
                            .is_some()
                    {
                        return Err(format!("invalid or duplicate JSON Lines method '{name}'"));
                    }
                }
                Endpoint::Http(name, path, target, responses)
                | Endpoint::Decision(name, path, target, responses, _) => {
                    let operation = linker.resolve(target)?;
                    let action = &linker.ops[operation].action;
                    let statuses = match action {
                        Action::Command(plan) => {
                            super::transitions::statuses(&plan.outcomes, responses)
                                .map_err(|e| format!("{name}: {e}"))?
                        }
                        _ if responses.is_empty() => Vec::new(),
                        _ => return Err(format!("{name}: only commands accept a response table")),
                    };
                    let get = matches!(action, Action::Query(_));
                    if let Action::Command(plan) = action {
                        if let Projection::Row(query) = projection {
                            if linker.ops[query].root != linker.ops[operation].root
                                || !matches!(linker.ops[query].action, Action::Query(_))
                            {
                                return Err(
                                    "projected command requires a point read on its root".into()
                                );
                            }
                            collection::check_projection(plan, &statuses)?;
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
                    } else if !path
                        .strip_prefix('/')
                        .is_some_and(|p| p.split('/').all(valid_id))
                    {
                        return Err(format!("invalid literal POST path '{path}'"));
                    }
                    if name.is_empty()
                        || routes
                            .iter()
                            .any(|r| r.name == name || (get == r.get && overlaps(&r.path, &path)))
                    {
                        return Err(format!(
                            "duplicate name or ambiguous route '{name}' at '{path}'"
                        ));
                    }
                    routes.push(Route {
                        projection,
                        name,
                        path,
                        operation,
                        get,
                        #[cfg(feature = "host")]
                        statuses,
                    });
                }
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
        Ok(Self {
            durable,
            #[cfg(feature = "host")]
            id: spec.application.id,
            revision: artifact.sha256,
            #[cfg(feature = "host")]
            partition: spec.partition,
            roots,
            ops: linker.ops,
            routes,
            lines,
        })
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
        let Action::Command(plan) = &self.ops[self.roots[root]].action else {
            unreachable!("root command")
        };
        plan
    }
}
