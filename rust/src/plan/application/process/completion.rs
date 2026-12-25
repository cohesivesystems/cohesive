//! A successful record exit has a nominal schema and one immutable source.
//! Nested data uses the same bounded codec as structured replies.
use super::*;
#[cfg(all(feature = "databases", unix))]
use crate::plan::expressions::Read;
use crate::plan::{
    codec::process::{PolicyValue, Response},
    expressions::Field,
};
use std::sync::OnceLock;

enum Projection {
    Scalar(Box<Formula>),
    Nested(Vec<String>, OnceLock<Vec<usize>>),
}

impl Projection {
    fn compile(field: PolicyValue) -> Check<Self> {
        match field.computed {
            Some(expr) if field.binding == "input" && field.fields.is_empty() => {
                Ok(Self::Scalar(Box::new(Formula::new(expr))))
            }
            None if field.binding != "input" && !field.fields.is_empty() => {
                let mut names = vec![field.binding];
                names.extend(field.fields);
                Ok(Self::Nested(names, OnceLock::new()))
            }
            _ => Err("invalid child result projection".into()),
        }
    }
}

pub(super) struct Completion {
    pub response: Response,
    source: Option<String>,
    fields: Vec<Projection>,
}

impl Completion {
    pub(super) fn compile(
        response: Response,
        source: Option<String>,
        arguments: Vec<(String, PolicyValue)>,
    ) -> Check<Self> {
        super::super::check_target(&response.contract)?;
        response.payload.validate_reply(1)?;
        if match &source {
            Some(name) => !valid_id(name) || !arguments.is_empty(),
            None => !response
                .payload
                .0
                .iter()
                .map(|f| &f.0)
                .eq(arguments.iter().map(|f| &f.0)),
        } {
            return Err("expected one exact child result source".into());
        }
        Ok(Self {
            response,
            source,
            fields: arguments
                .into_iter()
                .map(|(_, field)| Projection::compile(field))
                .collect::<Check<_>>()?,
        })
    }

    pub(super) fn link(&self, input: &Shape, env: &Environment) -> Check<()> {
        let shape = &self.response.payload;
        if let Some(name) = &self.source {
            return expect(
                env.resolve(name)?.0.clone(),
                Kind::Object(Box::new(shape.clone())),
            );
        }
        for (formula, (_, kind)) in self.fields.iter().zip(&shape.0) {
            match formula {
                Projection::Scalar(f) => f.link(env, input, kind.clone())?,
                Projection::Nested(names, slot) => {
                    if !matches!(kind, Kind::Object(_) | Kind::Collection(_)) {
                        return Err("expected structured result field".into());
                    }
                    let (path, actual) = names.clone().resolve(&env.layout)?;
                    expect(actual, kind.clone())?;
                    slot.set(path).map_err(|_| "shared result projection")?;
                }
            }
        }
        Ok(())
    }

    #[cfg(all(feature = "databases", unix))]
    pub(super) fn evaluate(&self, input: &Row, env: &Environment<Value>) -> Check<Json> {
        let shape = &self.response.payload;
        let projected;
        let row = if let Some(name) = &self.source {
            let Value::Object(row) = env.resolve(name)?.2 else {
                return Err("expected child record".into());
            };
            row
        } else {
            projected = self
                .fields
                .iter()
                .map(|field| match field {
                    Projection::Scalar(f) => f.eval(env.row(), input),
                    Projection::Nested(_, slot) => Ok(slot
                        .get()
                        .ok_or("unlinked child result field")?
                        .read(env.row())
                        .clone()),
                })
                .collect::<Check<Row>>()?;
            &projected
        };
        let payload = inbound::record(shape, row)?;
        shape.decode_reply(&payload)?;
        Ok(payload)
    }
}

impl Prepared {
    // Inspect every exit, including branches that are never selected in tests.
    // Failure exits never participate in the successful result contract.
    pub(in crate::plan::application) fn record_result(&self) -> Check<Option<(&Target, &Shape)>> {
        let mut result = None;
        let mut plain = false;
        let mut nodes = vec![&self.entry];
        nodes.extend(self.blocks.values());
        while let Some(node) = nodes.pop() {
            match node {
                Node::Decide(_, a, b) => nodes.extend([a.as_ref(), b.as_ref()]),
                Node::Exit { failed: false, .. } => plain = true,
                Node::External(e) => {
                    if let External::Complete(plan) = e.as_ref() {
                        let schema = (&plan.response.contract, &plan.response.payload);
                        if result.replace(schema).is_some_and(|old| old != schema) {
                            return Err("conflicting child result schemas".into());
                        }
                    }
                }
                _ => (),
            }
        }
        if result.is_some() && plain {
            return Err("missing structured child result on a successful exit".into());
        }
        Ok(result)
    }
}
