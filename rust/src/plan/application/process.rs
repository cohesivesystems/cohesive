//! Prepare structured workflows once. All branches, including compensation,
//! are admitted before execution. A task references one immutable catalog slot.
mod collections;
mod completion;
mod environment;
use crate::plan::codec::process::BoundOperand;
use environment::{Environment, Formula, Operand, Projection};
mod correction;
mod finalizer;
mod groups;
mod invocation;
mod joins;
mod partitions;
#[cfg(all(feature = "databases", unix))]
use partitions::ChildJob;
#[cfg(all(feature = "databases", unix))]
pub(crate) use partitions::{ChildMode, ChildRound};
mod exchange;
mod inbound;
mod recurrence;
mod reply;
use joins::RoundPolicy;
mod event_scope;
mod selection;
#[cfg(all(feature = "databases", unix))]
pub(crate) use event_scope::{BoundScope, ScopeJournal};
#[cfg(all(feature = "databases", unix))]
pub(crate) use selection::{Bound as MatchPlan, Snapshot};
mod suspension;
use suspension::External;
#[cfg(all(feature = "databases", unix))]
pub(crate) use suspension::{
    Activation, MAX_BLOCKS, OutboundMessage, ProtocolSend, Saved, Serial, SerialExit,
};
mod waits;
use super::{Action, Application, Linker, Target};
use crate::plan::codec::Isolation;
use crate::plan::journal::Wait;
#[cfg(unix)]
use crate::plan::journal::{ChildRequest, ChildStep};
use crate::plan::{
    Bindings, Catalog, Check, Expr, Failure, Kind, Object, Row, Shape, Value, expect, valid_id,
    validation,
};
use correction::Correction;
use futures_util::FutureExt;
use serde::Deserialize;
use serde_json::Value as Json;
use std::collections::{BTreeMap, BTreeSet};

use crate::plan::codec::process::{
    Arbitration, Arg, Branch, Flow, Iteration, Join, JoinFailure, JoinMode, JoinPolicy, Recovery,
    Remaining, Task, WorkLimits,
};

/// The local profile only decodes structured nodes and executable child waits.
pub(super) type Process = crate::plan::codec::process::Process<Flow>;

// Traverse only executable call sites. A record literal, predicate or
// external signal contract that resembles a target is never a local call.
pub(in crate::plan) fn dependencies(
    body: &Json,
) -> Check<BTreeSet<(crate::plan::codec::DefinitionKind, Target)>> {
    use crate::plan::codec::DefinitionKind as Kind;
    fn task(t: Task) -> (Kind, Target) {
        match t {
            Task::Capture(_, _, source) => task(*source),
            Task::SomeRows(q, _) => (Kind::Query, q),
            Task::EvaluateRelation(q, ..) => (Kind::Read, q),
            Task::InvokeTransition(op, ..) => (Kind::Transition, op),
        }
    }
    fn visit(flow: Flow, calls: &mut BTreeSet<(Kind, Target)>) {
        let (yes, no) = match flow {
            Flow::Fetch(_, query, _, next) => {
                calls.insert((Kind::Query, query));
                return visit(*next, calls);
            }
            Flow::CompensationScope { groups, .. } => {
                calls.extend(groups.into_iter().map(|g| (Kind::Workflow, g.process)));
                return;
            }
            Flow::ForkProjected { branches, .. } => {
                calls.extend(branches.into_iter().map(|b| (Kind::Workflow, b.process)));
                return;
            }
            Flow::ForkOwned { process, .. } | Flow::InvokeOwned { process, .. } => {
                calls.insert((Kind::Workflow, process));
                return;
            }
            Flow::ForEachPartition { work, .. } => {
                calls.insert((Kind::Workflow, work.child.process));
                return;
            }
            Flow::InvokeProcess(child, ..) => {
                calls.insert((Kind::Workflow, child));
                return;
            }
            Flow::Rollback(_, next) | Flow::Nonempty(_, _, next) | Flow::One(_, _, _, next) => {
                return visit(*next, calls);
            }
            Flow::MatchOne(_, empty, multiple, next) => {
                visit(*next, calls);
                (empty, multiple)
            }
            Flow::PerformInto(action, ..) => {
                calls.insert(task(action));
                return;
            }
            Flow::Perform(action, yes, no) => {
                calls.insert(task(action));
                (yes, no)
            }
            Flow::Saga(_, forward, _, undo, next) => {
                visit(*forward, calls);
                (undo, next)
            }
            Flow::Atomic(_, yes, no)
            | Flow::BoundChoice(_, yes, no)
            | Flow::Choice(_, yes, no)
            | Flow::Match(_, _, yes, no)
            | Flow::ForEach(_, _, yes, no) => (yes, no),
            Flow::Fork { branches, join, .. } => {
                for branch in branches {
                    calls.extend(branch.tasks.into_iter().map(task));
                }
                let Join { yes, no, .. } = *join;
                visit(yes, calls);
                return visit(no, calls);
            }
            Flow::ScheduledFork { .. }
            | Flow::Join { .. }
            | Flow::ProtocolTurn(..)
            | Flow::SendExchange(..)
            | Flow::CompleteRecord { .. }
            | Flow::Request { .. }
            | Flow::Exchange { .. }
            | Flow::SendSignal { .. }
            | Flow::Reply { .. }
            | Flow::EmitEvent { .. }
            | Flow::RepeatAcrossActivation(_)
            | Flow::DurableCut { .. }
            | Flow::Timer { .. }
            | Flow::AwaitMatch { .. }
            | Flow::Advance
            | Flow::Return(_)
            | Flow::Fail(_) => return,
        };
        visit(*yes, calls);
        visit(*no, calls);
    }
    let mut calls = BTreeSet::new();
    // Only the keyed correction calls a local definition. A bounded
    // finalizer pins the external process and contract in the parent body.
    if body.get("finalizerTimeoutMs").is_none()
        && let Some(value) = body.get("finalizer").filter(|v| !v.is_null())
    {
        use crate::plan::codec::process::Effect;
        if let Effect::CancellationFinalizer { child } =
            Effect::deserialize(value).map_err(|e| format!("finalizer dependency: {e}"))?
        {
            calls.insert((Kind::Workflow, child.process));
        }
    }
    let blocks = body["continuations"]
        .as_array()
        .ok_or("expected workflow continuations")?;
    for value in std::iter::once(&body["entry"]).chain(blocks.iter().map(|b| &b[1])) {
        visit(
            Flow::deserialize(value).map_err(|e| format!("workflow dependency: {e}"))?,
            &mut calls,
        );
    }
    Ok(calls)
}

#[derive(Default)]
struct Frame {
    base: usize,
    results: Environment<Value>,
}

struct Step {
    projection: Option<Projection>,
    operands: Vec<Operand>,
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
            if row
                .as_object()
                .is_none_or(|o| o.len() != query.result.0.len())
            {
                return Err(format!("{}: invalid captured result shape", query.id()));
            }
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
    Bound(Box<Formula>),
    Fork {
        recovery: Option<RoundPolicy>,
        branches: Vec<Vec<usize>>,
        width: usize,
        threshold: usize,
    },
}

enum Node {
    Atomic {
        slot: usize,
        correction: Option<Box<Self>>,
        isolation: Isolation,
        // Slots belong to this body alone. Handler operations run after rollback.
        subjects: Vec<usize>,
        body: Box<Self>,
        next: Box<Self>,
    },
    Rollback(Box<Self>),
    Wait(Box<Wait<usize>>),
    External(Box<External>),
    // Sole action of a keyed row. The step carries the compiled input
    // projection, while the journal controls dispatch and joining.
    Child {
        target: Target,
        step: usize,
        accepted: String,
        rejected: String,
    },
    // A producer's step index is its lexical storage slot. There is no
    // mutable name lookup and no query execution at a later use site.
    Fetch(usize, Box<Self>),
    One {
        slot: usize,
        empty: Box<Self>,
        multiple: Box<Self>,
        rest: Box<Prepared>,
    },
    ForEach {
        slot: usize,
        policy: Iteration<usize>,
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
    // Parent-owned partition jobs cannot bypass independent admission.
    requires_admission: bool,
    #[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
    pub(crate) owns_partitions: bool,
    correction: Option<Correction>,
    pub(crate) finalizer: Option<Box<finalizer::Finalizer>>,
    pub(crate) durable_forks: bool,
    // A singleton tail has its own argument layout and local step indices.
    // Its receipt slots must be disjoint from the prefix that selected it.
    receipt_base: usize,
    pub(crate) atomic_isolation: Option<Isolation>,
    pub(crate) scopes: Vec<Isolation>,
    pub(in crate::plan) input: Shape,
    pub(in crate::plan) refinements: validation::Refinements,
    validation: Option<validation::Prepared>,
    pub(in crate::plan) outcomes: Vec<String>,
    pub(in crate::plan) can_fail: bool,
    steps: Vec<Step>,
    entry: Node,
    blocks: BTreeMap<String, Node>,
}

// Only a loop body can advance. The singleton continuation must terminate.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Scope {
    Request,
    Coordinator,
    DurableChild,
    ChildRow,
    Iteration,
    ParallelRow,
    Singleton,
}

