//! Serial external calls. Only a successful request introduces a receipt.
//! Only a checked recurrence can revisit a continuation.
use super::*;
use crate::plan::application::check_target;
use crate::plan::codec::process::ExchangePort;
use crate::plan::codec::process::{AwaitSource, Continuation, Outcome};
#[cfg(all(feature = "databases", unix))]
use crate::plan::journal::{Action as Observation, Pending, WaitObservation};

pub(crate) const MAX_BLOCKS: usize = 64;

impl Prepared {
    // Traverse each admitted block once, without following continuation
    // labels. Both handler discovery and receiver binding need every arm.
    fn external_sites(&self) -> impl Iterator<Item = (Option<&str>, &External)> {
        let mut nodes = vec![(None, &self.entry)];
        nodes.extend(
            self.blocks
                .iter()
                .map(|(name, node)| (Some(name.as_str()), node)),
        );
        std::iter::from_fn(move || {
            while let Some((label, node)) = nodes.pop() {
                match node {
                    Node::Decide(_, yes, no) => {
                        nodes.extend([(label, yes.as_ref()), (label, no.as_ref())])
                    }
                    Node::External(effect) => return Some((label, effect.as_ref())),
                    _ => (),
                }
            }
            None
        })
    }

    #[cfg(feature = "databases")]
    pub(crate) fn has_event_scope(&self) -> bool {
        self.external_sites()
            .any(|(_, node)| matches!(node, External::Scope(_)))
    }

    #[cfg(feature = "databases")]
    pub(crate) fn exchanges(
        &self,
    ) -> impl Iterator<Item = (Option<&str>, &ExchangePort, Option<(&ExchangePort, &str)>)> {
        self.external_sites()
            .filter_map(|(label, node)| match node {
                External::Protocol {
                    port, reply, next, ..
                } => Some((
                    label,
                    port,
                    reply.as_ref().map(|r| (&r.port, next.as_str())),
                )),
                _ => None,
            })
    }

    #[cfg(feature = "databases")]
    pub(in crate::plan) fn check_receiver(&self, id: &Target, shape: &Shape) -> Check<()> {
        let mut notice = false;
        let mut typed = false;
        let mut check = |plan: &selection::Plan| -> Check<()> {
            for layout in plan.signal_layouts(id) {
                if layout != shape {
                    return Err("participant.incompatibleWait".into());
                }
                typed = true;
            }
            Ok(())
        };
        for (_, node) in self.external_sites() {
            match node {
                External::Wait {
                    plan: Wait::Signal { contract, .. },
                    ..
                } if contract == id => notice = true,
                External::Match(plan) => check(plan)?,
                External::Scope(scope) => {
                    for plan in scope.matches.values() {
                        check(plan)?;
                    }
                }
                _ => {}
            }
        }
        if notice == typed {
            return Err("participant.incompatibleWait".into());
        }
        Ok(())
    }

    /// The handler generator consumes the linked calls, including guarded branches.
    pub(in crate::plan) fn external_contracts(&self) -> Vec<crate::plan::effects::Call<'_>> {
        let mut calls = Vec::new();
        if let Some(finalizer) = &self.finalizer {
            calls.push(finalizer.signature());
        }
        for (_, effect) in self.external_sites() {
            match effect {
                External::Request {
                    contract,
                    schema,
                    yes,
                    ..
                } => calls.push((contract, Some((schema, &self.input, yes.reply.as_ref())))),
                External::Publish { contract, .. } => calls.push((contract, None)),
                External::Transfer(_)
                | External::Exchange(_)
                | External::Compensation(_)
                | External::Group(_)
                | External::Invoke(_)
                | External::Complete(_)
                | External::Protocol { .. }
                | External::Send { .. }
                | External::Reply(_)
                | External::Scope(_)
                | External::Match(_)
                | External::Wait { .. }
                | External::Repeat(_)
                | External::Partitions(_) => (),
            }
        }
        calls
    }
}

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) struct Turn {
    pub(super) port: ExchangePort,
    pub(super) projection: Projection,
    pub(super) missed: String,
}

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) enum External {
    // A local continuation consumes no suspension or journal slot.
    Transfer(String),
    Exchange(Box<exchange::Plan>),
    Match(selection::Plan),
    Scope(Box<event_scope::Plan>),
    Reply(inbound::Reply),
    Protocol {
        port: ExchangePort,
        fields: Vec<Operand>,
        reply: Option<Box<Turn>>,
        next: String,
    },
    Send {
        contract: Target,
        address: usize,
        payload: String,
        next: String,
    },
    Complete(Box<completion::Completion>),
    Invoke(Box<invocation::Plan>),
    Group(Box<groups::Plan>),
    Compensation(Box<groups::ScopePlan>),
    Partitions(Box<partitions::Plan>),
    Repeat(Box<recurrence::Plan>),
    Wait {
        plan: Wait<usize>,
        guard: Option<usize>,
    },
    Request {
        contract: Target,
        settled: String,
        schema: Target,
        scope: String,
        yes: Box<Outcome>,
        no: Box<Outcome>,
    },
    Publish {
        contract: Target,
        receipt: String,
        next: Continuation,
    },
}

