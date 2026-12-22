//! The recorded reply is the immutable registration snapshot. Ordinal rank
//! within that snapshot owns a receipt slot, independent of round membership.
use super::*;
use crate::plan::{
    codec::process::{Continuation, Ownership, Partitions, REPLY_ROWS},
    expressions::Field,
};
use std::sync::OnceLock;

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
struct Paths {
    base: usize,
    items: Vec<usize>,
    progress: Vec<usize>,
    capacity: Option<Vec<usize>>,
    payload: Vec<usize>,
}

pub(super) struct Plan {
    work: Partitions,
    #[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
    operation: usize,
    input: Shape,
    paths: OnceLock<Paths>,
    pub(super) resumable: bool,
    pub completed: String,
    pub failed: String,
}

impl Process {
    // Durable children can themselves own serial continuations. Link leaf
    // workflows before callers even when both require persistent storage.
    pub(in crate::plan::application) fn owns_partitions(&self) -> bool {
        fn owns(flow: &Flow) -> bool {
            match flow {
                Flow::CompensationScope { .. }
                | Flow::ForkProjected { .. }
                | Flow::ForkOwned { .. }
                | Flow::InvokeOwned { .. }
                | Flow::ForEachPartition { .. } => true,
                Flow::Perform(_, a, b)
                | Flow::Choice(_, a, b)
                | Flow::BoundChoice(_, a, b)
                | Flow::Match(_, _, a, b) => owns(a) || owns(b),
                Flow::Fork { join, .. } => owns(&join.yes) || owns(&join.no),
                _ => false,
            }
        }
        owns(&self.entry) || self.continuations.iter().any(|(_, body)| owns(body))
    }
}

#[cfg(all(feature = "databases", unix))]
pub(crate) enum ChildMode {
    Partition {
        returned: String,
        failed: String,
        fail_fast: bool,
    },
    Group {
        quorum: Option<usize>,
        within_ms: u64,
        identity: Json,
        accepted: String,
        requests: Vec<(OutboundMessage, u64)>,
    },
    Invoke {
        within_ms: u64,
        identity: Json,
        labels: [String; 4],
    },
}

#[cfg(all(feature = "databases", unix))]
#[derive(serde::Serialize)]
pub(crate) struct ChildJob {
    pub slot: usize,
    pub progress: String,
    pub input: Object,
    pub target: String,
    // Catalog positions are local to a linked application.
    #[serde(skip)]
    pub operation: usize,
}

#[cfg(all(feature = "databases", unix))]
pub(crate) struct ChildRound {
    pub mode: ChildMode,
    pub jobs: Vec<ChildJob>,
    pub deadline: Option<i64>,
}

#[cfg(all(feature = "databases", unix))]
pub(super) enum Next<'a> {
    Continue(&'a str),
    Yield,
    Children(Box<ChildRound>),
}