struct Compiler<'a> {
    linker: &'a Linker,
    input: &'a Shape,
    bindings: BTreeMap<String, usize>,
    scope: Scope,
    scopes: Vec<Isolation>,
    active: Option<Vec<usize>>,
    saga: bool,
    external: bool,
    durable: bool,
    owns_partitions: bool,
    durable_forks: bool,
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
            scopes: vec![],
            active: None,
            saga: false,
            external: false,
            durable: false,
            owns_partitions: false,
            durable_forks: false,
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
        mut operands: Option<&mut Vec<Operand>>,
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
                arg @ (Arg::Bound(_) | Arg::Computed(_)) => {
                    if !self.durable || self.scope != Scope::Request || self.active.is_some() {
                        return Err("expected a serial scalar binding".into());
                    }
                    operands
                        .as_deref_mut()
                        .ok_or("expected command argument")?
                        .push(Operand {
                            expr: Formula::new(match arg {
                                Arg::Bound(path) => Expr::Entity(BoundOperand::Value(
                                    std::iter::once(path.binding).chain(path.fields).collect(),
                                )),
                                Arg::Computed(expr) => expr,
                                _ => unreachable!(),
                            }),
                            slot: row.len(),
                            kind: kind.clone(),
                        });
                    row.push(Value::Invalid);
                }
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
        let mut operands = Vec::new();
        let (operation, key, payload) = match task {
            Task::Capture(..) => return Err("result binding requires a serial decision".into()),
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
                let row = self.payload(q.id(), &q.params, &q.enums, args, &mut copies, None)?;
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
                    Some(&mut operands),
                )?;
                if copies.is_empty() && operands.is_empty() {
                    plan.check_workflow_command(&row)?;
                }
                (i, Some(self.key(&key)?), Some(row))
            }
        };
        // Keep scans for placement checks. Only keyed tasks take row locks.
        if let Some(slots) = &mut self.active {
            slots.push(self.steps.len());
        }
        self.steps.push(Step {
            projection: None,
            operands,
            operation,
            key,
            payload,
            copies,
        });
        Ok(self.steps.len() - 1)
    }

    fn group(
        &mut self,
        branches: Vec<Branch>,
        limits: WorkLimits,
        policy: JoinPolicy,
    ) -> Check<Test> {
        let n = branches.len();
        let threshold = match policy.mode {
            JoinMode::All => n,
            JoinMode::Any => 1,
            JoinMode::EventScope { .. } => {
                return Err("event scope requires a scheduled fork".into());
            }
            JoinMode::RequiredCount { count } => {
                usize::try_from(count).map_err(|_| "join threshold exceeds host size")?
            }
        };
        if n < 2
            || !(1..=n).contains(&threshold)
            || n as u64 > limits.maximum_items
            || n as u64 > limits.maximum_starts_per_activation
            || limits.maximum_parallelism == 0
            || limits.minimum_parallelism != 1
            || !limits.capacity_domains.is_empty()
        {
            return Err("unsupported fork limits or join threshold".into());
        }
        if policy.order != Arbitration::BranchIdentity
            || policy.winners.is_some()
            || policy.on_cancellation.is_some()
        {
            return Err("join requires a scheduling adapter".into());
        }
        let recovery = if self.durable {
            self.durable_forks = true;
            Some(RoundPolicy::check(&branches, &limits, &policy)?)
        } else {
            if policy.cancellation != Remaining::Await
                || policy.failure != JoinFailure::ExcludeFailed
            {
                return Err("join requires a scheduling adapter".into());
            }
            None
        };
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
                    .map(|t| {
                        let slot = self.step(t)?;
                        if !self.steps[slot].operands.is_empty() {
                            return Err("bound arguments require a serial step".into());
                        }
                        Ok(slot)
                    })
                    .collect::<Check<_>>()?,
            );
        }
        Ok(Test::Fork {
            recovery,
            branches: work,
            width: usize::try_from(limits.maximum_parallelism)
                .map_err(|_| "fork width exceeds host size")?,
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
            requires_admission: false,
            owns_partitions: false,
            correction: None,
            finalizer: None,
            durable_forks: false,
            receipt_base: if scope == Scope::Singleton {
                self.steps.len()
            } else {
                0
            },
            // Lexical row scopes extend an already validated request.
            refinements: Default::default(),
            validation: None,
            blocks: BTreeMap::new(),
            steps: child.steps,
            outcomes: child.outcomes.into_iter().collect(),
            atomic_isolation: None,
            scopes: vec![],
            can_fail: child.can_fail,
            entry,
            input,
        }))
    }

    fn wait(&self, plan: Check<Wait<usize>>) -> Check<Node> {
        if self.scope != Scope::DurableChild {
            return Err("wait requires a durable child".into());
        }
        Ok(Node::Wait(Box::new(plan?)))
    }

    // A paired body must commit at least one command on every successful
    // path. A point read may guard absence. All task refusals must abort.
    fn participant(mut node: &Flow) -> bool {
        let mut wrote = false;
        loop {
            let (yes, no) = match node {
                Flow::Perform(Task::EvaluateRelation(..), yes, no)
                    if matches!(**yes, Flow::Fail(_)) =>
                {
                    (no, yes)
                }
                Flow::Perform(task, yes, no) => {
                    wrote |= matches!(task, Task::InvokeTransition(..));
                    (yes, no)
                }
                Flow::Choice(_, yes, no) | Flow::Match(_, _, yes, no) => (yes, no),
                Flow::Advance => return wrote,
                _ => return false,
            };
            if !matches!(**no, Flow::Fail(_)) {
                return false;
            }
            node = yes;
        }
    }

    fn atomic(
        &mut self,
        isolation: Isolation,
        body: Flow,
        undo: Option<(Isolation, Box<Flow>)>,
        next: Option<Box<Flow>>,
    ) -> Check<Node> {
        if self.scope != Scope::Request || self.active.is_some() {
            return Err("atomic block requires a non-nested serial request".into());
        }
        let slot = self.scopes.len();
        self.scopes.push(isolation);
        self.active = Some(Vec::new());
        let body = Box::new(self.flow(body)?);
        let subjects = self.active.take().ok_or("missing atomic scope")?;
        let correction = match undo {
            Some((level, undo)) => Some(Box::new(self.atomic(level, *undo, None, None)?)),
            None => None,
        };
        let next = Box::new(match next {
            Some(next) => self.flow(*next)?,
            None => Node::Advance,
        });
        Ok(Node::Atomic {
            slot,
            isolation,
            subjects,
            body,
            correction,
            next,
        })
    }

    // Error arms keep the original argument layout and receipt slots.
    // Like the row continuation they terminate locally, without access to
    // captured bags or a second capture, suspension or nested transaction.
    fn cardinality_arm(&mut self, flow: Flow) -> Check<Box<Node>> {
        let outer = std::mem::replace(&mut self.scope, Scope::Singleton);
        let bindings = std::mem::take(&mut self.bindings);
        let arm = self.flow(flow);
        self.bindings = bindings;
        self.scope = outer;
        arm.map(Box::new)
    }

    fn project(
        &mut self,
        source: Task,
        field: Option<String>,
        name: String,
        schema: Option<Target>,
    ) -> Check<usize> {
        if !self.durable
            || self.scope != Scope::Request
            || self.active.is_some()
            || !valid_id(&name)
            || name == "input"
        {
            return Err("invalid serial result binding".into());
        }
        let producer = match &source {
            Task::EvaluateRelation(target, ..) | Task::InvokeTransition(target, ..) => {
                target.clone()
            }
            _ => return Err("invalid captured task".into()),
        };
        let slot = self.step(source)?;
        let step = &mut self.steps[slot];
        let action = &self.linker.ops[step.operation].action;
        step.projection = Some(if let Some(field) = field {
            let kind = match action {
                Action::Query(q) => q.result.resolve(&field)?.1,
                Action::Command(_) if field == "applied" => Kind::Flag,
                Action::Command(_) if field == "outcome" => Kind::Text,
                _ => return Err("invalid captured task field".into()),
            };
            Projection::new(name, field, kind, schema)?
        } else {
            let shape = match action {
                Action::Query(q) => q.result.clone(),
                Action::Command(_) => Shape(vec![
                    ("applied".into(), Kind::Flag),
                    ("outcome".into(), Kind::Text),
                ]),
                _ => return Err("invalid result producer".into()),
            };
            Projection::record(name, shape, &producer, schema)?
        });
        Ok(slot)
    }

    fn exchange(
        &mut self,
        port: crate::plan::codec::process::ExchangePort,
        args: BTreeMap<String, Arg>,
        next: crate::plan::codec::process::Continuation,
        reply: Option<Box<suspension::Turn>>,
    ) -> Check<Node> {
        if !self.durable
            || self.scope != Scope::Request
            || self.active.is_some()
            || next.output.is_some() != reply.is_some()
        {
            return Err("participant.invalidSendScope".into());
        }
        if !args
            .values()
            .all(|v| matches!(v, Arg::Computed(_) | Arg::Bound(_)))
        {
            return Err("participant.invalidArguments".into());
        }
        let mut fields = Vec::new();
        self.payload(
            &port.target.id,
            &port.fields,
            &Catalog::new(),
            args,
            &mut vec![],
            Some(&mut fields),
        )?;
        self.external = true;
        Ok(Node::External(Box::new(External::Protocol {
            port,
            fields,
            next: next.target,
            reply,
        })))
    }

    fn flow(&mut self, flow: Flow) -> Check<Node> {
        let failed = matches!(flow, Flow::Fail(_));
        let (test, yes, no) = match flow {
            Flow::Atomic(isolation, body, next) => {
                return self.atomic(isolation, *body, None, Some(next));
            }
            Flow::Saga(level, body, undo_level, undo, next) => {
                let tail = match &*next {
                    Flow::Saga(..) | Flow::Return(_) | Flow::Fail(_) => true,
                    Flow::Atomic(_, last, exit) => {
                        Self::participant(last) && matches!(**exit, Flow::Return(_))
                    }
                    _ => false,
                };
                if !tail || !Self::participant(&body) || !Self::participant(&undo) {
                    return Err("saga requires commands with explicit abort edges".into());
                }
                self.saga = true;
                return self.atomic(level, *body, Some((undo_level, undo)), Some(next));
            }
            Flow::Rollback(reason, handler) => {
                let subjects = self.active.take().ok_or("rollback outside atomic block")?;
                self.outcomes.insert(reason);
                let handler = self.flow(*handler)?;
                self.active = Some(subjects);
                return Ok(Node::Rollback(Box::new(handler)));
            }
            Flow::SendExchange(port, args, next) => return self.exchange(port, args, next, None),
            Flow::ProtocolTurn(port, args, next, response, missed) => {
                let binding = next.output.as_ref().ok_or("participant.invalidReplyPort")?;
                if port.sender != response.receiver || port.receiver != response.sender {
                    return Err("participant.invalidReplyPort".into());
                }
                let projection = Projection::record(
                    binding.name.clone(),
                    response.fields.clone(),
                    &response.target,
                    Some(binding.schema.clone()),
                )?;
                self.outcomes.insert(missed.clone());
                let reply = suspension::Turn {
                    port: response,
                    projection,
                    missed,
                };
                return self.exchange(port, args, next, Some(Box::new(reply)));
            }
            effect @ (Flow::Timer { .. } | Flow::AwaitMatch { .. } | Flow::SendSignal { .. })
                if self.scope == Scope::Request && self.active.is_none() =>
            {
                self.external = true;
                return Ok(Node::External(Box::new(External::wait(
                    self.input, effect,
                )?)));
            }
            effect @ Flow::Exchange { .. } => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("typed request requires a serial durable workflow".into());
                }
                self.external = true;
                return Ok(Node::External(Box::new(External::Exchange(Box::new(
                    exchange::Plan::compile(self.input, effect)?,
                )))));
            }
            effect @ (Flow::Reply { .. } | Flow::Request { .. } | Flow::EmitEvent { .. }) => {
                if self.scope != Scope::Request || self.active.is_some() {
                    return Err("external effect requires a serial durable workflow".into());
                }
                self.external = true;
                return Ok(Node::External(Box::new(External::compile(effect)?)));
            }
            Flow::CompleteRecord {
                response,
                source,
                arguments,
            } => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("expected durable child result".into());
                }
                self.external = true;
                self.outcomes.insert(response.outcome.clone());
                let plan = completion::Completion::compile(response, source, arguments)?;
                return Ok(Node::External(Box::new(External::Complete(Box::new(plan)))));
            }
            effect @ Flow::CompensationScope { .. } => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("compensation scope requires a durable serial workflow".into());
                }
                self.external = true;
                self.owns_partitions = true;
                let plan = groups::ScopePlan::compile(self.linker, effect)?;
                return Ok(Node::External(Box::new(External::Compensation(Box::new(
                    plan,
                )))));
            }
            effect @ (Flow::ForkOwned { .. } | Flow::ForkProjected { .. }) => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("fork requires a durable serial workflow".into());
                }
                self.external = true;
                self.owns_partitions = true;
                let plan = groups::Plan::compile(self.linker, effect)?;
                return Ok(Node::External(Box::new(External::Group(Box::new(plan)))));
            }
            effect @ Flow::InvokeOwned { .. } => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("child invocation requires a durable serial workflow".into());
                }
                self.external = true;
                self.owns_partitions = true;
                let plan = invocation::Plan::compile(self.linker, effect)?;
                return Ok(Node::External(Box::new(External::Invoke(Box::new(plan)))));
            }
            Flow::ForEachPartition {
                work,
                completed,
                failed,
            } => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("partition work requires a durable serial workflow".into());
                }
                self.external = true;
                self.durable_forks = true;
                let plan = partitions::Plan::compile(self.linker, *work, completed, failed)?;
                self.owns_partitions |= plan.resumable;
                return Ok(Node::External(Box::new(External::Partitions(Box::new(
                    plan,
                )))));
            }
            Flow::RepeatAcrossActivation(spec) => {
                if self.scope != Scope::Request || self.active.is_some() || !self.durable {
                    return Err("recurrence requires a durable serial workflow".into());
                }
                self.external = true;
                let plan = recurrence::Plan::compile(self.input, *spec)?;
                return Ok(Node::External(Box::new(External::Repeat(Box::new(plan)))));
            }
            Flow::ScheduledFork { .. } | Flow::Join { .. } => {
                return Err("unpaired scheduled scope".into());
            }
            Flow::DurableCut { resume } => return self.wait(Wait::checkpoint(resume)),
            Flow::SendSignal { .. } => {
                return Err("signal requires a serial durable workflow".into());
            }
            Flow::Timer { due_at, next } => {
                return self.wait(Wait::timer(self.input, due_at, next));
            }
            Flow::AwaitMatch { clauses, policy } => {
                return self.wait(Wait::signal(self.input, clauses, policy));
            }
            Flow::Advance => {
                if self.active.is_none()
                    && !matches!(self.scope, Scope::Iteration | Scope::ParallelRow)
                {
                    return Err("advance outside iteration".into());
                }
                return Ok(Node::Advance);
            }
            Flow::Fetch(name, target, args, next) => {
                if !matches!(self.scope, Scope::Request | Scope::Coordinator)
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
                // The compact encoding of two returns has the same semantics.
                return self.flow(Flow::MatchOne(
                    name,
                    Box::new(Flow::Return(empty)),
                    Box::new(Flow::Return(multiple)),
                    rest,
                ));
            }
            Flow::MatchOne(name, empty, multiple, rest) => {
                let slot = self.binding(&name)?;
                return Ok(Node::One {
                    slot,
                    empty: self.cardinality_arm(*empty)?,
                    multiple: self.cardinality_arm(*multiple)?,
                    rest: self.row_program(slot, Scope::Singleton, *rest)?,
                });
            }
            Flow::ForEach(name, policy, body, next) => {
                let slot = self.binding(&name)?;
                let scope = match policy {
                    Iteration::Sequential => Scope::Iteration,
                    Iteration::Partitioned { .. }
                        if self.scope == Scope::Coordinator
                            && matches!(*body, Flow::InvokeProcess(..)) =>
                    {
                        Scope::ChildRow
                    }
                    _ => Scope::ParallelRow,
                };
                let action = self.row_program(slot, scope, *body)?;
                let policy = match policy {
                    Iteration::Sequential => Iteration::Sequential,
                    Iteration::Parallel { limit } => Iteration::Parallel { limit },
                    Iteration::Partitioned { limit, key } => {
                        // Only the captured columns follow the request slots.
                        // Resolve against the same layout used for row operands.
                        let (slot, kind) = action.input.resolve(&format!("$row.{key}"))?;
                        expect(kind, Kind::Text)?;
                        Iteration::Partitioned {
                            limit,
                            key: slot - self.input.0.len(),
                        }
                    }
                };
                return Ok(Node::ForEach {
                    slot,
                    policy,
                    action,
                    next: Box::new(self.flow(*next)?),
                });
            }
            Flow::InvokeProcess(target, args, accepted, rejected) => {
                if self.scope != Scope::ChildRow {
                    return Err("invokeProcess requires a durable partitioned row".into());
                }
                let operation = self.linker.resolve(target.clone())?;
                let Action::Workflow(child) = &self.linker.ops[operation].action else {
                    return Err("expected a child workflow".into());
                };
                if matches!(child.entry, Node::Fetch(..)) || !child.outcomes.contains(&accepted) {
                    return Err("expected a local child and declared return case".into());
                }
                let mut copies = Vec::new();
                let payload = self.payload(
                    &target.id,
                    &child.input,
                    &Catalog::new(),
                    args,
                    &mut copies,
                    None,
                )?;
                let step = self.steps.len();
                self.steps.push(Step {
                    projection: None,
                    operands: Vec::new(),
                    operation,
                    key: None,
                    payload: Some(payload),
                    copies,
                });
                self.outcomes.insert(rejected.clone());
                return Ok(Node::Child {
                    target,
                    step,
                    accepted,
                    rejected,
                });
            }
            Flow::Return(outcome) | Flow::Fail(outcome) => {
                self.can_fail |= failed;
                self.outcomes.insert(outcome.clone());
                return Ok(Node::Exit { outcome, failed });
            }
            Flow::PerformInto(source, field, next, missing) => {
                let binding = next.output.ok_or("missing continuation output")?;
                let slot = self.project(source, field, binding.name, Some(binding.schema))?;
                return Ok(Node::Decide(
                    Test::Task(slot),
                    Box::new(Node::External(Box::new(External::Transfer(next.target)))),
                    Box::new(self.flow(Flow::Return(missing))?),
                ));
            }
            // Pinned deployments used an inline success arm without a schema.
            Flow::Perform(Task::Capture(name, field, source), yes, no) => (
                Test::Task(self.project(*source, Some(field), name, None)?),
                yes,
                no,
            ),
            Flow::Perform(task, yes, no) => (Test::Task(self.step(task)?), yes, no),
            Flow::BoundChoice(expr, yes, no) => {
                if !self.durable || self.scope != Scope::Request || self.active.is_some() {
                    return Err("bound condition requires a serial durable workflow".into());
                }
                self.external = true;
                (Test::Bound(Box::new(Formula::new(expr))), yes, no)
            }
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
                if self.scope == Scope::ParallelRow {
                    return Err("nested parallel work is unsupported".into());
                }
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
    pub(super) fn prepare(self, linker: &Linker, scope: Scope) -> Check<Prepared> {
        // The delivery-driven Unix journal can resume an attempt, but cannot
        // rediscover accepted public requests. Never admit that substitution.
        if let Some(demand) = &self.durability {
            if *demand != crate::plan::codec::WorkflowDurability::Required {
                return Err("invalid workflow durability".into());
            }
            if scope != Scope::Request {
                return Err("explicit journal delivery cannot recover durable admissions".into());
            }
        }
        let (expected, name) = if scope == Scope::Request && self.durability.is_none() {
            (Recovery::Ephemeral, "ephemeral")
        } else {
            (Recovery::ContinueAttempt, "continueAttempt")
        };
        let coordinator = scope == Scope::Coordinator;
        let child = scope == Scope::DurableChild;
        let durable = scope == Scope::Request && self.durability.is_some() && cfg!(unix);
        if self.recovery != expected
            || (!coordinator && !durable && self.finalizer.is_some())
            || (self.finalizer_timeout_ms.is_some() && (!durable || self.finalizer.is_none()))
            || (!child && !durable && !self.continuations.is_empty())
        {
            return Err(format!(
                "{}: workflow requires a scheduler for recovery, finalizers or continuations (expected {name})",
                self.source
            ));
        }
        self.input.validate(&Catalog::new(), false)?;
        // The command binding format describes an input record without
        // introducing another catalog. A workflow has no state fields.
        let refinements = self.refinements.unwrap_or_default();
        refinements.validate()?;
        if !refinements.state.is_empty() {
            return Err("workflow cannot bind state refinements".into());
        }
        let validation = if refinements.command.is_empty() {
            None
        } else {
            Some(validation::Contract::default().prepare(
                &self.input,
                &Catalog::new(),
                &refinements,
            )?)
        };
        if self.input.0.iter().any(|(name, _)| !valid_id(name)) {
            return Err("invalid workflow field".into());
        }
        let mut compiler = Compiler::new(linker, &self.input, scope);
        compiler.durable = self.durability.is_some();
        let entry = self.entry;
        if coordinator && !matches!(entry, Flow::Fetch(..)) {
            return Err("journal coordinator requires an initial fetch".into());
        }
        let mut blocks = BTreeMap::new();
        let mut remaining = self.continuations;
        let scopes = remaining
            .iter()
            .filter(|(_, b)| matches!(b, Flow::ScheduledFork { .. }))
            .map(|(id, _)| id.clone())
            .collect::<Vec<_>>();
        let entry = if !scopes.is_empty() || matches!(entry, Flow::ScheduledFork { .. }) {
            if !durable
                || self.atomic_isolation.is_some()
                || remaining.len() > suspension::MAX_BLOCKS
            {
                return Err("event scope requires bounded durable execution".into());
            }
            // Consume private labels before the ordinary serial compiler can
            // bind a transfer into a branch or its join.
            let mut raw = BTreeMap::new();
            for (label, body) in remaining.drain(..) {
                if !valid_id(&label) || raw.insert(label, body).is_some() {
                    return Err("invalid or duplicate continuation".into());
                }
            }
            let compile_scope = |fork, raw: &mut BTreeMap<String, Flow>| -> Check<Node> {
                let plan = event_scope::Plan::compile(fork, raw, &self.input)?;
                Ok(Node::External(Box::new(External::Scope(Box::new(plan)))))
            };
            let root = if matches!(entry, Flow::ScheduledFork { .. }) {
                compile_scope(entry, &mut raw)?
            } else {
                compiler.flow(entry)?
            };
            for label in scopes {
                let fork = raw.remove(&label).ok_or("nested event scope")?;
                blocks.insert(label, compile_scope(fork, &mut raw)?);
            }
            remaining.extend(raw);
            root
        } else {
            compiler.flow(entry)?
        };
        for (label, body) in remaining {
            if !valid_id(&label) || blocks.insert(label, compiler.flow(body)?).is_some() {
                return Err("invalid or duplicate child continuation".into());
            }
        }
        if (child || blocks.is_empty())
            && compiler
                .steps
                .iter()
                .any(|s| s.projection.is_some() || !s.operands.is_empty())
        {
            return Err("bindings require a serial continuation".into());
        }
        if !child
            && (compiler.external || !blocks.is_empty() || (durable && self.finalizer.is_some()))
        {
            suspension::validate(
                &entry,
                &blocks,
                durable,
                self.finalizer.is_some()
                    || self.atomic_isolation.is_some()
                    || !compiler.scopes.is_empty(),
                &compiler.steps,
                &self.input,
            )?;
        }
        if self.outcomes.len() != compiler.outcomes.len()
            || self
                .outcomes
                .iter()
                .any(|v| v.is_empty() || !compiler.outcomes.remove(v))
        {
            return Err("workflow terminal cases do not match the result contract".into());
        }
        if compiler.saga && self.durability.is_none() {
            return Err("saga requires durable admission".into());
        }
        let Compiler {
            owns_partitions,
            durable_forks,
            steps,
            can_fail,
            scopes,
            ..
        } = compiler;
        if durable_forks && (!scopes.is_empty() || self.atomic_isolation.is_some()) {
            return Err("durable forks cannot share transaction scopes".into());
        }
        let mut program = Prepared {
            requires_admission: self.durability.is_some(),
            owns_partitions,
            durable_forks,
            correction: None,
            finalizer: None,
            receipt_base: 0,
            atomic_isolation: self.atomic_isolation,
            scopes,
            input: self.input,
            refinements,
            validation,
            outcomes: self.outcomes,
            can_fail,
            steps,
            entry,
            blocks,
        };
        if program.atomic_isolation.is_some() && !program.scopes.is_empty() {
            return Err("nested atomic workflows are unsupported".into());
        }
        if program.atomic_isolation.is_some() || !program.scopes.is_empty() {
            if scope != Scope::Request
                || (program.atomic_isolation.is_some() && self.durability.is_some())
            {
                return Err(
                    "atomic workflows require serial admission, whole attempts must be ephemeral"
                        .into(),
                );
            }
            program.check_serial()?;
        }
        if child {
            program.check_child()?;
        }
        if coordinator {
            let partition = program.partition()?;
            let Action::Catalog(query) =
                &linker.ops[program.steps[partition.fetch].operation].action
            else {
                unreachable!("linked fetch")
            };
            if columns(&query.result).count() != query.result.0.len() {
                return Err("journal requires scalar result columns".into());
            }
        }
        if let Some(effect) = self.finalizer {
            if coordinator {
                program.correction = Some(Correction::link(&program, linker, effect)?);
            } else {
                program.finalizer = Some(Box::new(finalizer::Finalizer::link(
                    &program,
                    effect,
                    self.finalizer_timeout_ms,
                )?));
            }
        }
        Ok(program)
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

// Named forks and local row batches share the same worker permits. The
// output order is the admission order, even when a later task wins a race.
fn scoped_batch<T: Sync, R: Send>(batch: &[T], run: impl Fn(&T) -> R + Sync) -> Vec<R> {
    std::thread::scope(|scope| {
        let mut work = Vec::with_capacity(batch.len());
        for item in &batch[1..] {
            let worker = Permit::acquire().and_then(|permit| {
                let run = &run;
                std::thread::Builder::new()
                    .spawn_scoped(scope, move || {
                        let _permit = permit;
                        run(item)
                    })
                    .ok()
            });
            work.push((item, worker));
        }
        let mut results = Vec::with_capacity(batch.len());
        results.push(run(&batch[0]));
        for (item, worker) in work {
            results.push(match worker {
                Some(handle) => handle
                    .join()
                    .unwrap_or_else(|p| std::panic::resume_unwind(p)),
                None => run(item),
            });
        }
        results
    })
}

// Always drain started work. Never retry a failed mutation.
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
        for done in scoped_batch(batch, |branch| run(branch)) {
            count += usize::from(done?);
        }
    }
    Ok(count)
}

