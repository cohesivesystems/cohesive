//! One owned child at a stable serial slot. The child workflow pins the
//! completed enum or record. Failures have a separate record and stops carry no value.
use super::*;
use crate::plan::codec::process::{Continuation, Ownership};
use std::sync::OnceLock;

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) struct Plan {
    operation: usize,
    process: Target,
    contract: Target,
    labels: [String; 4],
    routes: BTreeMap<String, Continuation>,
    input: Shape,
    args: Vec<Formula>,
    outcomes: Vec<String>,
    result: Option<(Target, Shape)>,
    within_ms: u64,
    slot: OnceLock<usize>,
}

fn failure() -> Shape {
    Shape(vec![
        ("terminalNode".into(), Kind::Text),
        ("diagnostic".into(), Kind::Text),
    ])
}

impl Plan {
    pub(super) fn compile(linker: &Linker, flow: Flow) -> Check<Self> {
        let Flow::InvokeOwned {
            process,
            contract,
            mapping,
            cancellation,
            arguments,
            within_ms,
            branches,
        } = flow
        else {
            unreachable!()
        };
        super::super::check_target(&contract)?;
        let operation = linker.resolve(process.clone())?;
        let Action::Workflow(child) = &linker.ops[operation].action else {
            return Err("expected child workflow".into());
        };
        if !child.requires_admission
            || child.finalizer.is_some()
            || child.validation.is_some()
            || child.atomic_isolation.is_some()
            || !child.scopes.is_empty()
            || cancellation != Ownership::Propagate
            || !(1..=86_400_000).contains(&within_ms)
        {
            return Err("expected bounded, durable owned child".into());
        }
        local_waits(child)?;
        if !child
            .input
            .0
            .iter()
            .map(|x| &x.0)
            .eq(arguments.iter().map(|x| &x.0))
        {
            return Err("child arguments disagree with input".into());
        }
        let labels = [
            mapping.completed,
            mapping.failed,
            mapping.cancelled,
            mapping.terminated,
        ];
        if labels.iter().any(|s| s.trim().is_empty())
            || labels.iter().collect::<BTreeSet<_>>().len() != 4
            || branches.len() != 4
        {
            return Err("expected four distinct child outcomes".into());
        }
        let result = child
            .record_result()?
            .map(|(schema, shape)| (schema.clone(), shape.clone()));
        let mut routes = BTreeMap::new();
        for b in branches {
            let valid = match (labels.iter().position(|s| s == &b.case_id), &b.next.output) {
                (Some(0), Some(out)) => match &result {
                    Some((schema, shape)) => {
                        &out.schema == schema && b.reply.as_ref() == Some(shape)
                    }
                    None => out.schema == process && b.reply.is_none(),
                },
                (Some(1), Some(out)) => {
                    out.schema.id == "process/childFailure" && out.schema.revision == 1
                }
                (Some(2 | 3), None) => true,
                _ => false,
            };
            if !valid
                || b.on_cancellation.is_some()
                || (b.case_id != labels[0] && b.reply.is_some())
                || routes.insert(b.case_id, b.next).is_some()
            {
                return Err("invalid child outcome mapping or binding".into());
            }
        }
        Ok(Self {
            operation,
            process,
            contract,
            labels,
            routes,
            input: child.input.clone(),
            args: arguments
                .into_iter()
                .map(|(_, e)| Formula::new(e))
                .collect(),
            outcomes: child.outcomes.clone(),
            result,
            within_ms,
            slot: OnceLock::new(),
        })
    }

    pub(super) fn link(
        &self,
        input: &Shape,
        env: &Environment,
        base: usize,
        mut follow: impl FnMut(&str, Environment) -> Check<()>,
    ) -> Check<()> {
        self.slot.set(base).map_err(|_| "shared invocation slot")?;
        for (expr, (_, kind)) in self.args.iter().zip(&self.input.0) {
            expr.link(env, input, kind.clone())?;
        }
        for (label, route) in &self.routes {
            let mut branch = env.clone();
            if let Some(output) = &route.output {
                let kind = if label == &self.labels[0] {
                    self.result.as_ref().map_or(Kind::Text, |(_, shape)| {
                        Kind::Object(Box::new(shape.clone()))
                    })
                } else {
                    Kind::Object(Box::new(failure()))
                };
                branch.bind(&output.name, &kind, None, ())?;
            }
            follow(&route.target, branch)?;
        }
        Ok(())
    }
}

