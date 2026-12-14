//! Link named operations once. Endpoints and finite workflow edges store indices.
//! No workflow step dispatches through HTTP or looks up a mutable revision.
use super::{
    Artifact, Check, Model, Object, Plan, Row, collection, reads, valid_id, validate_path,
};
use serde::Deserialize;
use serde_json::Value as Json;
use std::collections::{BTreeMap, BTreeSet};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Target {
    id: String,
    revision: u64,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Spec {
    application: Target,
    partition: String,
    entities: Vec<Module>,
    workflows: Vec<(Target, Flow<Target, Json>)>,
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

/// Both branches are linked and validated even if a particular seed cannot reach one.
#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
pub(crate) enum Flow<T, C> {
    Done(String),
    Exists(T, String, Box<Self>, Box<Self>),
    Invoke(T, String, C, Box<Self>, Box<Self>),
}

pub(crate) enum Action {
    Command(Box<Plan>),
    Query(reads::Prepared),
    Create(collection::Prepared),
    Workflow(BTreeSet<String>, Flow<usize, Row>),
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

fn check_target(target: &Target) -> Check<()> {
    if target.id.is_empty() || !(1..(1 << 53)).contains(&target.revision) {
        return Err(format!(
            "invalid identity '{}@{}'",
            target.id, target.revision
        ));
    }
    Ok(())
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

    fn flow(&self, f: Flow<Target, Json>, keys: &mut BTreeSet<String>) -> Check<Flow<usize, Row>> {
        use Flow::*;
        let mut branch = |f: Box<_>| self.flow(*f, keys).map(Box::new);
        Ok(match f {
            Done(result) if !result.is_empty() => Done(result),
            Done(_) => return Err("empty workflow outcome".into()),
            Exists(q, key, yes, no) => {
                let i = self.resolve(q)?;
                if !matches!(self.ops[i].action, Action::Query(_)) || !valid_id(&key) {
                    return Err("invalid existence step".into());
                }
                let (yes, no) = (branch(yes)?, branch(no)?);
                keys.insert(key.clone());
                Exists(i, key, yes, no)
            }
            Invoke(op, key, cmd, yes, no) => {
                let i = self.resolve(op)?;
                let Action::Command(plan) = &self.ops[i].action else {
                    return Err("workflow requires a transition".into());
                };
                if !valid_id(&key) {
                    return Err("invalid workflow key".into());
                }
                if cmd
                    .as_object()
                    .is_none_or(|obj| obj.keys().any(|field| plan.command.resolve(field).is_err()))
                {
                    return Err(format!("{}: invalid workflow fields", plan.operation));
                }
                let row = plan
                    .command_row(cmd)
                    .map_err(|e| format!("{}: {}", plan.operation, e.first()))?;
                let (yes, no) = (branch(yes)?, branch(no)?);
                keys.insert(key.clone());
                Invoke(i, key, row, yes, no)
            }
        })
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
fn command(state: &Object, mut fields: Object, digest: &str) -> Check<(Target, Plan)> {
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
        .prepare(digest.to_owned())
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
        if !valid_id(&spec.partition) || spec.entities.is_empty() || spec.endpoints.is_empty() {
            return Err("application requires a partition, roots and endpoints".into());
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
                let (target, plan) = command(&module.state, fields, &artifact.sha256)?;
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
        for (target, body) in spec.workflows {
            let mut keys = BTreeSet::new();
            let flow = linker.flow(body, &mut keys)?;
            linker.add(target, 0, Action::Workflow(keys, flow))?;
        }
        // A referenced entity in one root can also be independently hosted.
        // Identity must mean the same contract in every component.
        let mut entities = BTreeMap::new();
        let mut enums = BTreeMap::new();
        let mut refinements = BTreeMap::new();
        for op in &linker.ops {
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
            for (id, schema) in &p.enums {
                if enums.insert(id, schema).is_some_and(|old| old != schema) {
                    return Err(format!("conflicting enum '{id}'"));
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
        Ok(Self {
            id: spec.application.id,
            revision: artifact.sha256,
            partition: spec.partition,
            roots,
            ops: linker.ops,
            routes,
            lines,
        })
    }

    pub(crate) fn root(&self, root: usize) -> &Plan {
        let Action::Command(plan) = &self.ops[self.roots[root]].action else {
            unreachable!("root command")
        };
        plan
    }
}
