//! Prepare structured workflows once. All branches, including compensation,
//! are admitted before execution. A task references one immutable catalog slot.
use super::{Action, Application, Linker, Target};
use crate::plan::{
    Bindings, Catalog, Check, Expr, Kind, Object, Row, Shape, Value, expect, valid_id,
};
use serde::Deserialize;
use serde_json::Value as Json;
use std::collections::{BTreeMap, BTreeSet};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Process {
    source: String,
    input: Shape,
    outcomes: Vec<String>,
    entry: Json,
    continuations: Vec<(String, Json)>,
    recovery: String,
    finalizer: Option<Json>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
enum Task {
    SomeRows(Target, BTreeMap<String, Arg>),
    EvaluateRelation(Target, String, Option<Json>),
    InvokeTransition(Target, String, BTreeMap<String, Arg>),
}

#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
enum Arg {
    Lit(Json),
    Input(String),
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Limits {
    maximum_items: usize,
    maximum_starts_per_activation: usize,
    maximum_parallelism: usize,
    minimum_parallelism: usize,
    capacity_domains: Vec<(String, usize)>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Mode {
    All,
    Any,
    RequiredCount { count: usize },
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Policy {
    mode: Mode,
    failure: String,
    cancellation: String,
    order: String,
    winners: Option<Json>,
    on_cancellation: Option<Json>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Branch {
    id: String,
    tasks: Vec<Task>,
    capacity: Option<String>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Join {
    policy: Policy,
    yes: Flow,
    no: Flow,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Flow {
    Fetch(String, Target, BTreeMap<String, Arg>, Box<Self>),
    Nonempty(String, String, Box<Self>),
    One(String, String, String, Box<Self>),
    ForEach(String, Box<Self>, Box<Self>),
    Advance,
    Return(String),
    Fail(String),
    Perform(Task, Box<Self>, Box<Self>),
    Choice(Expr<String>, Box<Self>, Box<Self>),
    Match(String, String, Box<Self>, Box<Self>),
    Fork {
        branches: Vec<Branch>,
        limits: Limits,
        join: Box<Join>,
    },
}

struct Step {
    operation: usize,
    // Only local point reads and transitions address an entity key.
    key: Option<usize>,
    payload: Option<Row>,
    // (request slot, command slot). Constant fields stay in the prepared row.
    copies: Vec<(usize, usize)>,
}

// The validated result may include nested objects and collections. Only
// scalar columns have direct operands in the local workflow profile. Both
// admission and acquisition use this layout in query declaration order.
fn columns(result: &Shape) -> impl Iterator<Item = &(String, Kind)> {
    result
        .0
        .iter()
        .filter(|(_, k)| matches!(k, Kind::Text | Kind::Integer | Kind::Flag | Kind::Enum(_)))
}

fn capture(query: &crate::QueryPlan, rows: Vec<Json>) -> Check<Vec<Row>> {
    let fields: Vec<_> = columns(&query.result).collect();
    rows.into_iter()
        .map(|mut row| {
            fields
                .iter()
                .map(|(name, k)| {
                    crate::plan::validation::scalar(row[name].take(), k, &query.enums)
                        .map_err(|_| format!("{}: invalid bound column '{name}'", query.id()))
                })
                .collect()
        })
        .collect()
}

enum Test {
    Task(usize),
    Nonempty(usize),
    Predicate(Expr<usize>),
    Fork {
        branches: Vec<Vec<usize>>,
        width: usize,
        threshold: usize,
    },
}

enum Node {
    // A producer's step index is its lexical storage slot. There is no
    // mutable name lookup and no query execution at a later use site.
    Fetch(usize, Box<Self>),
    One {
        slot: usize,
        empty: String,
        multiple: String,
        rest: Box<Prepared>,
    },
    ForEach {
        slot: usize,
        action: Box<Prepared>,
        next: Box<Self>,
    },
    Advance,
    Exit {
        outcome: String,
        failed: bool,
    },
    Decide(Test, Box<Self>, Box<Self>),
}

pub(crate) struct Prepared {
    pub(in crate::plan) input: Shape,
    pub(in crate::plan) outcomes: Vec<String>,
    pub(in crate::plan) can_fail: bool,
    steps: Vec<Step>,
    entry: Node,
}

// Only a loop body can advance. The singleton continuation must terminate.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Scope {
    Request,
    Iteration,
    Singleton,
}

struct Compiler<'a> {
    linker: &'a Linker,
    input: &'a Shape,
    bindings: BTreeMap<String, usize>,
    scope: Scope,
    steps: Vec<Step>,
    outcomes: BTreeSet<String>,
    can_fail: bool,
}

impl<'a> Compiler<'a> {
    fn new(linker: &'a Linker, input: &'a Shape, scope: Scope) -> Self {
        Self {
            linker,
            input,
            scope,
            bindings: BTreeMap::new(),
            steps: vec![],
            outcomes: BTreeSet::new(),
            can_fail: false,
        }
    }

    fn key(&self, name: &str) -> Check<usize> {
        let (slot, kind) = self.input.resolve(name)?;
        expect(kind, Kind::Text)?;
        Ok(slot)
    }

    // Commands and catalog reads share the same named, typed payload grammar.
    fn payload(
        &self,
        operation: &str,
        shape: &Shape,
        enums: &Catalog,
        mut args: BTreeMap<String, Arg>,
        copies: &mut Vec<(usize, usize)>,
    ) -> Check<Row> {
        if args.len() != shape.0.len() {
            return Err(format!("{}: invalid workflow fields", operation));
        }
        let mut row = Vec::with_capacity(args.len());
        for (name, kind) in &shape.0 {
            match args
                .remove(name)
                .ok_or_else(|| format!("missing argument '{name}'"))?
            {
                Arg::Input(field) => {
                    let (slot, actual) = self.input.resolve(&field)?;
                    expect(actual, kind.clone())?;
                    copies.push((slot, row.len()));
                    row.push(Value::Invalid);
                }
                Arg::Lit(v) => {
                    // Use the ordinary shape decoder for literals, including
                    // enum tokens and collection items. This runs once at link time.
                    let field = Shape(vec![(name.clone(), kind.clone())]);
                    let data = Object::from_iter([(name.clone(), v)]);
                    row.extend(
                        field
                            .read(data, enums)
                            .map_err(|e| format!("{}.{name}: {e}", operation))?,
                    );
                }
            }
        }

        Ok(row)
    }

    fn step(&mut self, task: Task) -> Check<usize> {
        let mut copies = Vec::new();
        let (operation, key, payload) = match task {
            Task::EvaluateRelation(target, key, policy) => {
                if policy.is_some() {
                    return Err("read policy requires a scheduling adapter".into());
                }
                let i = self.linker.resolve(target)?;
                if !matches!(self.linker.ops[i].action, Action::Query(_)) {
                    return Err("invalid existence step".into());
                }
                (i, Some(self.key(&key)?), None)
            }
            Task::SomeRows(target, args) => {
                let i = self.linker.resolve(target)?;
                let Action::Catalog(q) = &self.linker.ops[i].action else {
                    return Err("workflow requires a catalog query".into());
                };
                let row = self.payload(q.id(), &q.params, &q.enums, args, &mut copies)?;
                (i, None, Some(row))
            }
            Task::InvokeTransition(target, key, args) => {
                let i = self.linker.resolve(target)?;
                let Action::Command(plan) = &self.linker.ops[i].action else {
                    return Err("workflow requires a transition".into());
                };
                let row = self.payload(
                    &plan.operation,
                    &plan.command,
                    &plan.enums,
                    args,
                    &mut copies,
                )?;
                if copies.is_empty() {
                    plan.check_workflow_command(&row)?;
                }
                (i, Some(self.key(&key)?), Some(row))
            }
        };
        self.steps.push(Step {
            operation,
            key,
            payload,
            copies,
        });
        Ok(self.steps.len() - 1)
    }

    fn group(&mut self, branches: Vec<Branch>, limits: Limits, policy: Policy) -> Check<Test> {
        let n = branches.len();
        let threshold = match policy.mode {
            Mode::All => n,
            Mode::Any => 1,
            Mode::RequiredCount { count } => count,
        };
        if n < 2
            || !(1..=n).contains(&threshold)
            || n > limits.maximum_items
            || n > limits.maximum_starts_per_activation
            || limits.maximum_parallelism == 0
            || limits.minimum_parallelism != 1
            || !limits.capacity_domains.is_empty()
        {
            return Err("unsupported fork limits or join threshold".into());
        }
        if policy.cancellation != "awaitRemaining"
            || policy.failure != "excludeFailed"
            || policy.order != "branchIdentity"
            || policy.winners.is_some()
            || policy.on_cancellation.is_some()
        {
            return Err("join requires a scheduling adapter".into());
        }
        let mut work = Vec::with_capacity(n);
        let mut last = String::new();
        for b in branches {
            if !valid_id(&b.id) || b.id <= last || b.tasks.is_empty() || b.capacity.is_some() {
                return Err("expected distinct ordered fork branches with local tasks".into());
            }
            last = b.id;
            work.push(
                b.tasks
                    .into_iter()
                    .map(|t| self.step(t))
                    .collect::<Check<_>>()?,
            );
        }
        Ok(Test::Fork {
            branches: work,
            width: limits.maximum_parallelism,
            threshold,
        })
    }

    fn binding(&self, name: &str) -> Check<usize> {
        self.bindings
            .get(name)
            .copied()
            .ok_or_else(|| format!("unbound query result '{name}'"))
    }

    fn row_program(&mut self, slot: usize, scope: Scope, body: Flow) -> Check<Box<Prepared>> {
        let Action::Catalog(query) = &self.linker.ops[self.steps[slot].operation].action else {
            unreachable!()
        };
        let mut input = self.input.clone();
        // Request fields cannot contain '$'. Only the current row's
        // direct scalar fields extend this block's argument layout.
        input
            .0
            .extend(columns(&query.result).map(|(n, k)| (format!("$row.{n}"), k.clone())));
        let mut child = Compiler::new(self.linker, &input, scope);
        let entry = child.flow(body)?;
        self.outcomes.extend(child.outcomes.iter().cloned());
        self.can_fail |= child.can_fail;
        Ok(Box::new(Prepared {
            steps: child.steps,
            outcomes: child.outcomes.into_iter().collect(),
            can_fail: child.can_fail,
            entry,
            input,
        }))
    }

    fn flow(&mut self, flow: Flow) -> Check<Node> {
        let failed = matches!(flow, Flow::Fail(_));
        let (test, yes, no) = match flow {
            Flow::Advance => {
                if self.scope != Scope::Iteration {
                    return Err("advance outside iteration".into());
                }
                return Ok(Node::Advance);
            }
            Flow::Fetch(name, target, args, next) => {
                if self.scope != Scope::Request
                    || !valid_id(&name)
                    || self.bindings.contains_key(&name)
                {
                    return Err(format!("invalid query binding '{name}'"));
                }
                let slot = self.step(Task::SomeRows(target, args))?;
                self.bindings.insert(name.clone(), slot);
                let next = self.flow(*next)?;
                // Do not leak a binding into a sibling or rejection edge.
                self.bindings.remove(&name);
                return Ok(Node::Fetch(slot, Box::new(next)));
            }
            Flow::Nonempty(name, empty, next) => (
                Test::Nonempty(self.binding(&name)?),
                next,
                Box::new(Flow::Return(empty)),
            ),
            Flow::One(name, empty, multiple, rest) => {
                let slot = self.binding(&name)?;
                self.outcomes.insert(empty.clone());
                self.outcomes.insert(multiple.clone());
                return Ok(Node::One {
                    slot,
                    empty,
                    multiple,
                    rest: self.row_program(slot, Scope::Singleton, *rest)?,
                });
            }
            Flow::ForEach(name, body, next) => {
                let slot = self.binding(&name)?;
                return Ok(Node::ForEach {
                    slot,
                    action: self.row_program(slot, Scope::Iteration, *body)?,
                    next: Box::new(self.flow(*next)?),
                });
            }
            Flow::Return(outcome) | Flow::Fail(outcome) => {
                self.can_fail |= failed;
                self.outcomes.insert(outcome.clone());
                return Ok(Node::Exit { outcome, failed });
            }
            Flow::Perform(task, yes, no) => (Test::Task(self.step(task)?), yes, no),
            Flow::Choice(predicate, yes, no) => {
                let test = Bindings {
                    arithmetic: false,
                    state: self.input,
                    command: &Shape(vec![]),
                    enums: &Catalog::new(),
                }
                .checked(predicate, Kind::Flag)?;
                (Test::Predicate(test), yes, no)
            }
            Flow::Match(key, pattern, yes, no) => {
                let eq = Expr::Eq(
                    Box::new(Expr::Entity(self.key(&key)?)),
                    Box::new(Expr::Lit(Value::Text(pattern))),
                );
                (Test::Predicate(eq), yes, no)
            }
            Flow::Fork {
                branches,
                limits,
                join,
            } => {
                let Join { policy, yes, no } = *join;
                (
                    self.group(branches, limits, policy)?,
                    Box::new(yes),
                    Box::new(no),
                )
            }
        };
        Ok(Node::Decide(
            test,
            Box::new(self.flow(*yes)?),
            Box::new(self.flow(*no)?),
        ))
    }
}

impl Process {
    pub(super) fn prepare(self, linker: &Linker) -> Check<Prepared> {
        if self.recovery != "ephemeral"
            || self.finalizer.is_some()
            || !self.continuations.is_empty()
        {
            return Err(format!(
                "{}: workflow requires a scheduler for recovery, finalizers or continuations",
                self.source
            ));
        }
        self.input.validate(&Catalog::new(), false)?;
        if self.input.0.iter().any(|(name, _)| !valid_id(name)) {
            return Err("invalid workflow field".into());
        }
        let flow = serde_json::from_value(self.entry)
            .map_err(|e| format!("{}: unsupported or invalid process node: {e}", self.source))?;
        let mut compiler = Compiler::new(linker, &self.input, Scope::Request);
        let entry = compiler.flow(flow)?;
        if self.outcomes.len() != compiler.outcomes.len()
            || self
                .outcomes
                .iter()
                .any(|v| v.is_empty() || !compiler.outcomes.remove(v))
        {
            return Err("workflow terminal cases do not match the result contract".into());
        }
        let Compiler {
            steps, can_fail, ..
        } = compiler;
        Ok(Prepared {
            input: self.input,
            outcomes: self.outcomes,
            can_fail,
            steps,
            entry,
        })
    }
}

// Bounded both per group and across simultaneous HTTP and stdio requests.
// The local profile allows one worker, so lack of a permit permits inline
// execution. A scope cannot outlive the application lease or borrowed input.
const EXTRA_WORKERS: usize = 8;
static WORKERS: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
struct Permit;
impl Permit {
    fn acquire() -> Option<Self> {
        use std::sync::atomic::Ordering::Relaxed;
        WORKERS
            .try_update(Relaxed, Relaxed, |n| (n < EXTRA_WORKERS).then_some(n + 1))
            .ok()
            .map(|_| Self)
    }
}
impl Drop for Permit {
    fn drop(&mut self) {
        WORKERS.fetch_sub(1, std::sync::atomic::Ordering::Relaxed);
    }
}

// Always drain started work. Observe results in stable identity order, even
// if a later branch was the first to finish. Never retry a failed mutation.
fn parallel<E: Send>(
    branches: &[Vec<usize>],
    width: usize,
    task: &(impl Fn(usize) -> Result<bool, E> + Sync),
) -> Result<usize, E> {
    let run = |branch: &[usize]| {
        for i in branch {
            if !task(*i)? {
                return Ok(false);
            }
        }
        Ok(true)
    };
    let mut count = 0;
    for batch in branches.chunks(width.min(EXTRA_WORKERS + 1)) {
        std::thread::scope(|scope| {
            let mut work = Vec::with_capacity(batch.len());
            for branch in &batch[1..] {
                let worker = Permit::acquire().and_then(|permit| {
                    let run = &run;
                    std::thread::Builder::new()
                        .spawn_scoped(scope, move || {
                            let _permit = permit;
                            run(branch)
                        })
                        .ok()
                });
                work.push((branch, worker));
            }
            let mut result = run(&batch[0]).map(usize::from);
            for (branch, worker) in work {
                let done = match worker {
                    Some(handle) => handle
                        .join()
                        .unwrap_or_else(|p| std::panic::resume_unwind(p)),
                    None => run(branch),
                };
                result = result.and_then(|n| done.map(|ok| n + usize::from(ok)));
            }
            result
        })
        .map(|n| count += n)?;
    }
    Ok(count)
}

pub(crate) struct Request<'a> {
    program: &'a Prepared,
    input: Row,
    overrides: BTreeMap<usize, Row>,
}

impl Prepared {
    /// Resolve and validate every argument before the first repository call.
    /// Reject unordered write/read and write/write aliases, including two
    /// different request fields whose values happen to identify the same row.
    pub(crate) fn bind<'a>(&'a self, app: &Application, args: Object) -> Check<Request<'a>> {
        if args.len() != self.input.0.len() {
            return Err("invalid workflow fields".into());
        }
        let input = self.input.read(args, &Catalog::new())?;
        self.bind_row(app, input)
    }

    fn bind_row<'a>(&'a self, app: &Application, input: Row) -> Check<Request<'a>> {
        let mut overrides = BTreeMap::new();
        for (i, step) in self.steps.iter().enumerate() {
            if let Some(slot) = step.key
                && !matches!(&input[slot], Value::Text(id) if valid_id(id))
            {
                return Err("invalid workflow key".into());
            }
            if !step.copies.is_empty() {
                let mut payload = step.payload.clone().expect("linked arguments");
                for &(src, dest) in &step.copies {
                    payload[dest] = input[src].clone();
                }
                if let Action::Command(plan) = &app.ops[step.operation].action {
                    plan.check_workflow_command(&payload)?;
                }
                overrides.insert(i, payload);
            }
        }
        let request = Request {
            program: self,
            input,
            overrides,
        };
        request.check_groups(app, &self.entry)?;
        Ok(request)
    }
}