impl External {
    // Serial guards may read only a direct flag in the immutable admitted input.
    // Reuse child wait validation for deadlines, priority and duplicate policy.
    pub(super) fn wait(input: &Shape, flow: Flow) -> Check<Self> {
        match flow {
            Flow::SendSignal {
                contract,
                target,
                payload,
                next,
            } => {
                check_target(&contract)?;
                let [field] = target.fields.as_slice() else {
                    return Err("expected direct registration field".into());
                };
                if target.binding != "input" || !payload.fields.is_empty() || next.output.is_some()
                {
                    return Err("expected registration and whole bound signal record".into());
                }
                let (address, kind) = input.resolve(field)?;
                expect(kind, Kind::Text)?;
                Ok(Self::Send {
                    contract,
                    address,
                    payload: payload.binding,
                    next: next.target,
                })
            }
            Flow::Timer { due_at, next } => Ok(Self::Wait {
                plan: Wait::timer(input, due_at, next)?,
                guard: None,
            }),
            Flow::AwaitMatch {
                mut clauses,
                policy,
            } => {
                if !clauses
                    .iter()
                    .any(|c| matches!(c.source, AwaitSource::Interaction { .. }))
                {
                    return Ok(Self::Match(selection::Plan::prepare(
                        input, clauses, policy,
                    )?));
                }
                if policy.retention_ms > 86_400_000 {
                    return Err("signal retention exceeds one day".into());
                }
                let guard = match clauses.first_mut().map(|c| &mut c.source) {
                    Some(AwaitSource::Interaction { guard, .. }) => guard.take(),
                    _ => None,
                };
                let guard = if let Some(path) = guard {
                    let [name] = path.fields.as_slice() else {
                        return Err("expected direct signal guard".into());
                    };
                    if path.binding != "input" {
                        return Err("signal guard must reference input".into());
                    }
                    let (slot, kind) = input.resolve(name)?;
                    expect(kind, Kind::Flag)?;
                    Some(slot)
                } else {
                    None
                };
                Ok(Self::Wait {
                    plan: Wait::signal(input, clauses, policy)?,
                    guard,
                })
            }
            _ => Err("expected serial wait".into()),
        }
    }
    pub(super) fn compile(flow: Flow) -> Check<Self> {
        match flow {
            Flow::Request {
                contract,
                payload,
                settled: Some(binding),
                compensation: Some(site),
                outcomes,
            } => {
                check_target(&contract)?;
                check_target(&binding.schema)?;
                let [yes, no]: [Outcome; 2] = outcomes
                    .try_into()
                    .map_err(|_| "expected acceptance and refusal")?;
                if payload.binding != "input"
                    || !payload.fields.is_empty()
                    || !valid_id(&binding.name)
                    || binding.name == "input"
                    || site.scope.trim().is_empty()
                    || site.corrects.is_some()
                    || site.nested_scope.is_some()
                    || yes.case_id == no.case_id
                    || no.reply.is_some()
                    || no.next.output.is_some()
                    || yes
                        .next
                        .output
                        .as_ref()
                        .is_some_and(|b| b.schema != contract)
                    || [&yes, &no]
                        .iter()
                        .any(|o| o.case_id.trim().is_empty() || o.on_cancellation.is_some())
                {
                    return Err("unsupported durable request contract".into());
                }
                Ok(Self::Request {
                    contract,
                    settled: binding.name,
                    schema: binding.schema,
                    scope: site.scope,
                    yes: Box::new(yes),
                    no: Box::new(no),
                })
            }
            Flow::Reply {
                contract,
                obligation,
                payload,
                next,
            } if payload.fields.is_empty() && next.output.is_none() => {
                check_target(&contract)?;
                Ok(Self::Reply(inbound::Reply {
                    contract,
                    ticket: obligation,
                    payload: payload.binding,
                    next: next.target,
                }))
            }
            Flow::EmitEvent {
                contract,
                payload,
                next,
            } if payload.fields.is_empty() && next.output.is_none() => {
                check_target(&contract)?;
                Ok(Self::Publish {
                    contract,
                    receipt: payload.binding,
                    next,
                })
            }
            _ => Err("expected a scoped request or receipt publication".into()),
        }
    }
}