impl Plan {
    pub(super) fn compile(
        linker: &Linker,
        work: Partitions,
        completed: Continuation,
        failed: Continuation,
    ) -> Check<Self> {
        let limits = &work.limits;
        let domains = &limits.capacity_domains;
        if !(1..=REPLY_ROWS as u64).contains(&limits.maximum_items)
            || !(1..=limits.maximum_items).contains(&limits.maximum_starts_per_activation)
            || limits.maximum_parallelism > limits.maximum_items
            || !(1..=8).contains(&limits.maximum_parallelism)
            || limits.minimum_parallelism != 1
            || domains.is_empty() != work.capacity.is_none()
            || domains
                .iter()
                .any(|(id, n)| id.trim().is_empty() || *n == 0)
            || domains.iter().map(|d| &d.0).collect::<BTreeSet<_>>().len() != domains.len()
        {
            return Err("invalid partition limits or capacity domains".into());
        }
        let binding = &work.partition.name;
        let child = &work.child;
        if completed.output.is_some()
            || failed.output.is_some()
            || !valid_id(binding)
            || binding == "input"
            || binding == &work.items.binding
            || [&work.progress, &work.payload]
                .into_iter()
                .chain(&work.capacity)
                .any(|p| &p.binding != binding)
            || child.contract != child.process
            || work.partition.schema != child.process
            || child.cancellation != Ownership::Propagate
            || child.returned == child.failed
        {
            return Err("invalid partition binding, child protocol or continuation".into());
        }
        let operation = linker.resolve(child.process.clone())?;
        let Action::Workflow(program) = &linker.ops[operation].action else {
            return Err("expected partition workflow".into());
        };
        if program.finalizer.is_some()
            || program.validation.is_some()
            || program.atomic_isolation.is_some()
            || !program.scopes.is_empty()
        {
            return Err("unsupported partition child input or transaction".into());
        }
        if program.requires_admission {
            if program.blocks.is_empty()
                || program.outcomes.len() != 2
                || !program.outcomes.contains(&child.returned)
                || !program.outcomes.contains(&child.failed)
            {
                return Err("expected resumable child with two declared exits".into());
            }
            let mut nodes = vec![&program.entry];
            nodes.extend(program.blocks.values());
            while let Some(node) = nodes.pop() {
                match node {
                    Node::Decide(_, yes, no) => nodes.extend([yes.as_ref(), no.as_ref()]),
                    Node::External(effect)
                        if !matches!(
                            effect.as_ref(),
                            External::Compensation(_)
                                | External::Group(_)
                                | External::Partitions(_)
                                | External::Invoke(_)
                                | External::Complete(_)
                        ) => {}
                    Node::Exit {
                        outcome,
                        failed: true,
                    } if outcome == &child.failed => {}
                    Node::Exit {
                        outcome,
                        failed: false,
                    } if outcome == &child.returned => {}
                    _ => return Err("nested partition or incompatible child exit".into()),
                }
            }
        } else {
            let Node::Decide(Test::Task(0), yes, no) = &program.entry else {
                return Err("expected single-command partition child".into());
            };
            if program.steps.len() != 1
                || !program.blocks.is_empty()
                || !matches!(
                    linker.ops[program.steps[0].operation].action,
                    Action::Command(_)
                )
                || !matches!(yes.as_ref(), Node::Exit { failed: false, outcome } if outcome == &child.returned)
                || !matches!(no.as_ref(), Node::Exit { failed: true, outcome } if outcome == &child.failed)
            {
                return Err("invalid local partition child".into());
            }
        }
        Ok(Self {
            work,
            operation,
            resumable: program.requires_admission,
            input: program.input.clone(),
            paths: OnceLock::new(),
            completed: completed.target,
            failed: failed.target,
        })
    }

    pub(super) fn link(&self, env: &Environment, base: usize) -> Check<usize> {
        let work = &self.work;
        if env.resolve(&work.partition.name).is_ok() {
            return Err("partition shadows a result".into());
        }
        let mut names = vec![work.items.binding.clone()];
        names.extend(work.items.fields.clone());
        let (items, Kind::Collection(row)) = names.resolve(&env.layout)? else {
            return Err("expected recorded collection".into());
        };
        let text = |fields: &Vec<String>| {
            let (path, k) = fields.clone().resolve(&row)?;
            expect(k, Kind::Text)?;
            Ok::<_, String>(path)
        };
        let progress = text(&work.progress.fields)?;
        let capacity = work
            .capacity
            .as_ref()
            .map(|p| text(&p.fields))
            .transpose()?;
        let payload = if work.payload.fields.is_empty() {
            expect(
                Kind::Object(row),
                Kind::Object(Box::new(self.input.clone())),
            )?;
            vec![]
        } else {
            let (path, k) = work.payload.fields.clone().resolve(&row)?;
            expect(k, Kind::Object(Box::new(self.input.clone())))?;
            path
        };
        self.paths
            .set(Paths {
                base,
                items,
                progress,
                capacity,
                payload,
            })
            .map_err(|_| "shared partition block")?;
        Ok(base + work.limits.maximum_items as usize)
    }