// First-fit by position is equivalent to scanning pending rows in order
// and skipping keys already admitted in the current batch. The cursor
// advances at most once per batch, even on a long run of identical keys.
// Keep only positions, so no row payload is copied to build the schedule.
fn keyed_batches<'a>(
    keys: impl IntoIterator<Item = &'a str>,
    limit: std::num::NonZeroU32,
) -> Check<Vec<Vec<usize>>> {
    let mut batches: Vec<Vec<usize>> = Vec::new();
    let mut next = BTreeMap::new();
    let mut first = 0;
    for (index, key) in keys.into_iter().enumerate() {
        // Reject empty or entirely ASCII whitespace keys, including VT.
        if key.bytes().all(|b| matches!(b, b' ' | b'\t'..=b'\r')) {
            return Err(format!("blank iteration key at position {index}"));
        }
        let available = next.entry(key).or_insert(0);
        let batch = first.max(*available);
        if batch == batches.len() {
            batches.push(Vec::new());
        }
        batches[batch].push(index);
        *available = batch + 1;
        while first < batches.len() && batches[first].len() == limit.get() as usize {
            first += 1;
        }
    }
    Ok(batches)
}

impl Iteration<usize> {
    fn batches(&self, rows: &[Row]) -> Check<Vec<Vec<usize>>> {
        let Self::Partitioned { key, limit } = self else {
            return Err("expected a keyed parallel loop".into());
        };
        keyed_batches(
            rows.iter().map(|row| {
                let Value::Text(value) = &row[*key] else {
                    unreachable!("admitted partition column")
                };
                value.as_str()
            }),
            *limit,
        )
    }
}