pub(super) fn validate(
    entry: &Node,
    blocks: &BTreeMap<String, Node>,
    durable: bool,
    mut independent_work: bool,
    steps: &[Step],
    input: &Shape,
) -> Check<()> {
    if blocks.len() > MAX_BLOCKS {
        return Err("serial continuation budget exceeded".into());
    }
    if durable
        && let Node::External(effect) = entry
        && let External::Repeat(plan) = effect.as_ref()
    {
        return plan.validate(blocks, steps, input);
    }
    let mut catalog = inbound::Catalog::default();
    let mut seen = BTreeSet::new();
    let mut exchanges = Vec::new();
    let mut base = steps.len();
    let mut stack = vec![(entry, Environment::default())];
    while let Some((node, mut available)) = stack.pop() {
        independent_work |= matches!(node, Node::Decide(Test::Fork { .. }, ..))
            || matches!(node,Node::External(e) if matches!(e.as_ref(), External::Scope(_) | External::Partitions(_) | External::Compensation(_) | External::Group(_) | External::Invoke(_)));
        if !available.obligations.is_empty() {
            match node {
                Node::Exit { .. } => return Err("exit with undischarged reply obligation".into()),
                Node::Decide(Test::Fork { .. }, ..) => {
                    return Err("cannot fork a reply obligation".into());
                }
                Node::External(e)
                    if !matches!(
                        e.as_ref(),
                        External::Match(_)
                            | External::Wait { .. }
                            | External::Transfer(_)
                            | External::Reply(_)
                    ) =>
                {
                    return Err("external work with outstanding obligation".into());
                }
                _ => (),
            }
        }
        match node {
            Node::Exit { .. } => (),
            Node::Decide(
                Test::Predicate(_)
                | Test::Fork {
                    recovery: Some(_), ..
                },
                yes,
                no,
            ) => {
                stack.push((yes, available.clone()));
                stack.push((no, available));
            }
            Node::Decide(Test::Bound(expr), yes, no) if durable && !blocks.is_empty() => {
                expr.link(&available, input, Kind::Flag)?;
                stack.push((yes, available.clone()));
                stack.push((no, available));
            }
            Node::Decide(Test::Task(slot), yes, no) => {
                stack.push((no, available.clone()));
                available.success(&steps[*slot], input)?;
                stack.push((yes, available));
            }
            Node::External(effect) if durable => {
                let mut follow = |label: &str, env| -> Check<()> {
                    if !seen.insert(label.to_owned()) {
                        return Err("cyclic or shared effect continuation".into());
                    }
                    stack.push((blocks.get(label).ok_or("missing effect continuation")?, env));
                    Ok(())
                };
                match effect.as_ref() {
                    External::Transfer(target) => follow(target, available)?,
                    External::Complete(plan) => plan.link(input, &available)?,
                    External::Compensation(plan) => {
                        base = plan.link(input, &available, base, follow)?;
                    }
                    External::Group(plan) => {
                        plan.link(input, &available, base, follow)?;
                        base += plan.width();
                    }
                    External::Invoke(plan) => {
                        plan.link(input, &available, base, follow)?;
                        base += 1;
                    }
                    External::Partitions(plan) => {
                        base = plan.link(&available, base)?;
                        follow(&plan.completed, available.clone())?;
                        follow(&plan.failed, available)?;
                    }
                    External::Repeat(_) => {
                        return Err("recurrence must own the serial entry".into());
                    }
                    External::Exchange(plan) => {
                        exchanges.push(plan);
                        plan.link(&available, input, &mut catalog, follow)?
                    }
                    External::Scope(plan) => {
                        plan.link(input, &mut catalog)?;
                        follow(&plan.next, available)?;
                    }
                    External::Match(plan) => plan.link(input, &available, &mut catalog, follow)?,
                    External::Protocol {
                        port,
                        fields,
                        next,
                        reply,
                    } => {
                        for arg in fields {
                            arg.expr.link(&available, input, arg.kind.clone())?;
                        }
                        check_target(&port.target)?;
                        if let Some(turn) = reply {
                            check_target(&turn.port.target)?;
                            available.bind(
                                &turn.projection.name,
                                &turn.projection.kind,
                                None,
                                (),
                            )?;
                        } else if !matches!(
                            blocks.get(next),
                            Some(Node::Exit { failed: false, .. })
                        ) {
                            return Err("participant.expectedReturn".into());
                        }
                        follow(next, available)?;
                    }
                    External::Send { payload, next, .. } => {
                        let (Kind::Object(shape), _, _) = available.resolve(payload)? else {
                            return Err("expected bound signal record".into());
                        };
                        shape.validate_reply(1)?;
                        follow(next, available)?;
                    }
                    External::Reply(reply) => {
                        reply.discharge(&mut available)?;
                        follow(&reply.next, available)?;
                    }
                    External::Wait { plan, .. } => match plan {
                        Wait::Timer { next, .. } => follow(next, available)?,
                        Wait::Signal {
                            received, expired, ..
                        } => {
                            if !matches!(blocks.get(expired), Some(Node::Exit { failed: true, .. }))
                            {
                                return Err("signal requires a timeout failure exit".into());
                            }
                            follow(received, available.clone())?;
                            follow(expired, available)?;
                        }
                        Wait::Checkpoint { .. } => {
                            return Err("unsupported serial checkpoint".into());
                        }
                    },
                    External::Request {
                        settled,
                        schema,
                        yes,
                        no,
                        ..
                    } => {
                        if !matches!(
                            blocks.get(&no.next.target),
                            Some(Node::Exit { failed: true, .. })
                        ) {
                            return Err("request requires an explicit refusal exit".into());
                        }
                        follow(&no.next.target, available.clone())?;
                        available.accept(yes, settled, schema)?;
                        follow(&yes.next.target, available)?;
                    }
                    External::Publish { receipt, next, .. } => {
                        available.receipt(receipt)?;
                        follow(&next.target, available)?;
                    }
                }
            }
            _ => return Err("effects require a finite serial durable workflow".into()),
        }
    }
    if seen.len() != blocks.len() {
        return Err("unreachable effect continuation".into());
    }
    if independent_work && exchanges.iter().any(|p| p.reconcilable()) {
        return Err(
            "receipt cancellation requires a serial process without children, forks or finalizers"
                .into(),
        );
    }
    for plan in exchanges {
        plan.check_cleanup(blocks)?;
    }
    Ok(())
}