    #[cfg(all(feature = "databases", unix))]
    pub(super) async fn run<E: Send>(
        &self,
        app: &Application,
        values: &[Value],
        apply: &impl StepExecutor<E>,
        invalid: &(impl Fn(String) -> E + Sync),
        journal: &Serial<'_>,
    ) -> Result<Next<'_>, E> {
        use crate::plan::{codec::process::PartitionFailure, expressions::Read};
        let paths = self.paths.get().expect("linked partitions");
        let Action::Workflow(child) = &app.ops[self.operation].action else {
            unreachable!()
        };
        let limits = &self.work.limits;
        // Bind and validate every command before scheduling even the first.
        let register = || -> Check<_> {
            let Value::Records(rows) = paths.items.read(values) else {
                return Err("invalid partition collection".into());
            };
            if rows.len() > limits.maximum_items as usize {
                return Err("partition item limit exceeded".into());
            }
            let mut jobs = Vec::new();
            let mut ids = BTreeSet::new();
            for row in rows {
                let Value::Text(id) = paths.progress.read(row) else {
                    unreachable!()
                };
                if id.trim().is_empty() || !ids.insert(id) {
                    return Err("blank or duplicate partition progress key".into());
                }
                let domain = if let Some(path) = &paths.capacity {
                    let Value::Text(name) = path.read(row) else {
                        unreachable!()
                    };
                    Some(
                        limits
                            .capacity_domains
                            .iter()
                            .position(|d| d.0 == *name)
                            .ok_or("undeclared capacity domain")?,
                    )
                } else {
                    None
                };
                let payload = if paths.payload.is_empty() {
                    row
                } else {
                    let Value::Object(fields) = paths.payload.read(row) else {
                        unreachable!()
                    };
                    fields
                };
                let request = child.bind_row(app, payload.clone())?;
                let deadline = request.last_deadline()?;
                jobs.push((id, domain, request, deadline));
            }
            jobs.sort_by(|a, b| a.0.encode_utf16().cmp(b.0.encode_utf16()));
            Ok(jobs)
        };
        let jobs = register().map_err(|reason| apply.invalid_binding(reason, invalid))?;
        let mut pending: Vec<_> = (0..jobs.len()).collect();
        let mut failed = false;
        let width = limits
            .maximum_parallelism
            .min(limits.maximum_starts_per_activation) as usize;
        while !pending.is_empty() {
            let mut remaining: Vec<_> = limits.capacity_domains.iter().map(|d| d.1).collect();
            let mut subjects = BTreeSet::new();
            let mut slots = Vec::new();
            // Even across domains, never race writes to the same subject.
            pending.retain(|&i| {
                let (_, domain, request, _) = &jobs[i];
                if slots.len() == width
                    || domain.is_some_and(|d| remaining[d] == 0)
                    || request
                        .subjects(app)
                        .any(|subject| subjects.contains(&subject))
                {
                    return true;
                }
                if let Some(d) = domain {
                    remaining[*d] -= 1;
                }
                subjects.extend(request.subjects(app));
                slots.push(paths.base + i);
                false
            });
            let fresh = (journal.position)() >= journal.recorded;
            if fresh && !journal.saved.is_empty() {
                return Err(invalid("effect past missing partition round".into()));
            }
            if fresh && self.resumable {
                let protocol = &self.work.child;
                return Ok(Next::Children(Box::new(ChildRound {
                    mode: ChildMode::Partition {
                        returned: protocol.returned.clone(),
                        failed: protocol.failed.clone(),
                        fail_fast: self.work.failure == PartitionFailure::FailFast,
                    },
                    deadline: jobs.iter().filter_map(|job| job.3).max(),
                    jobs: slots
                        .into_iter()
                        .map(|slot| {
                            let (id, _, request, _) = &jobs[slot - paths.base];
                            ChildJob {
                                slot,
                                progress: (*id).clone(),
                                input: child.input.normalized(request.input.clone()),
                                operation: self.operation,
                                target: protocol.process.id.clone(),
                            }
                        })
                        .collect(),
                })));
            }
            let decisions = apply
                .round(&slots, async {
                    // Only a fresh local round polls this future. Owned
                    // children reach this point solely on journal replay.
                    if self.resumable {
                        return Err(invalid("missing owned child round".into()));
                    }
                    let step = &child.steps[0];
                    let key = step.key.expect("command subject");
                    futures_util::future::join_all(slots.iter().map(|&slot| {
                        let request = &jobs[slot - paths.base].2;
                        apply.invoke(slot, step.operation, request.key(key), request.payload(0))
                    }))
                    .await
                    .into_iter()
                    .collect()
                })
                .await?;
            failed |= decisions.contains(&false);
            if failed && self.work.failure == PartitionFailure::FailFast {
                break;
            }
            if fresh && !pending.is_empty() {
                return Ok(Next::Yield);
            }
        }
        Ok(Next::Continue(if failed {
            &self.failed
        } else {
            &self.completed
        }))
    }
}
