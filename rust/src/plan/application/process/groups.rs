//! Static independent branches share one pinned protocol. A record race can
//! drop local waits. External receipts instead require an all-member barrier.
use super::*;
use crate::plan::codec::process::Outcome;
use std::sync::OnceLock;

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) struct Plan {
    operation: usize,
    process: Target,
    contract: Target,
    jobs: Vec<(String, Vec<Formula>)>,
    input: Shape,
    mode: JoinMode,
    within_ms: u64,
    completed: Outcome,
    failed: String,
    projection: Option<Shape>,
    slot: OnceLock<usize>,
}
fn threshold(mode: &JoinMode) -> Option<u64> {
    match mode {
        JoinMode::All => None,
        JoinMode::Any => Some(1),
        JoinMode::RequiredCount { count } => Some(*count),
    }
}

impl Plan {
    pub(super) fn compile(linker: &Linker, flow: Flow) -> Check<Self> {
        let Flow::ForkOwned {
            process,
            contract,
            mut jobs,
            mode,
            within_ms,
            completed,
            failed,
        } = flow
        else {
            unreachable!()
        };
        super::super::check_target(&contract)?;
        let operation = linker.resolve(process.clone())?;
        let Action::Workflow(child) = &linker.ops[operation].action else {
            return Err("expected durable fork workflow".into());
        };
        jobs.sort_by(|a, b| a.id.encode_utf16().cmp(b.id.encode_utf16()));
        if !child.requires_admission
            || child.finalizer.is_some()
            || child.validation.is_some()
            || child.atomic_isolation.is_some()
            || !child.scopes.is_empty()
            || !(2..=8).contains(&jobs.len())
            || jobs.windows(2).any(|p| p[0].id == p[1].id)
            || jobs.iter().any(|job| {
                job.id.trim().is_empty()
                    || !job
                        .arguments
                        .iter()
                        .map(|x| &x.0)
                        .eq(child.input.0.iter().map(|x| &x.0))
            })
            || completed.on_cancellation.is_some()
            || failed.output.is_some()
        {
            return Err("invalid durable branch group".into());
        }
        let projection = if let Some(n) = threshold(&mode) {
            invocation::local_waits(child)?;
            let Some((schema, shape)) = child.record_result()? else {
                return Err("expected record branch".into());
            };
            if !(1..=jobs.len() as u64).contains(&n)
                || !(1..=86_400_000).contains(&within_ms)
                || completed.case_id != "completed"
                || completed.reply.as_ref() != Some(shape)
                || completed.next.output.as_ref().map(|o| &o.schema) != Some(schema)
            {
                return Err("invalid winner projection or quorum".into());
            }
            let winner = Shape(vec![
                ("Branch".into(), Kind::Text),
                ("Result".into(), Kind::Object(Box::new(shape.clone()))),
            ]);
            Some(if mode == JoinMode::Any {
                winner
            } else {
                Shape(vec![("winners".into(), Kind::Collection(Box::new(winner)))])
            })
        } else {
            if within_ms != 0
                || completed.reply.is_some()
                || completed.next.output.is_some()
                || !child.outcomes.contains(&completed.case_id)
                || child.record_result()?.is_some()
            {
                return Err("invalid settlement barrier".into());
            }
            let Node::External(e) = &child.entry else {
                return Err("expected direct request".into());
            };
            let External::Exchange(plan) = e.as_ref() else {
                return Err("expected request branch".into());
            };
            plan.check_member(&child.blocks)?;
            None
        };
        Ok(Self {
            operation,
            process,
            contract,
            mode,
            within_ms,
            completed,
            failed: failed.target,
            projection,
            input: child.input.clone(),
            slot: OnceLock::new(),
            jobs: jobs
                .into_iter()
                .map(|job| {
                    (
                        job.id,
                        job.arguments
                            .into_iter()
                            .map(|(_, e)| Formula::new(e))
                            .collect(),
                    )
                })
                .collect(),
        })
    }
    pub(super) fn width(&self) -> usize {
        self.jobs.len()
    }
    pub(super) fn link(
        &self,
        input: &Shape,
        env: &Environment,
        base: usize,
        mut follow: impl FnMut(&str, Environment) -> Check<()>,
    ) -> Check<()> {
        self.slot.set(base).map_err(|_| "shared branch slot")?;
        for (_, args) in &self.jobs {
            for (expr, (_, kind)) in args.iter().zip(&self.input.0) {
                expr.link(env, input, kind.clone())?;
            }
        }
        let mut success = env.clone();
        if let (Some(binding), Some(shape)) = (&self.completed.next.output, &self.projection) {
            success.bind(
                &binding.name,
                &Kind::Object(Box::new(shape.clone())),
                None,
                (),
            )?;
        }
        follow(&self.completed.next.target, success)?;
        follow(&self.failed, env.clone())
    }
}

