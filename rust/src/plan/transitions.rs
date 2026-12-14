//! Admission, ordered execution over a snapshot, and candidate decisions.
use super::{Bindings, Catalog, Check, Expr, Kind, Plan, Row, Shape, Value};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// Command fields use the existing input contract. These are the v6+ output contracts.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Outputs {
    pub(super) event: Shape,
    pub(super) outcome: String,
}

pub(super) struct Response {
    pub(super) wire: String,
    #[cfg(feature = "host")]
    pub(super) code: u16,
}

// Check the full catalog, including cases unreachable in this revision of the body.
pub(super) fn responses(
    outputs: Option<&Outputs>,
    entries: Vec<(String, u16)>,
    enums: &Catalog,
) -> Check<BTreeMap<String, Response>> {
    let schema = if let Some(spec) = outputs {
        spec.event
            .validate(enums, false)
            .map_err(|e| format!("event: {e}"))?;
        let schema = enums
            .get(&spec.outcome)
            .ok_or_else(|| format!("unknown outcome enum '{}'", spec.outcome))?;
        if schema.cases.len() != entries.len() {
            return Err(format!(
                "expected one HTTP response per '{}' case in declaration order",
                schema.id
            ));
        }
        Some(schema)
    } else {
        None
    };
    let mut result = BTreeMap::new();
    for (index, (id, code)) in entries.into_iter().enumerate() {
        let wire = match schema {
            Some(schema) => {
                let (expected, wire) = &schema.cases[index];
                if &id != expected {
                    return Err(format!(
                        "expected one HTTP response per '{}' case in declaration order, expected '{expected}' at {index}, got '{id}'",
                        schema.id
                    ));
                }
                wire.clone()
            }
            None => id.clone(),
        };
        if !(200..600).contains(&code)
            || matches!(code, 204 | 205 | 304)
            || result
                .insert(
                    id.clone(),
                    Response {
                        wire,
                        #[cfg(feature = "host")]
                        code,
                    },
                )
                .is_some()
        {
            return Err(format!("invalid or duplicate response '{id}' ({code})"));
        }
    }
    Ok(result)
}

#[derive(Deserialize)]
#[serde(untagged)]
pub(super) enum Emission<F> {
    Text(Expr<F>),
    Record(Vec<(String, Expr<F>)>),
}

#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
pub(super) enum Body<F> {
    Set(F, Expr<F>, Box<Self>),
    Emit(Emission<F>, Box<Self>),
    Branch(Expr<F>, Box<Self>, Box<Self>),
    Ret(String),
}

impl Bindings<'_> {
    pub(super) fn body(
        &self,
        b: Body<String>,
        responses: &BTreeMap<String, Response>,
        domain: Option<&super::entities::Prepared>,
        outputs: Option<&Outputs>,
    ) -> Check<Body<usize>> {
        use Body::*;
        let next = |rest: Box<_>| self.body(*rest, responses, domain, outputs).map(Box::new);
        Ok(match b {
            Set(name, v, rest) => {
                let (slot, k) = self.state.resolve(&name)?;
                if domain.is_some_and(|d| d.is_key(slot)) {
                    return Err(format!("cannot write key field '{name}'"));
                }
                Set(slot, self.checked(v, k)?, next(rest)?)
            }
            Emit(v, rest) => {
                let event = match (v, outputs) {
                    (Emission::Text(expr), None) => Emission::Text(self.checked(expr, Kind::Text)?),
                    (Emission::Record(fields), Some(spec)) => {
                        if fields.len() != spec.event.0.len() {
                            return Err("event field count does not match contract".into());
                        }
                        let mut bound = Vec::with_capacity(fields.len());
                        for ((name, expr), (expected, kind)) in
                            fields.into_iter().zip(&spec.event.0)
                        {
                            if &name != expected {
                                return Err(format!(
                                    "event: expected field '{expected}', got '{name}'"
                                ));
                            }
                            let expr = self
                                .checked(expr, kind.clone())
                                .map_err(|e| format!("event.{name}: {e}"))?;
                            bound.push((name, expr));
                        }
                        Emission::Record(bound)
                    }
                    _ => return Err("emission does not match event contract".into()),
                };
                Emit(event, next(rest)?)
            }
            Branch(p, a, b) => Branch(self.checked(p, Kind::Flag)?, next(a)?, next(b)?),
            Ret(r) => {
                check_outcome(&r, responses)?;
                Ret(r)
            }
        })
    }
}
pub(super) fn check_outcome(r: &str, status: &BTreeMap<String, Response>) -> Check<()> {
    if status.contains_key(r) {
        Ok(())
    } else {
        Err(format!("missing HTTP mapping for '{r}'"))
    }
}
#[derive(Serialize)]
#[serde(untagged)]
enum Event<'a> {
    Text(Value),
    Record(BTreeMap<&'a str, Value>),
}

/// A completed domain decision. On rejection, `after` is the input row and
/// emissions are empty. Only an applied decision may replace repository state.
pub(crate) struct Decision<'a> {
    pub applied: bool,
    pub after: Row,
    emissions: Vec<Event<'a>>,
    outcome: &'a Response,
}

impl Plan {
    pub(crate) fn decide<'a>(&'a self, x: &Row, y: &Row) -> Check<Decision<'a>> {
        for (p, r) in &self.guards {
            if !p.test(x, y)? {
                return Ok(Decision {
                    applied: false,
                    after: x.clone(),
                    emissions: vec![],
                    outcome: &self.responses[r],
                });
            }
        }
        // Mirror Lean's Body.run. Writes accumulate in program order, but every
        // expression (including an emission after a write) reads the original x.
        let mut after = x.clone();
        let mut emissions = vec![];
        let mut body = &self.body;
        let outcome = loop {
            body = match body {
                Body::Set(i, v, next) => {
                    after[*i] = v.eval(x, y)?;
                    next
                }
                Body::Emit(v, next) => {
                    emissions.push(match v {
                        Emission::Text(v) => Event::Text(v.eval(x, y)?),
                        Emission::Record(fields) => Event::Record(
                            fields
                                .iter()
                                .map(|(name, expr)| Ok((name.as_str(), expr.eval(x, y)?)))
                                .collect::<Check<_>>()?,
                        ),
                    });
                    next
                }
                Body::Branch(p, a, b) => {
                    if p.test(x, y)? {
                        a
                    } else {
                        b
                    }
                }
                Body::Ret(r) => break &self.responses[r],
            };
        };
        if !self.safe(&after) {
            return Err(format!("{}: candidate violates invariant", self.source));
        }
        Ok(Decision {
            applied: true,
            after,
            emissions,
            outcome,
        })
    }
}

impl Decision<'_> {
    #[cfg(feature = "host")]
    pub(crate) fn status(&self) -> u16 {
        self.outcome.code
    }

    pub(crate) fn response<'a>(&'a self, plan: &'a Plan) -> impl Serialize + 'a {
        #[derive(Serialize)]
        struct ResultBody<'a> {
            applied: bool,
            after: BTreeMap<&'a str, &'a Value>,
            emissions: &'a [Event<'a>],
            outcome: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            references: Option<BTreeMap<&'a str, super::entities::Address<'a>>>,
        }

        ResultBody {
            applied: self.applied,
            after: plan.state.object(&self.after),
            emissions: &self.emissions,
            outcome: &self.outcome.wire,
            references: plan.domain.as_ref().map(|d| d.addresses(&self.after)),
        }
    }
}