// Local workers cannot drive asynchronous I/O. Fail the delivery if a
// future interpreter change admits a task that needs an executor.
fn local_result<T, E>(
    work: impl Future<Output = Result<T, E>>,
    invalid: impl FnOnce(String) -> E,
) -> Result<T, E> {
    work.now_or_never()
        .unwrap_or_else(|| Err(invalid("local workflow unexpectedly suspended".into())))
}

// A declared batch is one admission decision. Worker availability only
// affects physical scheduling. Drain the entire batch even when it exceeds
// local capacity. An adapter fault outranks any domain exit, then the
// earliest input position wins. Keep only one physical chunk of futures.
async fn parallel_rows<
    'b,
    T: Sync + 'b,
    R: Send,
    E: Send,
    F: Future<Output = Result<Option<R>, E>>,
>(
    batches: impl IntoIterator<Item = &'b [T]>,
    run: impl Fn(&T) -> F + Sync,
    local: bool,
    invalid: impl Fn(String) -> E + Sync,
) -> Result<Option<R>, E> {
    for batch in batches {
        let mut outcome = Ok(None);
        for chunk in batch.chunks(EXTRA_WORKERS + 1) {
            let results = if local && chunk.len() > 1 {
                // Only predicates, point reads and commits can occur on this
                // path. They are synchronous and require no Tokio context.
                scoped_batch(chunk, |row| local_result(run(row), &invalid))
            } else {
                futures_util::future::join_all(chunk.iter().map(&run)).await
            };
            for result in results {
                if matches!(outcome, Ok(None)) || (outcome.is_ok() && result.is_err()) {
                    outcome = result;
                }
            }
        }
        if !matches!(outcome, Ok(None)) {
            return outcome;
        }
    }
    Ok(None)
}

// After two different owners read the same entity, any write conflicts.
// Retain both positions because a later row can revisit the first key.
#[derive(Clone, Copy)]
enum Ownership {
    Exclusive { first: usize, writes: bool },
    Shared { first: usize, other: usize },
}

impl Ownership {
    fn claim(self, index: usize, write: bool, same: impl Fn(usize) -> bool) -> Result<Self, usize> {
        match self {
            Self::Exclusive { first, writes } if same(first) => Ok(Self::Exclusive {
                first,
                writes: writes || write,
            }),
            Self::Exclusive { first, writes } if writes || write => Err(first),
            Self::Exclusive { first, .. } => Ok(Self::Shared {
                first,
                other: index,
            }),
            Self::Shared { first, other } if write => Err(if same(first) { other } else { first }),
            Self::Shared { .. } => Ok(self),
        }
    }
}

