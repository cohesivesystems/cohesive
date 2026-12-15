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

// An ordinal belongs to this plan only. Endpoints bind status codes to it
// once at admission. Workflows and JSON Lines use the domain decision directly.
pub(super) struct Outcome {
    pub(super) wire: String,
    pub(super) index: usize,
}

pub(super) fn outcomes(
    outputs: Option<&Outputs>,
    text: Option<&[String]>,
    enums: &Catalog,
) -> Check<BTreeMap<String, Outcome>> {
    let mut result = BTreeMap::new();
    if outputs.is_some() == text.is_some() {
        return Err("expected exactly one output contract".into());
    }
    if let Some(spec) = outputs {
        spec.event
            .validate(enums, false)
            .map_err(|e| format!("event: {e}"))?;
        let schema = enums
            .get(&spec.outcome)
            .ok_or_else(|| format!("unknown outcome enum '{}'", spec.outcome))?;
        for (index, (id, wire)) in schema.cases.iter().enumerate() {
            result.insert(
                id.clone(),
                Outcome {
                    wire: wire.clone(),
                    index,
                },
            );
        }
    } else if let Some(cases) = text {
        // The command owns its vocabulary even without a public endpoint.
        for (index, id) in cases.iter().enumerate() {
            if result
                .insert(
                    id.clone(),
                    Outcome {
                        wire: id.clone(),
                        index,
                    },
                )
                .is_some()
            {
                return Err(format!("duplicate text outcome '{id}'"));
            }
        }
    }
    Ok(result)
}

// Validate the entire contract, including cases unreachable in this revision.
pub(super) fn statuses(
    outcomes: &BTreeMap<String, Outcome>,
    entries: Vec<(String, u16)>,
) -> Check<Vec<u16>> {
    if entries.len() != outcomes.len() {
        return Err("expected one HTTP response per outcome case in declaration order".into());
    }
    let mut codes = Vec::with_capacity(entries.len());
    for (index, (id, code)) in entries.into_iter().enumerate() {
        if outcomes.get(&id).map(|o| o.index) != Some(index) {
            return Err(format!(
                "expected one HTTP response per outcome case in declaration order, got '{id}' at {index}"
            ));
        }
        if !(200..600).contains(&code) || matches!(code, 204 | 205 | 304) {
            return Err(format!("invalid or duplicate response '{id}' ({code})"));
        }
        codes.push(code);
    }
    Ok(codes)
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
        outcomes: &BTreeMap<String, Outcome>,
        domain: Option<&super::entities::Prepared>,
        outputs: Option<&Outputs>,
    ) -> Check<Body<usize>> {
        use Body::*;
        let next = |rest: Box<_>| self.body(*rest, outcomes, domain, outputs).map(Box::new);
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
                check_outcome(&r, outcomes)?;
                Ret(r)
            }
        })
    }
}
pub(super) fn check_outcome(r: &str, outcomes: &BTreeMap<String, Outcome>) -> Check<()> {
    if outcomes.contains_key(r) {
        Ok(())
    } else {
        Err(format!("undeclared outcome '{r}'"))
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
    outcome: &'a Outcome,
}

impl Plan {
    pub(crate) fn decide<'a>(&'a self, x: &Row, y: &Row) -> Check<Decision<'a>> {
        if !self.safe(x) {
            return Err("snapshot violates invariant".into());
        }
        for (p, r) in &self.guards {
            if !p.test(x, y)? {
                return Ok(Decision {
                    applied: false,
                    after: x.clone(),
                    emissions: vec![],
                    outcome: &self.outcomes[r],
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
                Body::Ret(r) => break &self.outcomes[r],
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

impl<'p> Decision<'p> {
    #[cfg(feature = "host")]
    pub(crate) fn outcome_index(&self) -> usize {
        self.outcome.index
    }

    #[cfg(feature = "host")]
    pub(crate) fn outcome(&self) -> &'p str {
        &self.outcome.wire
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