impl<'a> Request<'a> {
    fn key(&self, slot: usize) -> &str {
        let Value::Text(key) = &self.input[slot] else {
            unreachable!()
        };
        key
    }

    fn check_groups(&self, app: &Application, node: &Node) -> Check<()> {
        let (test, yes, no) = match node {
            Node::Decide(test, yes, no) => (test, yes, no),
            Node::Fetch(_, next) | Node::ForEach { next, .. } => {
                return self.check_groups(app, next);
            }
            Node::One { .. } | Node::Advance | Node::Exit { .. } => return Ok(()),
        };
        if let Test::Fork { branches, .. } = test {
            let mut seen = BTreeMap::new();
            for (branch, tasks) in branches.iter().enumerate() {
                for &i in tasks {
                    let step = &self.program.steps[i];
                    let Some(slot) = step.key else { continue };
                    let row = (app.ops[step.operation].root, self.key(slot));
                    let writes = step.payload.is_some();
                    let previous = seen.entry(row).or_insert((branch, false));
                    if previous.0 != branch && (previous.1 || writes) {
                        return Err("parallel branches conflict on the same entity key".into());
                    }
                    previous.1 |= writes;
                }
            }
        }
        self.check_groups(app, yes)?;
        self.check_groups(app, no)
    }

    /// Typed predicates contain no arithmetic or external operations. All
    /// adapter faults escape without selecting an authored rejection edge.
    pub(crate) async fn run<E: Send, F: Future<Output = Result<Vec<Json>, E>> + Send>(
        &self,
        app: &Application,
        apply: impl Fn(usize, &str, Option<&Row>) -> Result<bool, E> + Sync,
        read: impl Fn(usize, Row) -> F + Sync,
        invalid: impl Fn(String) -> E + Sync,
    ) -> Result<(&'a str, bool), E> {
        Ok(self
            .walk(app, &apply, &read, &invalid)
            .await?
            .expect("top-level workflow exit"))
    }