#[cfg(all(feature = "databases", unix))]
impl Plan {
    pub(super) fn targets(&self) -> impl Iterator<Item = &str> {
        self.routes.values().map(|r| r.target.as_str())
    }

    pub(super) fn job(
        &self,
        app: &Application,
        input: &Row,
        env: &Environment<Value>,
    ) -> Check<ChildRound> {
        let slot = *self.slot.get().ok_or("unlinked child")?;
        let row = self
            .args
            .iter()
            .map(|e| e.eval(env.row(), input))
            .collect::<Check<Row>>()?;
        let Action::Workflow(child) = &app.ops[self.operation].action else {
            unreachable!()
        };
        let request = child.bind_row(app, row)?;
        let deadline = request.last_deadline()?;
        let args = child.input.normalized(request.input.clone());
        let mut identity = serde_json::json!({"process":self.process,"contract":self.contract,"input":args,"withinMs":self.within_ms,"mapping":self.labels});
        if let Some((schema, shape)) = &self.result {
            identity["result"] = serde_json::json!({"contract":schema,"payload":shape});
        }
        Ok(ChildRound {
            deadline,
            mode: ChildMode::Invoke {
                within_ms: self.within_ms,
                identity,
                labels: self.labels.clone(),
            },
            jobs: vec![ChildJob {
                slot,
                progress: format!("invoke_{slot}"),
                input: args,
                operation: self.operation,
                target: self.process.id.clone(),
            }],
        })
    }

    pub(super) fn resume<'a>(
        &'a self,
        round: &ChildRound,
        record: &Json,
        env: &mut Environment<Value>,
    ) -> Check<&'a str> {
        let ChildMode::Invoke { identity, .. } = &round.mode else {
            unreachable!()
        };
        let label = record["outcome"].as_str().ok_or("missing child outcome")?;
        let route = self.routes.get(label).ok_or("unknown child outcome")?;
        if &record["identity"] != identity
            || record["child"].as_str().is_none_or(str::is_empty)
            || record
                .as_object()
                .is_none_or(|o| o.len() != 4 || !o.contains_key("payload"))
        {
            return Err("divergent child observation".into());
        }
        let payload = &record["payload"];
        if let Some(binding) = &route.output {
            if label == self.labels[0]
                && let Some((_, shape)) = &self.result
            {
                env.bind(
                    &binding.name,
                    &Kind::Object(Box::new(shape.clone())),
                    None,
                    shape.decode_reply(payload)?,
                )?;
            } else if label == self.labels[0] {
                let token = payload.as_str().ok_or("missing child result")?;
                if !self.outcomes.iter().any(|s| s == token) {
                    return Err("unknown child result".into());
                }
                env.bind(
                    &binding.name,
                    &Kind::Text,
                    None,
                    Value::Text(token.to_owned()),
                )?;
            } else {
                let shape = failure();
                let value = shape.decode_reply(payload)?;
                env.bind(&binding.name, &Kind::Object(Box::new(shape)), None, value)?;
            }
        } else if !payload.is_null() {
            return Err("unexpected child payload".into());
        }
        Ok(&route.target)
    }
}

pub(super) fn local_waits(child: &Prepared) -> Check<()> {
    // Closing a local wait discharges the entire cancellation obligation.
    // Do not admit work that leaves a remote request or another owner alive.
    let mut nodes = vec![&child.entry];
    nodes.extend(child.blocks.values());
    while let Some(node) = nodes.pop() {
        match node {
            Node::Decide(_, a, b) => nodes.extend([a.as_ref(), b.as_ref()]),
            Node::Exit { .. } => (),
            Node::External(e) => match e.as_ref() {
                External::Complete(_) | External::Transfer(_) | External::Wait { .. } => (),
                External::Match(plan) if !plan.accepts_requests() => (),
                _ => return Err("unsupported child suspension".into()),
            },
            _ => return Err("unsupported child execution".into()),
        }
    }
    Ok(())
}
