//! Named members may have distinct inputs and completions. Only selected
//! records are projected into the common result. All-member settlement
//! uses one external request protocol and never projects winners.
use super::*;
use crate::plan::codec::process::{Outcome, ProjectedJob, Response};
use std::sync::OnceLock;

struct Projection {
    name: String,
    source: Shape,
    result: completion::Completion,
}

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
struct Member {
    id: String,
    operation: usize,
    process: Target,
    input: Shape,
    args: Vec<Formula>,
    projection: Option<Projection>,
}

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) struct Plan {
    members: Vec<Member>,
    identity: Json,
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
        let (mut branches, mode, within_ms, completed, failed, identity) = match flow {
            Flow::ForkOwned {
                process,
                contract,
                jobs,
                mode,
                within_ms,
                completed,
                failed,
            } => {
                let identity = serde_json::json!({"process":process,"contract":contract});
                let branches = jobs
                    .into_iter()
                    .map(|job| (job, process.clone(), contract.clone(), None))
                    .collect::<Vec<_>>();
                (branches, mode, within_ms, completed, failed, identity)
            }
            Flow::ForkProjected {
                mut branches,
                mode,
                within_ms,
                completed,
                failed,
            } => {
                if mode == JoinMode::All {
                    return Err("settlement cannot project winners".into());
                }
                branches.sort_by(|a, b| a.job.id.encode_utf16().cmp(b.job.id.encode_utf16()));
                let targets = branches
                    .iter()
                    .map(|b| (&b.job.id, &b.process.id))
                    .collect::<BTreeMap<_, _>>();
                let identity = serde_json::json!({"targets":targets,"branches":branches});
                let branches = branches
                    .into_iter()
                    .map(
                        |ProjectedJob {
                             job,
                             process,
                             contract,
                             source,
                             payload,
                             projection,
                         }| {
                            (job, process, contract, Some((source, payload, projection)))
                        },
                    )
                    .collect();
                (branches, mode, within_ms, completed, failed, identity)
            }
            _ => unreachable!(),
        };
        branches.sort_by(|a, b| a.0.id.encode_utf16().cmp(b.0.id.encode_utf16()));
        if !(2..=8).contains(&branches.len())
            || branches.windows(2).any(|p| p[0].0.id == p[1].0.id)
            || completed.on_cancellation.is_some()
            || failed.output.is_some()
        {
            return Err("invalid durable branch group".into());
        }
        let output = match (threshold(&mode), &completed.next.output, &completed.reply) {
            (Some(n), Some(binding), Some(shape))
                if (1..=branches.len() as u64).contains(&n)
                    && (1..=86_400_000).contains(&within_ms)
                    && completed.case_id == "completed" =>
            {
                Some((&binding.schema, shape))
            }
            (None, None, None) if within_ms == 0 => None,
            _ => return Err("invalid winner projection or quorum".into()),
        };
        let mut members = Vec::new();
        for (job, process, contract, project) in branches {
            super::super::check_target(&contract)?;
            let operation = linker.resolve(process.clone())?;
            let Action::Workflow(child) = &linker.ops[operation].action else {
                return Err("expected durable fork workflow".into());
            };
            if !child.requires_admission
                || child.finalizer.is_some()
                || child.validation.is_some()
                || child.atomic_isolation.is_some()
                || !child.scopes.is_empty()
                || job.id.trim().is_empty()
                || !job
                    .arguments
                    .iter()
                    .map(|x| &x.0)
                    .eq(child.input.0.iter().map(|x| &x.0))
            {
                return Err(format!("invalid branch or arguments for {}", job.id));
            }
            let projection = if let Some((schema, shape)) = output {
                invocation::local_waits(child)?;
                let actual = child.record_result()?;
                if let Some((binding, payload, fields)) = project {
                    if actual != Some((&binding.schema, &payload)) {
                        return Err("branch projection source mismatch".into());
                    }
                    let response = Response {
                        contract: schema.clone(),
                        outcome: completed.case_id.clone(),
                        payload: shape.clone(),
                    };
                    Some(Projection {
                        name: binding.name,
                        source: payload,
                        result: completion::Completion::compile(response, None, fields)?,
                    })
                } else {
                    if actual != output {
                        return Err("invalid winner projection".into());
                    }
                    None
                }
            } else {
                if !child.outcomes.contains(&completed.case_id) || child.record_result()?.is_some()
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
            members.push(Member {
                id: job.id,
                operation,
                process,
                input: child.input.clone(),
                projection,
                args: job
                    .arguments
                    .into_iter()
                    .map(|(_, e)| Formula::new(e))
                    .collect(),
            });
        }
        let projection = output.map(|(_, shape)| {
            let winner = Shape(vec![
                ("Branch".into(), Kind::Text),
                ("Result".into(), Kind::Object(Box::new(shape.clone()))),
            ]);
            if mode == JoinMode::Any {
                winner
            } else {
                Shape(vec![("winners".into(), Kind::Collection(Box::new(winner)))])
            }
        });
        Ok(Self {
            members,
            identity,
            mode,
            within_ms,
            completed,
            failed: failed.target,
            projection,
            slot: OnceLock::new(),
        })
    }

    pub(super) fn width(&self) -> usize {
        self.members.len()
    }
    pub(super) fn link(
        &self,
        input: &Shape,
        env: &Environment,
        base: usize,
        mut follow: impl FnMut(&str, Environment) -> Check<()>,
    ) -> Check<()> {
        self.slot.set(base).map_err(|_| "shared branch slot")?;
        for member in &self.members {
            if let Some(p) = &member.projection {
                let mut local = env.clone();
                local.bind(&p.name, &Kind::Object(Box::new(p.source.clone())), None, ())?;
                p.result.link(input, &local)?;
            }
            for (expr, (_, kind)) in member.args.iter().zip(&member.input.0) {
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
        let base = *self.slot.get().ok_or("unlinked group")?;
        let mut jobs = Vec::new();
        let mut requests = Vec::new();
        let mut deadline = None;
        for (i, member) in self.members.iter().enumerate() {
            let Action::Workflow(child) = &app.ops[member.operation].action else {
                unreachable!()
            };
            let row = member
                .args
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
            jobs.push(ChildJob {
                slot: base + i,
                progress: member.id.clone(),
                input: child.input.normalized(request.input),
                operation: member.operation,
                target: member.process.id.clone(),
            });
        }
        let quorum = threshold(&self.mode).map(|n| n as usize);
        let mut identity = self.identity.clone();
        identity["jobs"] = serde_json::json!(
            jobs.iter()
                .map(|j| (j.slot, &j.progress, &j.input))
                .collect::<Vec<_>>()
        );
        identity["mode"] = serde_json::json!(self.mode);
        identity["quorum"] = serde_json::json!(quorum);
        identity["withinMs"] = serde_json::json!(self.within_ms);
        identity["completed"] = serde_json::json!(self.completed);
        Ok(ChildRound {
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
        input: &Row,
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
            let mut rows = Vec::with_capacity(winners.len());
            let mut seen = BTreeSet::new();
            for w in winners {
                let key = w["Branch"].as_str().ok_or("missing branch name")?;
                if !seen.insert(key) {
                    return Err("duplicate winner".into());
                }
                let member = self
                    .members
                    .iter()
                    .find(|m| m.id == key)
                    .ok_or("unknown winner")?;
                let result = if let Some(p) = &member.projection {
                    let mut local = env.clone();
                    local.bind(
                        &p.name,
                        &Kind::Object(Box::new(p.source.clone())),
                        None,
                        p.source.decode_reply(&w["Result"])?,
                    )?;
                    // Selection is final. Arithmetic or size failure of a selected
                    // expression takes the failure edge without promoting a loser.
                    let Ok(projected) = p.result.evaluate(input, &local) else {
                        return Ok(&self.failed);
                    };
                    item.decode_reply(&projected)?
                } else {
                    item.decode_reply(&w["Result"])?
                };
                rows.push(vec![Value::Text(key.to_owned()), result]);
            }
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
