//! Link named operations once. Endpoints and finite workflow edges store indices.
//! No workflow step dispatches through HTTP or looks up a mutable revision.
mod process;
use super::{
    Artifact, Check, Model, Object, Plan, RepositoryKind, collection, reads, valid_id,
    validate_path,
};
#[cfg(unix)]
pub(crate) use process::{ChildRequest, ChildStep, Observation, Request, Wait, Work};
use serde::Deserialize;
use serde_json::Value as Json;
use std::collections::{BTreeMap, BTreeSet};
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
    workflows: Vec<(Target, process::Process)>,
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
    JsonLines(String, Target),
}

pub(crate) enum Action {
    Command(Box<Plan>),
    Query(reads::Prepared),
    Catalog(Arc<super::query::QueryPlan>),
    Create(collection::Prepared),
    Workflow(Box<process::Prepared>),
}

pub(crate) struct Operation {
    pub(crate) root: usize,
    pub(crate) action: Action,
}

pub(crate) struct Route {
    pub(crate) name: String,
    pub(crate) path: String,
    pub(crate) operation: usize,
    pub(crate) get: bool,
    pub(crate) statuses: Vec<u16>,
}

pub(crate) struct Application {
    pub(crate) id: String,
    pub(crate) revision: String,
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
    digest: &str,
    repository: RepositoryKind,
) -> Check<(Target, Plan)> {
    const SHARED: [&str; 5] = ["entity", "domain", "seeds", "invariant", "repository"];
    if state.len() != SHARED.len()
        || !SHARED.iter().all(|k| state.contains_key(*k))
        || state.keys().any(|k| fields.contains_key(k))
        || ["post", "responses", "pointRead", "collection", "state"]
            .iter()
            .any(|k| fields.contains_key(*k))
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
        .prepare(digest.to_owned(), repository)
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
    a.split('/').count() == b.split('/').count()
        && a.split('/')
            .zip(b.split('/'))
            .all(|(a, b)| a == b || (a == "{id}" && valid_id(b)) || (b == "{id}" && valid_id(a)))
}

impl Application {
    pub(crate) fn prepare(artifact: Artifact<'_>) -> Check<Self> {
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
                let (target, plan) = command(&module.state, fields, &artifact.sha256, repository)?;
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
                let query = q.prepare(
                    &p.entity,
                    p.domain.as_ref(),
                    &p.state,
                    &p.enums,
                    spec.partition.clone(),
                    String::new(),
                )?;
                linker.add(target, root, Action::Query(query))?;
            }
            for (target, initial) in module.creates {
                let create = collection::Prepared::initializer(
                    linker.command(first),
                    &spec.partition,
                    String::new(),
                    initial,
                )?;
                linker.add(target, root, Action::Create(create))?;
            }
        }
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
                Endpoint::Http(..) => None,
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
        for (target, body) in workflows {
            let prepared = body
                .prepare(&linker, scope(&target))
                .map_err(|e| format!("{}: {e}", target.id))?;
            linker.add(target, 0, Action::Workflow(Box::new(prepared)))?;
        }
        // A referenced entity in one root can also be independently hosted.
        // Identity must mean the same contract in every component.
        let mut entities = BTreeMap::new();
        let mut enums = BTreeMap::new();
        let mut refinements = BTreeMap::new();
        for op in &linker.ops {
            // A query result may supply a command argument. Equal enum IDs
            // must have identical revisions and wire cases in both catalogs.
            let catalog = match &op.action {
                Action::Command(p) => &p.enums,
                Action::Catalog(q) => &q.enums,
                _ => continue,
            };
            for (id, schema) in catalog {
                if enums.insert(id, schema).is_some_and(|old| old != schema) {
                    return Err(format!("conflicting enum '{id}'"));
                }
            }
            let Action::Command(p) = &op.action else {
                continue;
            };
            let domain = p
                .domain
                .as_ref()
                .ok_or("application requires declared roots")?;
            for entity in &domain.domain.entities {
                if entities
                    .insert(&entity.id, entity)
                    .is_some_and(|old| old != entity)
                {
                    return Err(format!("conflicting entity '{}'", entity.id));
                }
            }

            for spec in &p.refinements.schemas {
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
                Endpoint::Http(name, path, target, responses) => {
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
                    if get || matches!(action, Action::Command(_)) {
                        validate_path(if get { "GET" } else { "POST" }, &path, false)?;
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
                        name,
                        path,
                        operation,
                        get,
                        statuses,
                    });
                }
            }
        }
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
            id: spec.application.id,
            revision: artifact.sha256,
            partition: spec.partition,
            roots,
            ops: linker.ops,
            routes,
            lines,
        })
    }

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
