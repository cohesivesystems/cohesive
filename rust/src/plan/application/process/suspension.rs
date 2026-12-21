//! Serial external calls. Only a successful request introduces a receipt.
//! Every edge consumes a distinct continuation, bounding replay and precluding loops.
use super::*;
use crate::plan::application::check_target;
use crate::plan::codec::process::{Continuation, Outcome};
#[cfg(all(feature = "databases", unix))]
use crate::plan::journal::{Action as Observation, Pending};

pub(crate) const MAX_BLOCKS: usize = 64;

impl Prepared {
    /// The handler generator consumes the linked calls, including guarded branches.
    pub(in crate::plan) fn external_contracts(&self) -> Vec<(&Target, Option<&Target>)> {
        let mut calls = Vec::new();
        if self.blocks.is_empty() {
            return calls;
        }
        let mut nodes = vec![&self.entry];
        nodes.extend(self.blocks.values());
        while let Some(node) = nodes.pop() {
            match node {
                Node::Decide(_, yes, no) => nodes.extend([yes.as_ref(), no.as_ref()]),
                Node::External(effect) => match effect.as_ref() {
                    External::Request {
                        contract, schema, ..
                    } => calls.push((contract, Some(schema))),
                    External::Publish { contract, .. } => calls.push((contract, None)),
                },
                _ => (),
            }
        }
        calls
    }
}

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) enum External {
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
                    || [&yes, &no].iter().any(|o| {
                        o.case_id.trim().is_empty()
                            || o.on_cancellation.is_some()
                            || o.next.output.is_some()
                    })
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

pub(super) fn validate(entry: &Node, blocks: &BTreeMap<String, Node>, durable: bool) -> Check<()> {
    if blocks.len() > MAX_BLOCKS {
        return Err("serial continuation budget exceeded".into());
    }
    let mut seen = BTreeSet::new();
    let mut stack = vec![(entry, BTreeSet::<&str>::new())];
    while let Some((node, mut available)) = stack.pop() {
        match node {
            Node::Exit { .. } => (),
            Node::Decide(Test::Predicate(_) | Test::Task(_), yes, no) => {
                stack.push((yes, available.clone()));
                stack.push((no, available));
            }
            Node::External(effect) if durable => {
                let mut follow = |edge: &Continuation, env| -> Check<()> {
                    if !seen.insert(edge.target.clone()) {
                        return Err("cyclic or shared effect continuation".into());
                    }
                    stack.push((
                        blocks
                            .get(&edge.target)
                            .ok_or("missing effect continuation")?,
                        env,
                    ));
                    Ok(())
                };
                match effect.as_ref() {
                    External::Request {
                        settled, yes, no, ..
                    } => {
                        if !matches!(
                            blocks.get(&no.next.target),
                            Some(Node::Exit { failed: true, .. })
                        ) {
                            return Err("request requires an explicit refusal exit".into());
                        }
                        follow(&no.next, available.clone())?;
                        if !available.insert(settled) {
                            return Err("receipt shadowing".into());
                        }
                        follow(&yes.next, available)?;
                    }
                    External::Publish { receipt, next, .. } => {
                        if !available.contains(receipt.as_str()) {
                            return Err("publication requires a confirmed receipt".into());
                        }
                        follow(next, available)?;
                    }
                }
            }
            _ => return Err("effects require a finite serial durable workflow".into()),
        }
    }
    if seen.len() != blocks.len() {
        return Err("unreachable effect continuation".into());
    }
    Ok(())
}

#[cfg(all(feature = "databases", unix))]
impl Prepared {
    pub(crate) fn suspends(&self) -> bool {
        !self.blocks.is_empty()
    }
}

#[cfg(all(feature = "databases", unix))]
impl<'a> Request<'a> {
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
        let mut node = &self.program.entry;
        let mut receipts = BTreeMap::new();
        for index in 0..=MAX_BLOCKS {
            let effect = match self.walk_from(node, app, apply, read, invalid).await? {
                Stop::Finished(Some(exit)) if journal.saved.is_empty() => {
                    return Ok(Activation::Finished(exit));
                }
                Stop::External(effect) => effect,
                _ => return Err(invalid("unexpected serial exit or trailing effect".into())),
            };
            let key = format!("{}:{}:serial:{index}", app.revision, journal.instance);
            let work = match effect {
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
                },
                External::Publish {
                    contract, receipt, ..
                } => Pending::Event {
                    key,
                    event: contract.clone(),
                    receipt: receipts
                        .get(receipt)
                        .cloned()
                        .ok_or_else(|| invalid("missing receipt".into()))?,
                },
            };
            let Some(((prefix, prior, result), rest)) = journal.saved.split_first() else {
                return Ok(Activation::Suspend(Box::new(work)));
            };
            if *prefix != (journal.position)() || *prior != work {
                return Err(invalid("divergent effect history".into()));
            }
            journal.saved = rest;
            let edge = match (effect, result) {
                (
                    External::Request { yes, settled, .. },
                    Observation::Settle {
                        case,
                        receipt: Some(token),
                    },
                ) if *case == yes.case_id && !token.is_empty() => {
                    receipts.insert(settled, token.clone());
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
pub(crate) enum Activation<'a> {
    Finished((&'a str, bool)),
    Suspend(Box<Pending>),
}

#[cfg(all(feature = "databases", unix))]
pub(crate) struct Serial<'a> {
    pub(crate) instance: &'a str,
    pub(crate) input: &'a Object,
    pub(crate) saved: &'a [(usize, Pending, Observation)],
    pub(crate) position: &'a (dyn Fn() -> usize + Sync),
}