#[cfg(all(feature = "databases", unix))]
impl Plan {
    pub(super) fn targets(&self) -> [&str; 2] {
        [&self.completed.next.target, &self.failed]
    }
    pub(super) fn job(
        &self,
        app: &Application,
        input: &Row,
        env: &Environment<Value>,
    ) -> Check<ChildRound> {
        let Action::Workflow(child) = &app.ops[self.operation].action else {
            unreachable!()
        };
        let base = *self.slot.get().ok_or("unlinked group")?;
        let mut jobs = Vec::new();
        let mut requests = Vec::new();
        let mut deadline = None;
        for (i, (key, args)) in self.jobs.iter().enumerate() {
            let row = args
                .iter()
                .map(|e| e.eval(env.row(), input))
                .collect::<Check<Row>>()?;
            let request = child.bind_row(app, row)?;
            deadline = deadline.max(request.last_deadline()?);
            if let Node::External(e) = &child.entry
                && let External::Exchange(plan) = e.as_ref()
            {
                requests.push((
                    plan.issue(&request.input, &Environment::default())?,
                    plan.within_ms,
                ));
            }
            jobs.push((base + i, key.clone(), child.input.normalized(request.input)));
        }
        let quorum = threshold(&self.mode).map(|n| n as usize);
        let identity = serde_json::json!({
            "process":self.process,"contract":self.contract,"jobs":jobs,"mode":self.mode,
            "quorum":quorum,"withinMs":self.within_ms,"completed":self.completed
        });
        Ok(ChildRound {
            operation: self.operation,
            target: self.process.id.clone(),
            jobs,
            deadline,
            mode: ChildMode::Group {
                quorum,
                within_ms: self.within_ms,
                identity,
                accepted: self.completed.case_id.clone(),
                requests,
            },
        })
    }
    pub(super) fn resume<'a>(
        &'a self,
        round: &ChildRound,
        record: &Json,
        env: &mut Environment<Value>,
    ) -> Check<&'a str> {
        let ChildMode::Group { identity, .. } = &round.mode else {
            unreachable!()
        };
        let passed = record["passed"].as_bool().ok_or("missing group decision")?;
        let winners = record["winners"]
            .as_array()
            .ok_or("missing projected results")?;
        if &record["identity"] != identity
            || winners.len()
                != if passed {
                    threshold(&self.mode).unwrap_or(0) as usize
                } else {
                    0
                }
        {
            return Err("divergent group observation".into());
        }
        if !passed {
            return Ok(&self.failed);
        }
        if let (Some(binding), Some(shape)) = (&self.completed.next.output, &self.projection) {
            // Each result already has its own byte and row budget. Wrapping
            // up to eight records must not invalidate a legal single result.
            let item = self.completed.reply.as_ref().expect("linked winner shape");
            let rows = winners
                .iter()
                .map(|w| {
                    let key = w["Branch"].as_str().ok_or("missing branch name")?;
                    Ok(vec![
                        Value::Text(key.to_owned()),
                        item.decode_reply(&w["Result"])?,
                    ])
                })
                .collect::<Check<Vec<_>>>()?;
            let value = if self.mode == JoinMode::Any {
                Value::Object(rows.into_iter().next().ok_or("missing winner")?)
            } else {
                Value::Object(vec![Value::Records(rows)])
            };
            env.bind(
                &binding.name,
                &Kind::Object(Box::new(shape.clone())),
                None,
                value,
            )?;
        }
        Ok(&self.completed.next.target)
    }
}