#[cfg(all(feature = "databases", unix))]
impl Prepared {
    pub(crate) fn suspends(&self) -> bool {
        !self.blocks.is_empty() || self.finalizer.is_some()
    }
}

#[cfg(all(feature = "databases", unix))]
impl<'a> Request<'a> {
    // Check all branches before a first mutation. Retries of an existing
    // admission never re-evaluate these time-relative limits.
    pub(crate) fn last_deadline(&self) -> Check<Option<i64>> {
        if !self.program.suspends() {
            return Ok(None);
        }
        let mut nodes = vec![(&self.program.entry, 1)];
        let mut latest = None;
        while let Some((node, earliest)) = nodes.pop() {
            let mut follow = |label: &str, lower| nodes.push((&self.program.blocks[label], lower));
            match node {
                Node::Decide(_, yes, no) => {
                    nodes.extend([(yes.as_ref(), earliest), (no.as_ref(), earliest)])
                }
                Node::External(effect) => match effect.as_ref() {
                    External::Complete(_) => (),
                    External::Transfer(target) => follow(target, earliest),
                    External::Compensation(plan) => {
                        for label in &plan.targets {
                            follow(label, earliest);
                        }
                    }
                    External::Group(plan) => {
                        for label in plan.targets() {
                            follow(label, earliest);
                        }
                    }
                    External::Invoke(plan) => {
                        for label in plan.targets() {
                            follow(label, earliest);
                        }
                    }
                    External::Exchange(plan) => {
                        for label in plan.targets() {
                            follow(label, earliest);
                        }
                    }
                    External::Protocol { next, .. } | External::Send { next, .. } => {
                        follow(next, earliest)
                    }
                    External::Reply(reply) => follow(&reply.next, earliest),
                    External::Partitions(plan) => {
                        follow(&plan.completed, earliest);
                        follow(&plan.failed, earliest);
                    }
                    External::Repeat(_) => (),
                    External::Request { yes, .. } => follow(&yes.next.target, earliest),
                    External::Publish { next, .. } => follow(&next.target, earliest),
                    External::Scope(plan) => {
                        let bound = plan.freeze(&self.program.input, &self.input)?;
                        if let Some(at) = bound.latest() {
                            latest = Some(at.max(latest.unwrap_or(at)));
                        }
                        follow(&plan.next, earliest);
                    }
                    External::Match(plan) => {
                        let due = plan.deadlines(&self.input, earliest, follow)?;
                        latest = Some(due.max(latest.unwrap_or(due)));
                    }
                    External::Wait { plan, .. } => {
                        // A timer establishes a lower bound on later waits. A
                        // signal may arrive early, so its deadline does not.
                        let due = match plan.bind(&self.input) {
                            Wait::Timer { due_at, next } => {
                                follow(&next, due_at);
                                due_at
                            }
                            Wait::Signal {
                                due_at, received, ..
                            } => {
                                follow(&received, earliest);
                                due_at
                            }
                            Wait::Checkpoint { .. } => unreachable!(),
                        };
                        if due < earliest {
                            return Err(
                                "deadline must be positive and cannot precede a prior timer".into(),
                            );
                        }
                        latest = Some(due.max(latest.unwrap_or(due)));
                    }
                },
                _ => (),
            }
        }
        Ok(latest)
    }

