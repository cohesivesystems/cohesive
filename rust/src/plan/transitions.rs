//! Admission, ordered execution over a snapshot, and candidate decisions.
#[cfg(any(test, not(feature = "host")))]
mod binary;
use super::codec::Status;
use super::{
    Bindings, Catalog, Check, Expr, Kind, Plan, Row, Value, model::check_target,
    runtime::NamedEvent,
};
use serde::Serialize;
use std::collections::BTreeMap;

pub(super) use super::codec::{Body, Emission, Outputs};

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
        match (&spec.event, &spec.events) {
            (Some(shape), None) => shape
                .validate(enums, false)
                .map_err(|e| format!("event: {e}"))?,
            (None, Some(events)) if !events.is_empty() => {
                let mut ids = std::collections::BTreeSet::new();
                for (target, shape) in events {
                    check_target(target)?;
                    if !ids.insert(&target.id) {
                        return Err(format!("duplicate event contract '{}'", target.id));
                    }
                    shape
                        .validate(enums, false)
                        .map_err(|e| format!("event '{}': {e}", target.id))?;
                }
            }
            _ => return Err("expected exactly one event contract form".into()),
        }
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
    entries: Vec<Status>,
) -> Check<Vec<u16>> {
    if entries.len() != outcomes.len() {
        return Err("expected one HTTP response per outcome case in declaration order".into());
    }
    let mut codes = Vec::with_capacity(entries.len());
    for (index, Status(id, code)) in entries.into_iter().enumerate() {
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
                        let shape = spec.event.as_ref().ok_or("expected a named event")?;
                        Emission::Record(self.projection("event", fields, shape)?)
                    }
                    (Emission::Named(target, fields), Some(spec)) => {
                        let (_, shape) = spec
                            .events
                            .iter()
                            .flatten()
                            .find(|(t, _)| t == &target)
                            .ok_or_else(|| {
                            format!("undeclared event '{}@{}'", target.id, target.revision)
                        })?;
                        Emission::Named(target, self.projection("event", fields, shape)?)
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
    Named(NamedEvent<&'a str, BTreeMap<&'a str, Value>>),
}

pub(super) fn payload<'a>(
    fields: &'a [(String, Expr<usize>)],
    x: &Row,
    y: &Row,
) -> Check<BTreeMap<&'a str, Value>> {
    fields
        .iter()
        .map(|(name, expr)| Ok((name.as_str(), expr.eval(x, y)?)))
        .collect()
}

/// A completed domain decision. On rejection, `after` is the input row and
/// emissions are empty. Only an applied decision may replace repository state.
pub(crate) struct Decision<'a, R = Row> {
    pub applied: bool,
    pub after: R,
    emissions: Vec<Event<'a>>,
    outcome: &'a Outcome,
}

impl Plan {
    pub(crate) fn decide<'a>(&'a self, x: &Row, y: &Row) -> Check<Decision<'a>> {
        let result = self.evaluate_into(x, y, x.clone(), |row, slot, value| row[slot] = value)?;
        if result.applied {
            self.check_candidate(&result.after)?;
        }
        Ok(result)
    }

    fn check_candidate(&self, row: &Row) -> Check<()> {
        if !self.safe(row) {
            return Err(format!("{}: candidate violates invariant", self.source));
        }
        Ok(())
    }

    // Both interpreters use the same checks, expression order and emission logic.
    fn evaluate_into<'a, R>(
        &'a self,
        x: &Row,
        y: &Row,
        mut after: R,
        mut set: impl FnMut(&mut R, usize, Value),
    ) -> Check<Decision<'a, R>> {
        if !self.safe(x) {
            return Err("snapshot violates invariant".into());
        }
        for (p, r) in &self.guards {
            if !p.test(x, y)? {
                return Ok(Decision {
                    applied: false,
                    after,
                    emissions: vec![],
                    outcome: &self.outcomes[r],
                });
            }
        }
        // Mirror Lean's Body.run. Writes accumulate in program order, but every
        // expression (including an emission after a write) reads the original x.
        let mut emissions = vec![];
        let mut body = &self.body;
        let outcome = loop {
            body = match body {
                Body::Set(i, v, next) => {
                    set(&mut after, *i, v.eval(x, y)?);
                    next
                }
                Body::Emit(v, next) => {
                    emissions.push(match v {
                        Emission::Text(v) => Event::Text(v.eval(x, y)?),
                        Emission::Record(fields) => Event::Record(payload(fields, x, y)?),
                        Emission::Named(target, fields) => Event::Named(NamedEvent {
                            r#type: &target.id,
                            revision: target.revision,
                            payload: payload(fields, x, y)?,
                        }),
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
        super::runtime::Decision {
            applied: self.applied,
            after: plan.state.object(&self.after),
            emissions: &self.emissions,
            outcome: &self.outcome.wire,
            references: plan.domain.as_ref().map(|d| d.addresses(&self.after)),
        }
    }
}

/// A preview holds the row exclusively until serialization ends. Restoring in
/// reverse also handles several writes to one field and failed candidate checks.
#[cfg(any(test, not(feature = "host")))]
pub(crate) struct Candidate<'r> {
    row: &'r mut Row,
    undo: Vec<(usize, Value)>,
}

#[cfg(any(test, not(feature = "host")))]
impl Drop for Candidate<'_> {
    fn drop(&mut self) {
        for (slot, old) in self.undo.drain(..).rev() {
            self.row[slot] = old;
        }
    }
}

#[cfg(any(test, not(feature = "host")))]
impl Plan {
    pub(crate) fn sparse<'p, 'r>(
        &'p self,
        row: &'r mut Row,
        cmd: &Row,
    ) -> Check<Decision<'p, Candidate<'r>>> {
        let Decision {
            applied,
            after: mut writes,
            emissions,
            outcome,
        } = self.evaluate_into(row, cmd, Vec::new(), |writes, slot, value| {
            writes.push((slot, value))
        })?;
        // All expressions have finished reading the original snapshot.
        for (slot, value) in &mut writes {
            std::mem::swap(&mut row[*slot], value);
        }
        let after = Candidate { row, undo: writes };
        if applied {
            self.check_candidate(after.row)?;
        }
        Ok(Decision {
            applied,
            after,
            emissions,
            outcome,
        })
    }
}

#[cfg(any(test, not(feature = "host")))]
impl Decision<'_, Candidate<'_>> {
    pub(crate) fn delta<'a>(&'a self, plan: &'a Plan) -> impl Serialize + 'a {
        let changes = self.changes(|slot| plan.state.0[slot].0.as_str());
        super::runtime::Delta {
            applied: self.applied,
            changes,
            emissions: &self.emissions,
            outcome: &self.outcome.wire,
            references: plan.domain.as_ref().map(|d| d.addresses(self.after.row)),
        }
    }

    fn changes<K: Ord>(&self, key: impl Fn(usize) -> K) -> BTreeMap<K, &Value> {
        let mut changes = BTreeMap::new();
        // The first old value determines net change, including reversions.
        for (slot, old) in self.after.undo.iter().rev() {
            let name = key(*slot);
            let new = &self.after.row[*slot];
            if new == old {
                changes.remove(&name);
            } else {
                changes.insert(name, new);
            }
        }
        changes
    }
}