// One application fixes the storage partition. Scheduling keys affect
// independence within this loop only. They never override repository scope.
#[derive(Default)]
struct Owners<'a>(BTreeMap<(usize, &'a str), Ownership>);

impl<'a> Owners<'a> {
    fn claim(
        &mut self,
        app: &Application,
        index: usize,
        step: &Step,
        key: &'a Value,
        same: impl Fn(usize) -> bool,
    ) -> Check<()> {
        let Value::Text(key) = key else {
            unreachable!("admitted text key")
        };
        let root = app.ops[step.operation].root;
        let state = self.0.entry((root, key)).or_insert(Ownership::Exclusive {
            first: index,
            writes: false,
        });
        *state = state
            .claim(index, step.payload.is_some(), same)
            .map_err(|prior| {
                format!(
                    "parallel work conflicts on entity '{}' at positions {prior} and {index}",
                    app.root(root).entity
                )
            })?;
        Ok(())
    }
}

pub(crate) struct Request<'a> {
    program: &'a Prepared,
    input: Row,
    overrides: BTreeMap<usize, Row>,
}

// A storage fault drops the active transaction. Only a normal decision can
// explicitly commit or roll back before following another control edge.
#[derive(Clone, Copy)]
pub(crate) enum TransactionEnd {
    Commit,
    Rollback,
}

// The interpreter owns control flow. The step slot is stable within one
// compiled workflow and identifies a receipt for a non-looping task.
pub(crate) trait StepExecutor<E>: Sync {
    fn begin(
        &self,
        _slot: usize,
        _isolation: Isolation,
        _subjects: Vec<(usize, &str)>,
    ) -> impl Future<Output = Check<()>> + Send {
        std::future::ready(Err("atomic block requires a transaction interpreter".into()))
    }
    fn finish(&self, _end: TransactionEnd) -> impl Future<Output = Check<()>> + Send {
        std::future::ready(Err("missing transaction interpreter".into()))
    }

    // Singleton subjects are known only after the row has been bound.
    fn enlist(&self, _subjects: Vec<(usize, &str)>) -> impl Future<Output = Check<()>> + Send {
        std::future::ready(Err("transaction cannot enlist query subjects".into()))
    }

    fn immediate(&self) -> bool;

    // Arithmetic overflow or a failed refinement on recorded data cannot improve on retry.
    fn invalid_binding(&self, reason: String, invalid: &(impl Fn(String) -> E + Sync)) -> E {
        invalid(reason)
    }

    // Only a durable executor can persist the selected result before continuing.
    fn capture(
        &self,
        _slot: usize,
        _op: usize,
        _key: &str,
        _command: Option<&Row>,
        _field: Option<&str>,
        invalid: &(impl Fn(String) -> E + Sync),
    ) -> impl Future<Output = Result<Option<Json>, E>> + Send {
        async move { Err(invalid("result journal unavailable".into())) }
    }

    // The interpreter, including local journal execution, owns branching.
    // A serial journal may return a captured decision without polling the
    // future. Other executors keep the existing execution path.
    fn observe<F: Future<Output = Result<bool, E>> + Send>(
        &self,
        _slot: usize,
        action: F,
    ) -> impl Future<Output = Result<bool, E>> + Send {
        action
    }
    // One wave must be durable before any of its dependents run.
    fn round(
        &self,
        _slots: &[usize],
        action: impl Future<Output = Result<Vec<bool>, E>> + Send,
    ) -> impl Future<Output = Result<Vec<bool>, E>> + Send {
        action
    }

    fn invoke(
        &self,
        slot: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
    ) -> impl Future<Output = Result<bool, E>> + Send;
}

struct Local<F>(F);

impl<E: Send, F> StepExecutor<E> for Local<F>
where
    F: Fn(usize, &str, Option<&Row>) -> Result<bool, E> + Sync,
{
    fn immediate(&self) -> bool {
        true
    }
    fn invoke(
        &self,
        _: usize,
        op: usize,
        key: &str,
        command: Option<&Row>,
    ) -> impl Future<Output = Result<bool, E>> + Send {
        std::future::ready((self.0)(op, key, command))
    }
}

impl Prepared {
    /// The serial journal profile has no nested singleton tails outside
    /// whole-attempt atomic workflows, which journal admission excludes.
    #[cfg(feature = "databases")]
    pub(in crate::plan) fn calls(&self, op: usize) -> bool {
        self.steps.iter().any(|s| s.operation == op)
    }

    // Until occurrence paths include row/branch identity, a database-backed
    // receipt slot must execute at most once per activation.
    pub(crate) fn check_serial(&self) -> Check<()> {
        self.visit_scopes(|_, _, _| Ok(()))
    }

    /// Visit each block's operation slots, including scans, alternatives and
    /// corrections. Only a sole command with commit/abort edges can publish
    /// without retaining provisional state across tasks.
    pub(crate) fn visit_scopes(
        &self,
        mut visit: impl FnMut(usize, usize, bool) -> Check<()>,
    ) -> Check<()> {
        let mut pending = vec![&self.entry];
        pending.extend(self.blocks.values());
        while let Some(node) = pending.pop() {
            match node {
                Node::External(_) => (),
                Node::Atomic {
                    slot,
                    subjects,
                    body,
                    next,
                    correction,
                    ..
                } => {
                    for &step in subjects {
                        let single = matches!(&**body, Node::Decide(Test::Task(i), yes, no)
                            if *i == step && matches!(**yes, Node::Advance)
                            && matches!(**no, Node::Exit { failed: true, .. }));
                        visit(*slot, self.steps[step].operation, single)?;
                    }
                    pending.extend([body.as_ref(), next.as_ref()]);
                    pending.extend(correction.as_deref());
                }
                Node::Fetch(_, next) if self.atomic_isolation.is_some() => pending.push(next),
                Node::Decide(Test::Nonempty(_), yes, no) if self.atomic_isolation.is_some() => {
                    pending.extend([yes.as_ref(), no.as_ref()]);
                }
                Node::One {
                    empty,
                    multiple,
                    rest,
                    ..
                } if self.atomic_isolation.is_some() => {
                    pending.extend([empty.as_ref(), multiple.as_ref()]);
                    rest.check_serial()?;
                }
                Node::Rollback(handler) => pending.push(handler),
                Node::Advance | Node::Exit { .. } => (),
                Node::Decide(
                    Test::Task(_)
                    | Test::Predicate(_)
                    | Test::Bound(_)
                    | Test::Fork {
                        recovery: Some(_), ..
                    },
                    yes,
                    no,
                ) => {
                    pending.extend([yes.as_ref(), no.as_ref()]);
                }
                _ => {
                    return Err("atomic receipt profile requires a finite serial workflow".into());
                }
            }
        }
        Ok(())
    }