    /// Replay the same task observations on each activation. Stop before any
    /// unobserved external call and give the storage adapter its exact envelope.
    pub(crate) async fn resume_serial<E: Send, F: Future<Output = Result<Vec<Json>, E>> + Send>(
        &self,
        app: &Application,
        apply: &impl StepExecutor<E>,
        read: &(impl Fn(usize, Row) -> F + Sync),
        invalid: &(impl Fn(String) -> E + Sync),
        mut journal: Serial<'_>,
    ) -> Result<Activation<'a>, E> {
        let block_name = |node: &Node| {
            self.program
                .blocks
                .iter()
                .find(|(_, block)| std::ptr::eq(*block, node))
                .map_or("entry", |(label, _)| label.as_str())
        };
        let mut node = &self.program.entry;
        let mut previous = None;
        let mut cursor = recurrence::Cursor::default();
        let mut frame = Frame::default();
        // A stateful recurrence can enter once without spending a repeat.
        for index in 0..=MAX_BLOCKS + 1 {
            let effect = match self
                .walk_from(node, &mut frame, app, apply, read, invalid)
                .await?
            {
                Stop::Finished(Some(exit))
                    if journal.saved.is_empty() && frame.results.obligations.is_empty() =>
                {
                    let label = block_name(node);
                    return Ok(Activation::Finished(SerialExit::Token(
                        exit.0, exit.1, label,
                    )));
                }
                Stop::External(effect) => effect,
                _ => return Err(invalid("unexpected serial exit or trailing effect".into())),
            };
            let key = format!("{}:{}:serial:{index}", app.revision, journal.instance);
            let work = match effect {
                External::Transfer(_) => unreachable!("local transfer handled by walk"),
                External::Complete(plan) => {
                    if !journal.saved.is_empty() || !frame.results.obligations.is_empty() {
                        return Err(invalid(
                            "unexpected history or obligation at child completion".into(),
                        ));
                    }
                    // A deterministic evaluation or size failure is terminal.
                    // Divergent history above remains a recovery error.
                    let payload = plan.evaluate(&self.input, &frame.results);
                    return Ok(Activation::Finished(SerialExit::Record(
                        &plan.response.outcome,
                        payload,
                    )));
                }
                External::Compensation(plan) => {
                    let levels = plan
                        .rounds(app, &self.input, &frame.results)
                        .map_err(invalid)?;
                    if (journal.position)() >= journal.recorded {
                        if !journal.saved.is_empty() {
                            return Err(invalid("trailing compensation history".into()));
                        }
                        return Ok(Activation::Compensation(levels));
                    }
                    let record = (journal.child)(levels[0].jobs[0].slot).map_err(invalid)?;
                    let target = plan.resume(&levels, &record).map_err(invalid)?;
                    node = &self.program.blocks[target];
                    continue;
                }
                External::Group(_) | External::Invoke(_) => {
                    let round = match effect {
                        External::Group(plan) => plan.job(app, &self.input, &frame.results),
                        External::Invoke(plan) => plan.job(app, &self.input, &frame.results),
                        _ => unreachable!(),
                    }
                    .map_err(invalid)?;
                    if (journal.position)() >= journal.recorded {
                        if !journal.saved.is_empty() {
                            return Err(invalid("trailing invocation history".into()));
                        }
                        return Ok(Activation::Children(Box::new(round)));
                    }
                    let record = (journal.child)(round.jobs[0].slot).map_err(invalid)?;
                    let target = match effect {
                        External::Group(plan) => {
                            plan.resume(&round, &record, &self.input, &mut frame.results)
                        }
                        External::Invoke(plan) => plan.resume(&round, &record, &mut frame.results),
                        _ => unreachable!(),
                    }
                    .map_err(invalid)?;
                    node = &self.program.blocks[target];
                    continue;
                }
                External::Partitions(plan) => {
                    match plan
                        .run(app, frame.results.row(), apply, invalid, &journal)
                        .await?
                    {
                        partitions::Next::Yield => return Ok(Activation::Yield),
                        partitions::Next::Children(round) => {
                            return Ok(Activation::Children(round));
                        }
                        partitions::Next::Continue(target) => node = &self.program.blocks[target],
                    }
                    continue;
                }
                External::Repeat(plan) => {
                    use recurrence::Decision;
                    let target = match cursor
                        .decide(plan, &self.input, &frame)
                        .map_err(|reason| apply.invalid_binding(reason, invalid))?
                    {
                        Decision::Start(label) => label,
                        Decision::Exit(label) => {
                            if !journal.saved.is_empty() {
                                return Err(invalid("trailing recurrence history".into()));
                            }
                            let Node::Exit { outcome, failed } = &self.program.blocks[label] else {
                                return Err(invalid("missing recurrence exit".into()));
                            };
                            return Ok(Activation::Finished(SerialExit::Token(
                                outcome, *failed, label,
                            )));
                        }
                        Decision::Cut(label, checkpoint) => {
                            let Some(((prefix, Saved::Repeat(saved)), rest)) =
                                journal.saved.split_first()
                            else {
                                if !journal.saved.is_empty() {
                                    return Err(invalid("expected recurrence history".into()));
                                }
                                return Ok(Activation::Repeat(checkpoint));
                            };
                            if *prefix != (journal.position)() || *saved != checkpoint {
                                return Err(invalid("divergent recurrence history".into()));
                            }
                            journal.saved = rest;
                            // The next body execution owns a disjoint receipt range.
                            frame.base += self.program.steps.len();
                            label
                        }
                    };
                    cursor
                        .enter(plan, &self.program.steps, &mut frame)
                        .map_err(invalid)?;
                    node = &self.program.blocks[target];
                    continue;
                }
                External::Protocol {
                    port,
                    fields,
                    next,
                    reply,
                } => {
                    let row = fields
                        .iter()
                        .map(|arg| arg.expr.eval(frame.results.row(), &self.input))
                        .collect::<Check<Row>>()
                        .map_err(invalid)?;
                    let payload = inbound::record(&port.fields, &row).map_err(invalid)?;
                    if let Some(turn) = reply {
                        let Some(((prefix, Saved::Turn { sent, response }), rest)) =
                            journal.saved.split_first()
                        else {
                            if !journal.saved.is_empty() {
                                return Err(invalid("expected protocol turn".into()));
                            }
                            return Ok(Activation::Protocol(ProtocolSend {
                                contract: port.target.clone(),
                                payload,
                                expected: Some(turn.port.target.clone()),
                            }));
                        };
                        if *prefix != (journal.position)()
                            || !sent.is_turn(port, &payload, &turn.port.target)
                        {
                            return Err(invalid("divergent protocol turn".into()));
                        }
                        journal.saved = rest;
                        let Some(answer) = response else {
                            if !journal.saved.is_empty() {
                                return Err(invalid("trailing protocol history".into()));
                            }
                            return Ok(Activation::Finished(SerialExit::Token(
                                &turn.missed,
                                false,
                                block_name(node),
                            )));
                        };
                        let message = sent.answer(answer).map_err(invalid)?;
                        if message.sender != turn.port.sender {
                            return Err(invalid("participant.wrongReply".into()));
                        }
                        frame
                            .results
                            .project(&turn.projection, message.payload.clone())
                            .map_err(invalid)?;
                    } else {
                        let Some(((prefix, Saved::Protocol(contract, prior)), rest)) =
                            journal.saved.split_first()
                        else {
                            if !journal.saved.is_empty() {
                                return Err(invalid("expected protocol send".into()));
                            }
                            return Ok(Activation::Protocol(ProtocolSend {
                                contract: port.target.clone(),
                                payload,
                                expected: None,
                            }));
                        };
                        if *prefix != (journal.position)()
                            || contract != &port.target
                            || prior != &payload
                        {
                            return Err(invalid("divergent protocol history".into()));
                        }
                        journal.saved = rest;
                    }
                    node = &self.program.blocks[next];
                    continue;
                }
                External::Send {
                    contract,
                    address,
                    payload,
                    next,
                } => {
                    let Value::Text(registration) = &self.input[*address] else {
                        unreachable!()
                    };
                    let (Kind::Object(shape), _, Value::Object(row)) =
                        frame.results.resolve(payload).map_err(invalid)?
                    else {
                        return Err(invalid("missing signal record".into()));
                    };
                    let payload = inbound::record(shape, row).map_err(invalid)?;
                    let signal = OutboundMessage::signal(
                        registration.clone(),
                        contract.clone(),
                        *shape.clone(),
                        payload,
                    );
                    let Some(((prefix, Saved::Send(prior)), rest)) = journal.saved.split_first()
                    else {
                        if !journal.saved.is_empty() {
                            return Err(invalid("expected signal handoff".into()));
                        }
                        return Ok(Activation::Send(Box::new(signal)));
                    };
                    if *prefix != (journal.position)() || **prior != signal {
                        return Err(invalid("divergent signal history".into()));
                    }
                    journal.saved = rest;
                    node = &self.program.blocks[next];
                    continue;
                }
                External::Exchange(plan) => {
                    let request = plan
                        .issue(&self.input, &frame.results)
                        .map_err(|reason| apply.invalid_binding(reason, invalid))?;
                    let Some((
                        (prefix, Saved::Exchange(prior, issued, ms, resolution, switch)),
                        rest,
                    )) = journal.saved.split_first()
                    else {
                        if !journal.saved.is_empty() {
                            return Err(invalid("expected typed request".into()));
                        }
                        return Ok(Activation::Exchange(Box::new(request), plan.within_ms));
                    };
                    if *prefix != (journal.position)()
                        || **prior != request
                        || *ms != plan.within_ms
                    {
                        return Err(invalid("divergent request history".into()));
                    }
                    let (label, at) = plan
                        .resume(
                            &request,
                            resolution,
                            *issued,
                            previous,
                            *switch,
                            &mut frame.results,
                        )
                        .map_err(invalid)?;
                    if *switch && resolution["timeout"] == true {
                        if !rest.is_empty() {
                            return Err(invalid("history beyond unresolved cancellation".into()));
                        }
                        return Ok(Activation::Unresolved);
                    }
                    previous = Some(at);
                    journal.saved = rest;
                    node = &self.program.blocks[label];
                    continue;
                }
                External::Reply(reply) => {
                    let envelope = reply.emit(&mut frame.results).map_err(invalid)?;
                    let Some(((prefix, Saved::Reply(prior)), rest)) = journal.saved.split_first()
                    else {
                        if !journal.saved.is_empty() {
                            return Err(invalid("expected issued reply".into()));
                        }
                        return Ok(Activation::Reply(envelope));
                    };
                    if *prefix != (journal.position)() || *prior != envelope {
                        return Err(invalid("divergent reply history".into()));
                    }
                    journal.saved = rest;
                    node = &self.program.blocks[&reply.next];
                    continue;
                }
                External::Scope(plan) => {
                    let bound = plan
                        .freeze(&self.program.input, &self.input)
                        .map_err(invalid)?;
                    let Some(((prefix, Saved::Scope(prior, history)), rest)) =
                        journal.saved.split_first()
                    else {
                        if !journal.saved.is_empty() {
                            return Err(invalid("expected scope journal".into()));
                        }
                        return Ok(Activation::Scope(bound));
                    };
                    if *prefix != (journal.position)() || &bound != prior {
                        return Err(invalid("divergent scope definition".into()));
                    }
                    previous = Some(bound.replay(history, previous).map_err(invalid)?);
                    journal.saved = rest;
                    node = &self.program.blocks[&plan.next];
                    continue;
                }
                External::Match(plan) => {
                    let bound = plan
                        .freeze(&self.program.input, &self.input, &frame.results)
                        .map_err(|reason| apply.invalid_binding(reason, invalid))?;
                    let Some(((prefix, Saved::Match(prior, registration, snapshot)), rest)) =
                        journal.saved.split_first()
                    else {
                        if !journal.saved.is_empty() {
                            return Err(invalid("expected match history".into()));
                        }
                        return Ok(Activation::Match(bound));
                    };
                    if *prefix != (journal.position)() || bound != *prior {
                        return Err(invalid("divergent await registration".into()));
                    }
                    let (label, at) = bound
                        .resume(snapshot, registration, previous, &mut frame.results)
                        .map_err(invalid)?;
                    previous = Some(at);
                    journal.saved = rest;
                    node = &self.program.blocks[label];
                    continue;
                }
                External::Wait { plan, guard } => {
                    let bound = plan.bind(&self.input);
                    let enabled = guard.is_none_or(|i| matches!(self.input[i], Value::Flag(true)));
                    let Some(((prefix, Saved::Wait(prior, allowed, observation)), rest)) =
                        journal.saved.split_first()
                    else {
                        if !journal.saved.is_empty() {
                            return Err(invalid("expected wait history".into()));
                        }
                        return Ok(Activation::Wait(bound, enabled));
                    };
                    if *prefix != (journal.position)()
                        || *prior != bound
                        || *allowed != enabled
                        || (!enabled && matches!(observation, WaitObservation::Delivered { .. }))
                    {
                        return Err(invalid("divergent wait history".into()));
                    }
                    let label = bound
                        .resume(previous, observation)
                        .ok_or_else(|| invalid("ineligible wait observation".into()))?;
                    previous = observation.at();
                    journal.saved = rest;
                    node = &self.program.blocks[label];
                    continue;
                }
                External::Request {
                    contract,
                    schema,
                    scope,
                    yes,
                    no,
                    ..
                } => Pending::Request {
                    key,
                    request: contract.clone(),
                    input: journal.input.clone(),
                    scope: scope.clone(),
                    accept: yes.case_id.clone(),
                    refuse: no.case_id.clone(),
                    receipt_schema: schema.clone(),
                    reply: yes.reply.clone(),
                },
                External::Publish {
                    contract, receipt, ..
                } => Pending::Event {
                    key,
                    event: contract.clone(),
                    receipt: match frame.results.receipt(receipt).map_err(invalid)? {
                        Value::Text(token) => token.clone(),
                        _ => return Err(invalid("missing receipt".into())),
                    },
                },
            };
            let Some(((prefix, Saved::Call(prior, result)), rest)) = journal.saved.split_first()
            else {
                if !journal.saved.is_empty() {
                    return Err(invalid("expected call history".into()));
                }
                return Ok(Activation::Suspend(Box::new(work)));
            };
            if *prefix != (journal.position)() || **prior != work {
                return Err(invalid("divergent effect history".into()));
            }
            journal.saved = rest;
            let edge = match (effect, result) {
                (
                    External::Request {
                        yes,
                        settled,
                        schema,
                        ..
                    },
                    observation @ (Observation::Settle {
                        case,
                        receipt: Some(token),
                    }
                    | Observation::Replied {
                        case,
                        receipt: token,
                        ..
                    }),
                ) if *case == yes.case_id
                    && !token.is_empty()
                    && token.len() <= 4096
                    && !token.contains('\0') =>
                {
                    match (yes.reply_slot().map_err(invalid)?, &yes.reply, observation) {
                        (Some((name, kind)), Some(shape), Observation::Replied { value, .. }) => {
                            let row = shape.decode_reply(value).map_err(invalid)?;
                            frame
                                .results
                                .bind(name, &kind, None, row)
                                .map_err(invalid)?;
                        }
                        (None, None, Observation::Settle { .. }) => (),
                        _ => return Err(invalid("missing or unexpected request reply".into())),
                    }
                    frame
                        .results
                        .bind(
                            settled,
                            &Kind::Text,
                            Some(schema),
                            Value::Text(token.clone()),
                        )
                        .map_err(invalid)?;
                    &yes.next
                }
                (
                    External::Request { no, .. },
                    Observation::Settle {
                        case,
                        receipt: None,
                    },
                ) if *case == no.case_id => &no.next,
                (External::Publish { next, .. }, Observation::Published) => next,
                _ => return Err(invalid("invalid serial effect observation".into())),
            };
            node = &self.program.blocks[&edge.target];
        }
        Err(invalid("serial continuation budget exceeded".into()))
    }
}