    // Only a row action can advance without returning an outcome. Nested
    // acquisition or traversal inside an action is rejected at admission.
    async fn walk<E: Send, F: Future<Output = Result<Vec<Json>, E>> + Send>(
        &self,
        app: &Application,
        apply: &(impl Fn(usize, &str, Option<&Row>) -> Result<bool, E> + Sync),
        read: &(impl Fn(usize, Row) -> F + Sync),
        invalid: &(impl Fn(String) -> E + Sync),
    ) -> Result<Option<(&'a str, bool)>, E> {
        let payload = |i: usize| {
            self.overrides
                .get(&i)
                .or(self.program.steps[i].payload.as_ref())
        };
        let local = |i: usize| {
            let step = &self.program.steps[i];
            apply(
                step.operation,
                self.key(step.key.expect("local step")),
                payload(i),
            )
        };
        let acquire = |i: usize| {
            read(
                self.program.steps[i].operation,
                payload(i).expect("query arguments").clone(),
            )
        };
        let task = |i: usize| async move {
            let step = &self.program.steps[i];
            match step.key {
                Some(_) => local(i),
                None => Ok(!acquire(i).await?.is_empty()),
            }
        };
        let mut bags = BTreeMap::new();
        let mut node = &self.program.entry;
        loop {
            match node {
                Node::Exit { outcome, failed } => return Ok(Some((outcome, *failed))),
                Node::Advance => return Ok(None),
                Node::Fetch(slot, next) => {
                    let Action::Catalog(q) = &app.ops[self.program.steps[*slot].operation].action
                    else {
                        unreachable!("linked catalog acquisition")
                    };
                    // Decode the complete observation once. No JSON lookups,
                    // provider calls or name resolution during later passes.
                    bags.insert(*slot, capture(q, acquire(*slot).await?).map_err(invalid)?);
                    node = next;
                }
                Node::One {
                    slot,
                    empty,
                    multiple,
                    rest,
                } => {
                    let row = match bags[slot].as_slice() {
                        [] => return Ok(Some((empty, false))),
                        [row] => row,
                        _ => return Ok(Some((multiple, false))),
                    };
                    let mut input = self.input.clone();
                    input.extend_from_slice(row);
                    let bound = rest.bind_row(app, input).map_err(invalid)?;
                    return Box::pin(bound.walk(app, apply, read, invalid)).await;
                }
                Node::ForEach { slot, action, next } => {
                    let rows = &bags[slot];
                    if rows.is_empty() {
                        node = next;
                        continue;
                    }
                    // Preflight all commands before the first commit of the pass.
                    // Keep a single scratch row because the request may itself be large.
                    enum Pass {
                        Validate,
                        Execute,
                    }
                    let mut input = self.input.clone();
                    for pass in [Pass::Validate, Pass::Execute] {
                        for row in rows {
                            input.extend_from_slice(row);
                            let bound = action.bind_row(app, input).map_err(invalid)?;
                            if matches!(pass, Pass::Execute)
                                && let Some(exit) =
                                    Box::pin(bound.walk(app, apply, read, invalid)).await?
                            {
                                return Ok(Some(exit));
                            }
                            input = bound.input;
                            input.truncate(self.input.len());
                        }
                    }
                    node = next;
                }
                Node::Decide(test, yes, no) => {
                    let ok = match test {
                        Test::Task(i) => task(*i).await?,
                        Test::Nonempty(slot) => !bags[slot].is_empty(),
                        Test::Predicate(p) => {
                            p.test(&self.input, &[]).expect("total workflow predicate")
                        }
                        Test::Fork {
                            branches,
                            width,
                            threshold,
                        } => {
                            if branches
                                .iter()
                                .flatten()
                                .all(|i| self.program.steps[*i].key.is_some())
                            {
                                parallel(branches, *width, &local)? >= *threshold
                            } else {
                                // Poll database branches concurrently without holding a
                                // thread per checkout. Drain each batch in identity order.
                                let mut count = 0;
                                for batch in branches.chunks((*width).min(EXTRA_WORKERS + 1)) {
                                    let results = futures_util::future::join_all(batch.iter().map(
                                        |branch| async move {
                                            for i in branch {
                                                if !task(*i).await? {
                                                    return Ok::<_, E>(false);
                                                }
                                            }
                                            Ok(true)
                                        },
                                    ))
                                    .await;
                                    for result in results {
                                        count += usize::from(result?);
                                    }
                                }
                                count >= *threshold
                            }
                        }
                    };
                    node = if ok { yes } else { no };
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::parallel;
    use std::sync::{Mutex, mpsc};
    use std::time::Duration;

    #[test]
    fn branches_overlap_and_rejection_stops_only_its_own_sequence() {
        let (send, recv) = mpsc::sync_channel(0);
        let recv = Mutex::new(recv);
        let result = parallel(&[vec![0, 1], vec![2, 3]], 2, &|i| match i {
            0 => {
                recv.lock().unwrap().recv_timeout(Duration::from_secs(5))?;
                Ok::<_, mpsc::RecvTimeoutError>(false)
            }
            1 => panic!("rejected branch advanced"),
            2 => Ok(true),
            3 => {
                send.send(()).unwrap();
                Ok(true)
            }
            _ => unreachable!(),
        });
        assert_eq!(result, Ok(1));
    }

    #[test]
    fn fault_drains_the_batch_in_identity_order_without_starting_more() {
        let observed = Mutex::new(vec![]);
        let result = parallel(&[vec![0], vec![1], vec![2]], 2, &|i| {
            observed.lock().unwrap().push(i);
            Err(i)
        });
        assert_eq!(result, Err(0));
        let mut seen = observed.into_inner().unwrap();
        seen.sort();
        assert_eq!(seen, [0, 1]);
    }
}