    #[cfg(feature = "databases")]
    pub(crate) fn transaction_input<'a>(
        &'a self,
        app: &Application,
        key: &str,
    ) -> Check<(Request<'a>, Row)> {
        let args = vec![Value::Text(key.into())];
        Ok((self.bind_row(app, args.clone())?, args))
    }

    #[cfg(feature = "databases")]
    pub(crate) fn outcome_index(&self, token: &str) -> Check<usize> {
        self.outcomes
            .iter()
            .position(|c| c == token)
            .ok_or_else(|| "unknown workflow outcome".into())
    }

    #[cfg(feature = "databases")]
    pub(super) fn check_transaction(
        &self,
        get: bool,
        statuses: &[crate::plan::codec::Status],
    ) -> Check<()> {
        if self.atomic_isolation.is_none()
            || !matches!(self.input.0.as_slice(), [(_, Kind::Text)])
            || self.validation.is_some()
        {
            return Err(
                "HTTP transaction requires a whole atomic workflow with one text key".into(),
            );
        }
        // Check the same exit policy as the Lean linker, including the
        // continuation's separate step table. A rejected command can also
        // stage a receipt, so both edges require a compatible terminal.
        let check = |token: &str, failed: bool, issued: bool| -> Check<()> {
            let success = statuses[self.outcome_index(token)?].1 == 200;
            if (failed && success) || (issued && !failed && !success) {
                return Err(format!("transaction status conflicts with exit '{token}'"));
            }
            Ok(())
        };
        let mut pending = vec![(self, &self.entry, false)];
        while let Some((program, node, issued)) = pending.pop() {
            match node {
                Node::Fetch(_, next) => pending.push((program, next, issued)),
                Node::One {
                    empty,
                    multiple,
                    rest,
                    ..
                } => {
                    pending.extend([
                        (program, empty.as_ref(), issued),
                        (program, multiple.as_ref(), issued),
                    ]);
                    pending.push((rest, &rest.entry, issued));
                }
                Node::Decide(test, yes, no) => {
                    let writes = matches!(test,Test::Task(i) if program.steps[*i].key.is_some() && program.steps[*i].payload.is_some());
                    if get && writes {
                        return Err("GET transaction cannot execute a command".into());
                    }
                    pending.extend([
                        (program, yes.as_ref(), issued || writes),
                        (program, no.as_ref(), issued || writes),
                    ]);
                }
                Node::Exit { outcome, failed } => check(outcome, *failed, issued)?,
                _ => return Err("unsupported transaction control flow".into()),
            }
        }
        Ok(())
    }

    /// Resolve and validate every argument before the first repository call.
    /// Reject unordered write/read and write/write aliases, including two
    /// different request fields whose values happen to identify the same row.
    pub(crate) fn bind_input<'a>(
        &'a self,
        app: &Application,
        args: Object,
    ) -> Result<Request<'a>, Failure> {
        if args.len() != self.input.0.len() {
            return Err(Failure::Malformed("invalid workflow fields".into()));
        }
        let input = self
            .input
            .decode(args, &Catalog::new(), self.validation.as_ref())
            .map_err(|issues| {
                if self.validation.is_some() {
                    Failure::Input(issues)
                } else {
                    Failure::Malformed(issues.first())
                }
            })?;
        self.bind_row(app, input).map_err(Failure::Malformed)
    }

    // Storage and journal callers return diagnostics without HTTP envelopes.
    #[cfg(any(unix, feature = "databases"))]
    pub(crate) fn bind<'a>(&'a self, app: &Application, args: Object) -> Check<Request<'a>> {
        self.bind_input(app, args).map_err(|e| match e {
            Failure::Input(issues) => serde_json::json!(issues).to_string(),
            Failure::Malformed(message)
            | Failure::Snapshot(message)
            | Failure::Execution(message) => message,
        })
    }

    fn bind_row<'a>(&'a self, app: &Application, input: Row) -> Check<Request<'a>> {
        let mut overrides = BTreeMap::new();
        for (i, step) in self.steps.iter().enumerate() {
            if let Some(slot) = step.key
                && !matches!(&input[slot], Value::Text(id) if (app.root(app.ops[step.operation].root).valid_key)(id))
            {
                return Err("invalid workflow key".into());
            }
            if !step.copies.is_empty() {
                let mut payload = step.payload.clone().expect("linked arguments");
                for &(src, dest) in &step.copies {
                    payload[dest] = input[src].clone();
                }
                if step.operands.is_empty()
                    && let Action::Command(plan) = &app.ops[step.operation].action
                {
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
        if self.durable_forks {
            for block in self.blocks.values() {
                request.check_groups(app, block)?;
            }
        }
        Ok(request)
    }
}

// Row actions may advance. A wait can escape only from a journal-owned child.
#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
enum Stop<'a> {
    Finished(Option<(&'a str, bool)>),
    Waiting(&'a Wait<usize>),
    External(&'a External),
}

impl<'a> Request<'a> {
    fn payload(&self, i: usize) -> Option<&Row> {
        self.overrides
            .get(&i)
            .or(self.program.steps[i].payload.as_ref())
    }

    /// Resolve all subjects in the current argument layout. A singleton tail
    /// acquires its own set after binding the observed row.
    pub(crate) fn subjects<'b>(
        &'b self,
        app: &'b Application,
    ) -> impl Iterator<Item = (usize, &'b str)> {
        self.program.steps.iter().filter_map(|step| {
            step.key
                .map(|key| (app.ops[step.operation].root, self.key(key)))
        })
    }

    fn key(&self, slot: usize) -> &str {
        let Value::Text(key) = &self.input[slot] else {
            unreachable!()
        };
        key
    }

    fn check_groups(&self, app: &Application, node: &Node) -> Check<()> {
        let (test, yes, no) = match node {
            Node::Atomic {
                body,
                next,
                correction,
                ..
            } => {
                if let Some(undo) = correction {
                    self.check_groups(app, undo)?;
                }
                self.check_groups(app, body)?;
                return self.check_groups(app, next);
            }
            Node::Rollback(handler) => return self.check_groups(app, handler),
            Node::Decide(test, yes, no) => (test, yes, no),
            Node::Fetch(_, next) | Node::ForEach { next, .. } => {
                return self.check_groups(app, next);
            }
            Node::One {
                empty, multiple, ..
            } => {
                self.check_groups(app, empty)?;
                return self.check_groups(app, multiple);
            }
            Node::External(_)
            | Node::Wait(_)
            | Node::Advance
            | Node::Exit { .. }
            | Node::Child { .. } => {
                return Ok(());
            }
        };
        if let Test::Fork { branches, .. } = test {
            let mut seen = Owners::default();
            for (branch, tasks) in branches.iter().enumerate() {
                for &i in tasks {
                    let step = &self.program.steps[i];
                    let Some(slot) = step.key else { continue };
                    seen.claim(app, branch, step, &self.input[slot], |i| i == branch)?;
                }
            }
        }
        self.check_groups(app, yes)?;
        self.check_groups(app, no)
    }

    // Check all potential access paths before the first mutation, including
    // later batches and recovery commands. Borrow keys from the immutable
    // outer request or captured rows, never from the reusable scratch row.
    fn preflight_rows(
        &self,
        app: &Application,
        action: &Prepared,
        rows: &[Row],
        policy: &Iteration<usize>,
    ) -> Check<Row> {
        let mut input = self.input.clone();
        let mut owners = Owners::default();
        for (index, row) in rows.iter().enumerate() {
            input.extend_from_slice(row);
            input = action.bind_row(app, input)?.input;
            input.truncate(self.input.len());
            if !matches!(policy, Iteration::Sequential) {
                let same = |prior: usize| match policy {
                    Iteration::Partitioned { key, .. } => rows[prior][*key] == row[*key],
                    _ => prior == index,
                };
                for step in &action.steps {
                    let Some(slot) = step.key else { continue };
                    let key = self
                        .input
                        .get(slot)
                        .unwrap_or_else(|| &row[slot - self.input.len()]);
                    owners.claim(app, index, step, key, same)?;
                }
            }
        }
        Ok(input)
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
            .walk(app, &Local(apply), &read, &invalid)
            .await?
            .expect("top-level workflow exit"))
    }

    // A row action advances to the next row. A lexical transaction
    // intercepts its own advance and resumes after the commit.
    pub(crate) async fn walk<E: Send, F: Future<Output = Result<Vec<Json>, E>> + Send>(
        &self,
        app: &Application,
        apply: &impl StepExecutor<E>,
        read: &(impl Fn(usize, Row) -> F + Sync),
        invalid: &(impl Fn(String) -> E + Sync),
    ) -> Result<Option<(&'a str, bool)>, E> {
        match self
            .walk_from(
                &self.program.entry,
                &mut Frame::default(),
                app,
                apply,
                read,
                invalid,
            )
            .await?
        {
            Stop::Finished(result) => Ok(result),
            Stop::External(_) => Err(invalid("external effect requires durable dispatch".into())),
            Stop::Waiting(_) => Err(invalid("wait requires child activation".into())),
        }
    }

    async fn walk_from<E: Send, F: Future<Output = Result<Vec<Json>, E>> + Send>(
        &self,
        mut node: &'a Node,
        frame: &mut Frame,
        app: &Application,
        apply: &impl StepExecutor<E>,
        read: &(impl Fn(usize, Row) -> F + Sync),
        invalid: &(impl Fn(String) -> E + Sync),
    ) -> Result<Stop<'a>, E> {
        let occurrence_base = frame.base;
        let payload = |i| self.payload(i);
        let invoke = |i: usize| {
            let step = &self.program.steps[i];
            apply.invoke(
                self.program.receipt_base + occurrence_base + i,
                step.operation,
                self.key(step.key.expect("local step")),
                payload(i),
            )
        };
        let local = |i| local_result(invoke(i), invalid);
        let acquire = |i: usize| {
            read(
                self.program.steps[i].operation,
                payload(i).expect("query arguments").clone(),
            )
        };
        let task = |i: usize| async move {
            let step = &self.program.steps[i];
            match step.key {
                Some(_) => invoke(i).await,
                None => Ok(!acquire(i).await?.is_empty()),
            }
        };
        let mut bags = BTreeMap::new();
        // Replaying committed fallthroughs reconstructs the stack from the
        // pinned program. A rollback never registers the current correction.
        let mut after_commit: Option<(&Node, Option<&Node>)> = None;
        let mut pending = Vec::new();
        let mut unwinding = None;
        loop {
            match node {
                Node::Atomic {
                    slot,
                    correction,
                    isolation,
                    subjects,
                    body,
                    next,
                } => {
                    let keys = subjects
                        .iter()
                        .filter_map(|i| {
                            let step = &self.program.steps[*i];
                            step.key
                                .map(|k| (app.ops[step.operation].root, self.key(k)))
                        })
                        .collect();
                    apply
                        .begin(*slot, *isolation, keys)
                        .await
                        .map_err(invalid)?;
                    after_commit = Some((next, correction.as_deref()));
                    node = body;
                }
                Node::Rollback(handler) => {
                    apply
                        .finish(TransactionEnd::Rollback)
                        .await
                        .map_err(invalid)?;
                    after_commit = None;
                    node = handler;
                }
                Node::Advance => {
                    if let Some((next, correction)) = after_commit.take() {
                        apply
                            .finish(TransactionEnd::Commit)
                            .await
                            .map_err(invalid)?;
                        pending.extend(correction);
                        node = next;
                    } else if let Some(original) = unwinding {
                        let Some(undo) = pending.pop() else {
                            return Ok(Stop::Finished(Some((original, true))));
                        };
                        node = undo;
                    } else {
                        return Ok(Stop::Finished(None));
                    }
                }
                Node::Exit { outcome, failed } => {
                    if after_commit.take().is_some() {
                        let end = if *failed {
                            TransactionEnd::Rollback
                        } else {
                            TransactionEnd::Commit
                        };
                        apply.finish(end).await.map_err(invalid)?;
                    }
                    if unwinding.is_some() {
                        // A correction declined. Return its intervention case
                        // without releasing any earlier dependency.
                        return Ok(Stop::Finished(Some((outcome, false))));
                    }
                    if *failed && let Some(undo) = pending.pop() {
                        unwinding = Some(outcome.as_str());
                        node = undo;
                        continue;
                    }
                    return Ok(Stop::Finished(Some((outcome, *failed))));
                }
                Node::External(effect) => match effect.as_ref() {
                    External::Transfer(label) => node = &self.program.blocks[label],
                    _ => return Ok(Stop::External(effect)),
                },
                Node::Wait(wait) => return Ok(Stop::Waiting(wait)),
                Node::Child { .. } => {
                    return Err(invalid("child requires journal dispatch".into()));
                }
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
                    let rows = &bags[slot];
                    let [row] = rows.as_slice() else {
                        node = if rows.is_empty() { empty } else { multiple };
                        continue;
                    };
                    let mut input = self.input.clone();
                    input.extend_from_slice(row);
                    let bound = rest.bind_row(app, input).map_err(invalid)?;
                    if self.program.atomic_isolation.is_some() {
                        apply
                            .enlist(bound.subjects(app).collect())
                            .await
                            .map_err(invalid)?;
                    }
                    return Box::pin(bound.walk(app, apply, read, invalid))
                        .await
                        .map(Stop::Finished);
                }
                Node::ForEach {
                    slot,
                    policy,
                    action,
                    next,
                } => {
                    let rows = &bags[slot];
                    if rows.is_empty() {
                        node = next;
                        continue;
                    }
                    let mut input = self
                        .preflight_rows(app, action, rows, policy)
                        .map_err(invalid)?;
                    match policy {
                        Iteration::Sequential => {
                            for row in rows {
                                input.extend_from_slice(row);
                                let bound = action.bind_row(app, input).map_err(invalid)?;
                                if let Some(exit) =
                                    Box::pin(bound.walk(app, apply, read, invalid)).await?
                                {
                                    return Ok(Stop::Finished(Some(exit)));
                                }
                                input = bound.input;
                                input.truncate(self.input.len());
                            }
                        }
                        Iteration::Parallel { limit } | Iteration::Partitioned { limit, .. } => {
                            let local = apply.immediate()
                                && action.steps.iter().all(|step| step.key.is_some());
                            let run = |row: &Row| {
                                let mut input = self.input.clone();
                                input.extend_from_slice(row);
                                async move {
                                    let bound = action.bind_row(app, input).map_err(invalid)?;
                                    Box::pin(bound.walk(app, apply, read, invalid)).await
                                }
                            };
                            let outcome = if matches!(policy, Iteration::Partitioned { .. }) {
                                let batches = policy.batches(rows).map_err(invalid)?;
                                parallel_rows(
                                    batches.iter().map(Vec::as_slice),
                                    |&i| run(&rows[i]),
                                    local,
                                    invalid,
                                )
                                .await?
                            } else {
                                parallel_rows(
                                    rows.chunks(limit.get() as usize),
                                    run,
                                    local,
                                    invalid,
                                )
                                .await?
                            };
                            if let Some(exit) = outcome {
                                return Ok(Stop::Finished(Some(exit)));
                            }
                        }
                    }
                    node = next;
                }
                Node::Decide(test, yes, no) => {
                    let ok = match test {
                        Test::Task(i) => {
                            let step = &self.program.steps[*i];
                            let slot = occurrence_base + *i;
                            let dynamic = step
                                .arguments(payload(*i), frame, &self.input)
                                .map_err(|reason| apply.invalid_binding(reason, invalid))?;
                            if let Some(row) = &dynamic {
                                let Action::Command(plan) = &app.ops[step.operation].action else {
                                    return Err(invalid("expected a bound command".into()));
                                };
                                plan.check_workflow_command(row)
                                    .map_err(|reason| apply.invalid_binding(reason, invalid))?;
                            }
                            if let Some(capture) = &step.projection {
                                let value = apply
                                    .capture(
                                        slot,
                                        step.operation,
                                        self.key(step.key.expect("captured point task")),
                                        dynamic.as_ref().or_else(|| payload(*i)),
                                        capture.field.as_deref(),
                                        invalid,
                                    )
                                    .await?;
                                if let Some(raw) = value {
                                    capture
                                        .check_outcome(&app.ops[step.operation].action, &raw)
                                        .map_err(invalid)?;
                                    frame.results.project(capture, raw).map_err(invalid)?;
                                    true
                                } else {
                                    false
                                }
                            } else if let Some(row) = &dynamic {
                                apply
                                    .observe(
                                        slot,
                                        apply.invoke(
                                            self.program.receipt_base + slot,
                                            step.operation,
                                            self.key(step.key.expect("bound command")),
                                            Some(row),
                                        ),
                                    )
                                    .await?
                            } else {
                                apply.observe(slot, task(*i)).await?
                            }
                        }
                        Test::Nonempty(slot) => !bags[slot].is_empty(),
                        Test::Bound(expr) => {
                            expr.eval(frame.results.row(), &self.input)
                                .map_err(|reason| apply.invalid_binding(reason, invalid))?
                                == Value::Flag(true)
                        }
                        Test::Predicate(p) => {
                            p.test(&self.input, &[]).expect("total workflow predicate")
                        }
                        Test::Fork {
                            recovery: Some(policy),
                            branches,
                            width,
                            threshold,
                        } => {
                            policy
                                .run(branches, *width, *threshold, apply, task)
                                .await?
                        }
                        Test::Fork {
                            recovery: None,
                            branches,
                            width,
                            threshold,
                        } => {
                            if apply.immediate()
                                && branches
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

// One frozen query defines the schedule. Each child activation consumes
// only local state and its recorded observation. The ordinary compiler
// still owns typing and row scope.
pub(super) struct Partition<'a> {
    fetch: usize,
    empty: Option<(&'a str, bool)>,
    policy: &'a Iteration<usize>,
    action: &'a Prepared,
    done: (&'a str, bool),
}

impl Prepared {
    pub(super) fn partition(&self) -> Check<Partition<'_>> {
        let shape =
            "journal requires fetch, optional nonempty, partitioned parallel for and terminal exit";
        fn exit(node: &Node) -> Check<(&str, bool)> {
            match node {
                Node::Exit { outcome, failed } => Ok((outcome.as_str(), *failed)),
                _ => Err("journal requires a terminal exit".into()),
            }
        }
        let Node::Fetch(fetch, rest) = &self.entry else {
            return Err(shape.into());
        };
        let (body, empty) = match rest.as_ref() {
            Node::Decide(Test::Nonempty(slot), yes, no) if slot == fetch => {
                (yes.as_ref(), Some(exit(no)?))
            }
            other => (other, None),
        };
        let Node::ForEach {
            slot,
            policy: policy @ Iteration::Partitioned { .. },
            action,
            next,
        } = body
        else {
            return Err(shape.into());
        };
        if slot != fetch
            || (!matches!(action.entry, Node::Child { .. })
                && action.steps.iter().any(|s| s.key.is_none()))
        {
            return Err(
                "journal requires local row actions without additional database calls".into(),
            );
        }
        Ok(Partition {
            fetch: *fetch,
            empty,
            policy,
            action,
            done: exit(next)?,
        })
    }
}

/// Replay cursor over one immutable result. Only row positions and terminal
/// decisions are exposed to the journal. Schedules are always re-derived.
#[cfg(unix)]
pub(crate) struct Work<'a> {
    request: Request<'a>,
    pass: Partition<'a>,
    children: Vec<Request<'a>>,
    #[cfg(feature = "databases")]
    corrections: Vec<Request<'a>>,
    rows: Vec<Row>,
    batches: Vec<Vec<usize>>,
    pub(crate) completed: usize,
    pub(crate) terminal: Option<(&'a str, bool)>,
}

#[cfg(unix)]
impl<'a> Request<'a> {
    pub(crate) fn acquisition(&self) -> Check<(usize, &Row)> {
        let i = self.program.partition()?.fetch;
        Ok((
            self.program.steps[i].operation,
            self.payload(i).expect("linked query arguments"),
        ))
    }

    pub(crate) fn register(self, app: &'a Application, observation: &[Json]) -> Check<Work<'a>> {
        let pass = self.program.partition()?;
        let Action::Catalog(query) = &app.ops[self.program.steps[pass.fetch].operation].action
        else {
            unreachable!("linked fetch")
        };
        let rows = capture(query, observation.to_vec())?;
        let mut children = Vec::new();
        if let Node::Child { step, .. } = pass.action.entry {
            let Action::Workflow(child) = &app.ops[pass.action.steps[step].operation].action else {
                unreachable!("linked child")
            };
            // Bind and check every child, including later batches. Ownership
            // follows the child's actual entity keys, never just the selector.
            children.reserve(rows.len());
            for row in &rows {
                let mut input = self.input.clone();
                input.extend_from_slice(row);
                let bound = pass.action.bind_row(app, input)?;
                let args = bound.payload(step).expect("child input");
                if let Some(validation) = &child.validation {
                    validation.check_row(args)?;
                }
                children.push(child.bind_row(app, args.clone())?);
            }
            let Iteration::Partitioned { key, .. } = pass.policy else {
                unreachable!()
            };
            let mut owners = Owners::default();
            for (i, bound) in children.iter().enumerate() {
                for task in &child.steps {
                    let slot = task.key.expect("local child");
                    owners.claim(app, i, task, &bound.input[slot], |j| {
                        rows[i][*key] == rows[j][*key]
                    })?;
                }
            }
        } else {
            self.preflight_rows(app, pass.action, &rows, pass.policy)?;
        }
        #[cfg(feature = "databases")]
        let corrections = self
            .program
            .correction
            .as_ref()
            .map(|c| c.bind(app, &children))
            .transpose()?
            .unwrap_or_default();
        let batches = pass.policy.batches(&rows)?;
        let terminal = rows.is_empty().then_some(pass.empty.unwrap_or(pass.done));
        Ok(Work {
            #[cfg(feature = "databases")]
            corrections,
            request: self,
            children,
            pass,
            rows,
            batches,
            completed: 0,
            terminal,
        })
    }
}

// An activation stops at an authored wait or exit. Continuations are
// checked separately at link time, so this search only descends decisions.
impl Node {
    fn stop(&self, matches: &impl Fn(&Self) -> bool) -> Option<&Self> {
        match self {
            Self::Decide(_, yes, no) => yes.stop(matches).or_else(|| no.stop(matches)),
            _ => matches(self).then_some(self),
        }
    }
}

#[cfg(unix)]
impl<'a> Work<'a> {
    // Restore only the progress that cannot be derived from the frozen bag.
    // A child coordinator instead recomputes its last join from child replies.
    pub(crate) fn restore_inline(
        &mut self,
        completed: usize,
        exit: Option<(&str, bool)>,
    ) -> Check<()> {
        if !self.children.is_empty() || completed == 0 || completed > self.batches.len() {
            return Err("invalid inline checkpoint position".into());
        }
        self.completed = completed;
        self.terminal = match exit {
            None if completed < self.batches.len() => None,
            Some(value) if completed == self.batches.len() && value == self.pass.done => {
                Some(self.pass.done)
            }
            Some(value) => {
                let found = self.pass.action.entry.stop(&|node| {
                    matches!(node, Node::Exit { outcome, failed } if (outcome.as_str(), *failed) == value)
                });
                let Some(Node::Exit { outcome, failed }) = found else {
                    return Err("invalid inline checkpoint outcome".into());
                };
                Some((outcome.as_str(), *failed))
            }
            None => return Err("missing inline checkpoint outcome".into()),
        };
        Ok(())
    }

    // Never let a stored successor select an arbitrary continuation. Compare
    // bound deadlines, labels and contracts against the exact child program.
    pub(crate) fn admits_step(&self, position: usize, step: &ChildStep) -> bool {
        let child = &self.children[position];
        std::iter::once(&child.program.entry)
            .chain(child.program.blocks.values())
            .any(|block| {
                block
                    .stop(&|node| match (node, step) {
                        (Node::Exit { outcome, failed }, ChildStep::Returned(name, flag)) => {
                            outcome == name && failed == flag
                        }
                        (Node::Wait(wait), ChildStep::Waiting(saved)) => {
                            wait.bind(&child.input) == *saved
                        }
                        _ => false,
                    })
                    .is_some()
            })
    }

    pub(crate) fn next(&self) -> Option<&[usize]> {
        if self.terminal.is_some() {
            return None;
        }
        self.batches.get(self.completed).map(Vec::as_slice)
    }

    pub(crate) fn child_batch(&self, batch: usize) -> Option<&[usize]> {
        if self.children.is_empty() {
            return None;
        }
        self.batches.get(batch).map(Vec::as_slice)
    }

    pub(crate) fn dispatch(&self) -> Check<Option<Vec<ChildRequest>>> {
        let Node::Child { target, .. } = &self.pass.action.entry else {
            return Ok(None);
        };
        let batch = self.next().ok_or("instance already terminal")?;
        batch
            .iter()
            .map(|&position| {
                let bound = &self.children[position];
                let input = serde_json::to_value(bound.program.input.object(&bound.input))
                    .map_err(|e| e.to_string())?;
                Ok(ChildRequest {
                    position,
                    target: target.clone(),
                    input,
                })
            })
            .collect::<Check<_>>()
            .map(Some)
    }

    // The caller selects only unresolved positions from the active batch.
    // Reuse local worker permits and run the linked workflow interpreter.
    pub(crate) fn execute_children(
        &self,
        app: &Application,
        positions: &[usize],
        continuation: Option<&str>,
        apply: impl Fn(usize, &str, Option<&Row>) -> Check<bool> + Sync,
    ) -> Check<Vec<ChildStep>> {
        if continuation.is_some() && positions.len() != 1 {
            return Err("expected one resumed child".into());
        }
        let run = |&i: &usize| {
            let child = &self.children[i];
            let start = match continuation {
                Some(label) => child
                    .program
                    .blocks
                    .get(label)
                    .ok_or("unknown child continuation")?,
                None => &child.program.entry,
            };
            let stop = local_result(
                child.walk_from(
                    start,
                    &mut Frame::default(),
                    app,
                    &Local(&apply),
                    &|_, _| std::future::ready(Err("unexpected child read".to_owned())),
                    &std::convert::identity,
                ),
                std::convert::identity,
            )?;
            match stop {
                Stop::Finished(Some((outcome, failed))) => {
                    Ok(ChildStep::Returned(outcome.to_owned(), failed))
                }
                Stop::External(_) => Err("unexpected child effect".into()),
                Stop::Waiting(wait) => Ok(ChildStep::Waiting(wait.bind(&child.input))),
                Stop::Finished(None) => Err("child cannot advance a row".to_owned()),
            }
        };
        let mut results = Vec::with_capacity(positions.len());
        for chunk in positions.chunks(EXTRA_WORKERS + 1) {
            for result in scoped_batch(chunk, run) {
                results.push(result?);
            }
        }
        Ok(results)
    }

    pub(crate) fn join_children(&mut self, results: &[Option<ChildStep>]) -> Check<()> {
        let Node::Child {
            accepted, rejected, ..
        } = &self.pass.action.entry
        else {
            return Err("expected child loop".into());
        };
        if results.len() != self.next().ok_or("terminal parent")?.len() {
            return Err("incorrect child count".into());
        }
        let mut refused = false;
        for result in results {
            let Some(ChildStep::Returned(outcome, failed)) = result else {
                // Pending and waiting children both retain their admission.
                return Ok(());
            };
            refused |= *failed || outcome != accepted;
        }
        // Lean's require-child handles a failure through the same authored
        // else return as a declined outcome. Preserve the failure on the
        // individual reply, never turn that parent return into a failure.
        self.finish_batch(refused.then_some((rejected, false)));
        Ok(())
    }

    fn finish_batch(&mut self, exit: Option<(&'a str, bool)>) {
        self.completed += 1;
        self.terminal =
            exit.or_else(|| (self.completed == self.batches.len()).then_some(self.pass.done));
    }

    // Each batch uses the same worker budget, rejection priority and
    // sequential row interpreter as an ephemeral iteration. No adapter
    // can acquire new input when folding committed events.
    pub(crate) async fn advance(
        &mut self,
        app: &Application,
        apply: impl Fn(usize, &str, Option<&Row>) -> Check<bool> + Sync,
    ) -> Check<()> {
        let batch = self.next().ok_or("instance already terminal")?;
        let action = self.pass.action;
        let run = |&i: &usize| {
            let mut input = self.request.input.clone();
            input.extend_from_slice(&self.rows[i]);
            let apply = &apply;
            async move {
                let bound = action.bind_row(app, input)?;
                bound
                    .walk(
                        app,
                        &Local(apply),
                        &|_, _| std::future::ready(Err("unexpected journal read".to_owned())),
                        &std::convert::identity,
                    )
                    .await
            }
        };
        let exit = parallel_rows([batch], run, true, std::convert::identity).await?;
        self.finish_batch(exit);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::{EXTRA_WORKERS, Ownership, keyed_batches, parallel, parallel_rows};
    use std::sync::{Mutex, mpsc};
    use std::time::Duration;

    #[test]
    fn keyed_batches_match_a_stable_scan_of_pending_rows() {
        // Direct model of skipping saturated keys. Include duplicates,
        // case distinctions, empty input and widths larger than the key set.
        for n in 0..=7 {
            for pattern in 0..3usize.pow(n) {
                let keys: Vec<_> = (0..n)
                    .map(|i| ["x", "X", "Y"][pattern / 3usize.pow(i) % 3])
                    .collect();
                for limit in 1..=4usize {
                    let mut pending: Vec<_> = (0..keys.len()).collect();
                    let mut expected = Vec::new();
                    while !pending.is_empty() {
                        let mut batch = Vec::new();
                        pending.retain(|&i| {
                            if batch.len() == limit || batch.iter().any(|&j| keys[i] == keys[j]) {
                                true
                            } else {
                                batch.push(i);
                                false
                            }
                        });
                        expected.push(batch);
                    }
                    let width = (limit as u32).try_into().unwrap();
                    assert_eq!(
                        keyed_batches(keys.iter().copied(), width).unwrap(),
                        expected
                    );
                }
            }
        }
        for blank in ["", " \t", "\x0b", "\x0c"] {
            assert!(keyed_batches(["x", blank], 2u32.try_into().unwrap()).is_err());
        }
    }

    #[test]
    fn revisiting_the_first_key_cannot_write_after_a_shared_read() {
        let first = Ownership::Exclusive {
            first: 0,
            writes: false,
        };
        let reads = first.claim(1, false, |i| i == 1).unwrap();
        assert!(matches!(reads.claim(2, true, |i| i == 0), Err(1)));
    }

    #[test]
    fn pending_local_task_is_a_delivery_error() {
        let work = std::future::pending::<Result<(), String>>();
        assert_eq!(
            super::local_result(work, std::convert::identity),
            Err("local workflow unexpectedly suspended".into())
        );
    }

    #[tokio::test]
    async fn concurrent_rows_drain_and_choose_by_position() {
        let (send, recv) = mpsc::channel();
        let recv = Mutex::new(recv);
        let result = parallel_rows(
            [0, 1, 2].chunks(2),
            |&i| {
                // Force the second worker to be running before the first can exit.
                std::future::ready(match i {
                    0 => recv
                        .lock()
                        .unwrap()
                        .recv_timeout(Duration::from_secs(5))
                        .map(|_| Some(i)),
                    1 => {
                        send.send(()).unwrap();
                        Ok(Some(i))
                    }
                    _ => panic!("later batch started after rejection"),
                })
            },
            true,
            |_| std::sync::mpsc::RecvTimeoutError::Disconnected,
        )
        .await;
        assert_eq!(result, Ok(Some(0)));
    }

    #[tokio::test]
    async fn adapter_fault_outranks_rejection_even_beyond_the_worker_budget() {
        let width = EXTRA_WORKERS + 3;
        let rows: Vec<_> = (0..=width).collect();
        let observed = Mutex::new(Vec::new());
        let result = parallel_rows(
            rows.chunks(width),
            |&i| {
                observed.lock().unwrap().push(i);
                std::future::ready(if i == 0 {
                    Ok(Some(i))
                } else if i >= width - 2 {
                    Err(i)
                } else {
                    Ok(None)
                })
            },
            false,
            |_| usize::MAX,
        )
        .await;
        assert_eq!(result, Err(width - 2));
        let mut seen = observed.into_inner().unwrap();
        seen.sort();
        assert_eq!(seen, rows[..width]);
    }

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
    fn saga_registration_requires_a_command_and_an_explicit_abort() {
        use super::{Compiler, Flow, Target, Task};
        let target = || Target {
            id: "test/step".into(),
            revision: 1,
        };
        let command = || Task::InvokeTransition(target(), "id".into(), Default::default());
        let read = || Task::EvaluateRelation(target(), "id".into(), None);
        let decline = || Flow::Fail("declined".into());
        let perform = |task, yes, no| Flow::Perform(task, Box::new(yes), Box::new(no));
        let valid = perform(command(), Flow::Advance, decline());
        assert!(Compiler::participant(&perform(read(), decline(), valid)));
        assert!(!Compiler::participant(&perform(
            read(),
            Flow::Advance,
            decline()
        )));
        assert!(!Compiler::participant(&perform(
            command(),
            Flow::Advance,
            Flow::Return("declined".into())
        )));
        assert!(!Compiler::participant(&perform(
            command(),
            Flow::Return("done".into()),
            decline()
        )));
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