#[cfg(all(feature = "databases", unix))]
#[derive(Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct OutboundMessage {
    pub(crate) registration: String,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub(crate) reconcilable: bool,
    pub(crate) contract: Target,
    pub(crate) shape: Shape,
    pub(crate) payload: Json,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub(super) responses: Option<inbound::Responses>,
}

#[cfg(all(feature = "databases", unix))]
pub(crate) enum SerialExit<'a> {
    Token(&'a str, bool, &'a str),
    Record(&'a str, Check<Json>),
}

#[cfg(all(feature = "databases", unix))]
pub(crate) enum Activation<'a> {
    Protocol(ProtocolSend),
    Unresolved,
    Exchange(Box<OutboundMessage>, u64),
    Send(Box<OutboundMessage>),
    Children(Box<ChildRound>),
    Compensation(Vec<ChildRound>),
    Yield,
    Repeat(Json),
    Finished(SerialExit<'a>),
    Suspend(Box<Pending>),
    Reply(Json),
    Match(MatchPlan),
    Scope(BoundScope),
    Wait(Wait<i64>, bool),
}

#[cfg(all(feature = "databases", unix))]
pub(crate) enum Saved {
    Protocol(Target, Json),
    Turn {
        sent: Box<crate::plan::conversation::Intent>,
        response: Option<Box<crate::plan::conversation::Observation>>,
    },
    Exchange(Box<OutboundMessage>, i64, u64, Json, bool),
    Send(Box<OutboundMessage>),
    Repeat(Json),
    Call(Box<Pending>, Observation),
    Reply(Json),
    Match(MatchPlan, String, Snapshot),
    Scope(BoundScope, ScopeJournal),
    Wait(Wait<i64>, bool, WaitObservation),
}

#[cfg(all(feature = "databases", unix))]
pub(crate) struct Serial<'a> {
    pub(crate) instance: &'a str,
    pub(crate) input: &'a Object,
    pub(crate) saved: &'a [(usize, Saved)],
    pub(crate) recorded: usize,
    pub(crate) child: &'a (dyn Fn(usize) -> Check<Json> + Sync),
    pub(crate) position: &'a (dyn Fn() -> usize + Sync),
}

// An admitted participant owns a conversation ticket, whereas an
// OutboundMessage addresses a registered workflow directly.
#[cfg(all(feature = "databases", unix))]
pub(crate) struct ProtocolSend {
    pub(crate) contract: Target,
    pub(crate) payload: Json,
    pub(crate) expected: Option<Target>,
}

#[cfg(all(feature = "databases", unix))]
impl OutboundMessage {
    // One-way delivery can never satisfy a request requiring a typed reply.
    pub(crate) fn signal(
        registration: String,
        contract: Target,
        shape: Shape,
        payload: Json,
    ) -> Self {
        Self {
            registration,
            contract,
            shape,
            payload,
            reconcilable: false,
            responses: None,
        }
    }
}
