//! A serial AwaitMatch freezes input guards and timer slots on registration.
//! Only committed deliveries in the locked registration compete at activation.
use super::*;
use crate::plan::codec::process::{
    AwaitPolicy, AwaitSource, Clause, Disposition, MAX_AWAIT_CLAUSES, MissingTarget,
};
use serde::Serialize;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Selection<T, G> {
    retention: u64,
    branches: Vec<BranchSpec<T, G>>,
}
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct BranchSpec<T, G> {
    id: String,
    priority: i64,
    next: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    family: Option<inbound::Family>,
    source: Source<T, G>,
}
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
enum Source<T, G> {
    Timer(T),
    Signal {
        contract: Target,
        name: String,
        shape: Shape,
        guard: Guard<G>,
    },
}
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
enum Guard<G> {
    Input(G),
    Payload(String),
}
pub(super) type Plan = Selection<usize, Option<usize>>;

impl<T, G> Selection<T, G> {
    // Inbound requests create reply obligations. A protocol signal must
    // never be accepted for a request with a coincidentally identical shape.
    #[cfg(feature = "databases")]
    pub(super) fn signal_layouts<'a>(&'a self, id: &'a Target) -> impl Iterator<Item = &'a Shape> {
        self.branches.iter().filter_map(move |b| match &b.source {
            Source::Signal {
                contract, shape, ..
            } if b.family.is_none() && contract == id => Some(shape),
            _ => None,
        })
    }
}

impl Plan {
    pub(super) fn prepare(input: &Shape, clauses: Vec<Clause>, policy: AwaitPolicy) -> Check<Self> {
        if clauses.len() > MAX_AWAIT_CLAUSES
            || !(1..=86_400_000).contains(&policy.retention_ms)
            || policy.late != Disposition::Reject
            || policy.stale != Disposition::Reject
            || policy.duplicate != Disposition::ReusePrior
            || policy.missing != MissingTarget::Reject
        {
            return Err("unsupported await bounds or disposition policy".into());
        }
        let mut ids = BTreeSet::new();
        let mut branches = Vec::new();
        let mut timer = false;
        for c in clauses {
            if c.id.trim().is_empty() || !ids.insert(c.id.clone()) || c.next.output.is_some() {
                return Err("invalid await clause identity or continuation".into());
            }
            let (raw, family) = match c.source {
                AwaitSource::Inbound {
                    input,
                    payload,
                    guard,
                    ticket,
                    responses,
                } => {
                    let family = inbound::Family::prepare(ticket, input.schema.clone(), responses)?;
                    (
                        AwaitSource::Signal {
                            input,
                            payload,
                            guard,
                        },
                        Some(family),
                    )
                }
                other => (other, None),
            };
            let source = match raw {
                AwaitSource::Timer { due_at } => {
                    timer = true;
                    Source::Timer(waits::deadline(input, due_at)?)
                }
                AwaitSource::Signal {
                    input: binding,
                    payload: shape,
                    guard,
                } => {
                    let contract = binding.schema;
                    super::super::check_target(&contract)?;
                    shape.validate_reply(1)?;
                    let guard = if let Some(path) = guard {
                        let [field] = path.fields.as_slice() else {
                            return Err("expected direct signal guard".into());
                        };
                        if path.binding == "input" {
                            let (slot, kind) = input.resolve(field)?;
                            expect(kind, Kind::Flag)?;
                            Guard::Input(Some(slot))
                        } else if path.binding == binding.name {
                            expect(shape.resolve(field)?.1, Kind::Flag)?;
                            Guard::Payload(field.clone())
                        } else {
                            return Err("unknown signal guard binding".into());
                        }
                    } else {
                        Guard::Input(None)
                    };
                    Source::Signal {
                        contract,
                        name: binding.name,
                        shape,
                        guard,
                    }
                }
                _ => return Err("unsupported interaction in typed wait".into()),
            };
            branches.push(BranchSpec {
                id: c.id,
                priority: c.priority.try_into().map_err(|_| "invalid priority")?,
                next: c.next.target,
                family,
                source,
            });
        }
        if !timer {
            return Err("await requires a deadline".into());
        }
        Ok(Self {
            retention: policy.retention_ms,
            branches,
        })
    }

    pub(super) fn link(
        &self,
        available: &Environment,
        catalog: &mut inbound::Catalog,
        mut follow: impl FnMut(&str, Environment) -> Check<()>,
    ) -> Check<()> {
        for branch in &self.branches {
            let mut env = available.clone();
            if let Some(f) = &branch.family {
                env.obligations
                    .insert(f.ticket.clone(), inbound::Obligation::declared(f));
            }
            if let Source::Signal {
                contract,
                name,
                shape,
                ..
            } = &branch.source
            {
                catalog.register(contract, shape, branch.family.as_ref())?;
                env.bind(name, &Kind::Object(Box::new(shape.clone())), None, ())?;
            }
            follow(&branch.next, env)?;
        }
        Ok(())
    }
}

#[cfg(all(feature = "databases", unix))]
mod runtime {
    use super::*;
    use crate::plan::codec::process::MAX_AWAIT_DELIVERIES;
    pub(crate) type Bound = Selection<i64, bool>;

    impl Plan {
        pub(in super::super) fn freeze(&self, input: &Row) -> Bound {
            let branches = self
                .branches
                .iter()
                .map(|b| BranchSpec {
                    id: b.id.clone(),
                    priority: b.priority,
                    next: b.next.clone(),
                    family: b.family.clone(),
                    source: match &b.source {
                        Source::Timer(slot) => {
                            let Value::Integer(at) = input[*slot] else {
                                unreachable!()
                            };
                            Source::Timer(at)
                        }
                        Source::Signal {
                            contract,
                            name,
                            shape,
                            guard,
                        } => Source::Signal {
                            contract: contract.clone(),
                            name: name.clone(),
                            shape: shape.clone(),
                            guard: match guard {
                                Guard::Input(slot) => Guard::Input(
                                    slot.is_none_or(|i| matches!(input[i], Value::Flag(true))),
                                ),
                                Guard::Payload(field) => Guard::Payload(field.clone()),
                            },
                        },
                    },
                })
                .collect();
            Bound {
                retention: self.retention,
                branches,
            }
        }
    }
    #[derive(Debug, Serialize, Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Delivery {
        id: String,
        contract: Target,
        payload: Json,
        at: i64,
    }
    #[derive(Debug, PartialEq, Eq, Serialize, Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Winner {
        at: i64,
        clause: String,
        emission: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        ticket: Option<String>,
    }
    #[derive(Debug, Default, Serialize, Deserialize)]
    #[serde(deny_unknown_fields)]
    pub(crate) struct Snapshot {
        deliveries: Vec<Delivery>,
        winner: Option<Winner>,
    }

    impl Snapshot {
        pub(crate) fn settled(&self) -> bool {
            self.winner.is_some()
        }
    }
    impl Delivery {
        fn eligible(&self, b: &BranchSpec<i64, bool>) -> Check<bool> {
            let Source::Signal {
                contract,
                shape,
                guard,
                ..
            } = &b.source
            else {
                return Ok(false);
            };
            if self.contract != *contract {
                return Ok(false);
            }
            shape.decode_reply(&self.payload)?;
            Ok(match guard {
                Guard::Input(value) => *value,
                Guard::Payload(field) => self.payload[field] == true,
            })
        }
    }

    impl Bound {
        pub(crate) fn destinations(
            &self,
        ) -> impl Iterator<Item = (&str, (&str, u64), &Shape, bool)> {
            self.branches.iter().filter_map(|b| match &b.source {
                Source::Timer(_) => None,
                Source::Signal {
                    contract, shape, ..
                } => Some((
                    b.id.as_str(),
                    contract.effect_contract(),
                    shape,
                    b.family.is_some(),
                )),
            })
        }

        // A one-way sender cannot accidentally accept a request obligation.
        pub(crate) fn accepts_signal(&self, signal: &Signal) -> bool {
            self.signal_layouts(&signal.contract)
                .any(|s| s == &signal.shape)
        }

        pub(crate) fn due(&self) -> i64 {
            self.branches
                .iter()
                .filter_map(|b| match b.source {
                    Source::Timer(t) => Some(t),
                    _ => None,
                })
                .min()
                .expect("mandatory timer")
        }
        pub(in super::super) fn deadlines(
            &self,
            earliest: i64,
            mut follow: impl FnMut(&str, i64),
        ) -> Check<i64> {
            let mut latest = earliest;
            for b in &self.branches {
                let lower = if let Source::Timer(at) = b.source {
                    if at < earliest {
                        return Err("invalid await deadline".into());
                    }
                    latest = latest.max(at);
                    at
                } else {
                    earliest
                };
                follow(&b.next, lower);
            }
            Ok(latest)
        }

        pub(crate) fn deliver(
            &self,
            s: &mut Snapshot,
            at: i64,
            contract: (&str, u64),
            id: &str,
            payload: Json,
        ) -> Check<&'static str> {
            let delivery = Delivery {
                id: id.into(),
                contract: Target {
                    id: contract.0.into(),
                    revision: contract.1,
                },
                payload,
                at,
            };
            if let Some(prior) = s.deliveries.iter().find(|d| d.id == id) {
                if prior.contract != delivery.contract
                    || prior.payload != delivery.payload
                    || at < prior.at
                    || at
                        > s.winner
                            .as_ref()
                            .map_or(prior.at, |w| w.at)
                            .saturating_add_unsigned(self.retention)
                {
                    return Err("conflicting or expired delivery".into());
                }
                return Ok(match &s.winner {
                    None => "buffered",
                    Some(w) if w.emission.as_deref() == Some(id) => "consumed",
                    Some(_) => "superseded",
                });
            }
            if s.winner.is_some() || s.deliveries.len() >= MAX_AWAIT_DELIVERIES {
                return Err("closed or full registration".into());
            }
            for b in &self.branches {
                if delivery.eligible(b)? {
                    s.deliveries.push(delivery);
                    return Ok("buffered");
                }
            }
            Err("unknown contract or stale delivery".into())
        }

        // StringComparer.Ordinal compares UTF-16 code units, including surrogate pairs.
        fn choose(&self, s: &Snapshot, at: i64) -> Check<Winner> {
            if s.deliveries.len() > MAX_AWAIT_DELIVERIES || at <= 0 {
                return Err("invalid await snapshot".into());
            }
            let mut candidates = Vec::new();
            for b in &self.branches {
                if matches!(b.source,Source::Timer(t) if t<=at) {
                    candidates.push((b, None))
                }
            }
            let mut seen = BTreeSet::new();
            for d in &s.deliveries {
                if d.at <= 0
                    || d.at > at
                    || d.id.trim().is_empty()
                    || d.id.len() > 256
                    || !seen.insert(&d.id)
                {
                    return Err("invalid buffered emission".into());
                }
                let before = candidates.len();
                for b in &self.branches {
                    if d.eligible(b)? {
                        candidates.push((b, Some(d.id.as_str())))
                    }
                }
                if before == candidates.len() {
                    return Err("ineligible buffered emission".into());
                }
            }
            let (branch, id) = candidates
                .into_iter()
                .min_by(|(a, x), (b, y)| {
                    b.priority
                        .cmp(&a.priority)
                        .then_with(|| a.id.encode_utf16().cmp(b.id.encode_utf16()))
                        .then_with(|| {
                            x.unwrap_or_default()
                                .encode_utf16()
                                .cmp(y.unwrap_or_default().encode_utf16())
                        })
                })
                .ok_or("no eligible await clause")?;
            Ok(Winner {
                at,
                clause: branch.id.clone(),
                emission: id.map(String::from),
                ticket: branch.family.as_ref().map(|f| f.ticket.clone()),
            })
        }

        pub(crate) fn settle(&self, s: &mut Snapshot, at: i64) -> Check<()> {
            if s.winner.is_some() {
                return Err("already settled".into());
            }
            s.winner = Some(self.choose(s, at)?);
            Ok(())
        }

        pub(in super::super) fn resume(
            &self,
            s: &Snapshot,
            registration: &str,
            previous: Option<i64>,
            env: &mut Environment<Value>,
        ) -> Check<(&str, i64)> {
            let w = s.winner.as_ref().ok_or("unsettled match")?;
            if previous.is_some_and(|t| t > w.at || s.deliveries.iter().any(|d| d.at < t))
                || *w != self.choose(s, w.at)?
            {
                return Err("divergent await winner".into());
            }
            let b = self
                .branches
                .iter()
                .find(|b| b.id == w.clause)
                .ok_or("missing clause")?;
            if let Source::Signal { name, shape, .. } = &b.source {
                let d = s
                    .deliveries
                    .iter()
                    .find(|d| Some(&d.id) == w.emission.as_ref())
                    .ok_or("missing emission")?;
                if let Some(f) = &b.family {
                    env.obligations.insert(
                        f.ticket.clone(),
                        inbound::Obligation::received(f, registration, &d.id),
                    );
                }
                env.bind(
                    name,
                    &Kind::Object(Box::new(shape.clone())),
                    None,
                    shape.decode_reply(&d.payload)?,
                )?;
            }
            Ok((&b.next, w.at))
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        use serde_json::json;

        fn plan() -> Bound {
            let signal = Source::Signal {
                contract: Target {
                    id: "notice".into(),
                    revision: 1,
                },
                name: "body".into(),
                shape: Shape(vec![("ready".into(), Kind::Flag)]),
                guard: Guard::Payload("ready".into()),
            };
            Bound {
                retention: 20,
                branches: vec![
                    BranchSpec {
                        family: None,
                        id: "z".into(),
                        priority: -1,
                        next: "second".into(),
                        source: signal.clone(),
                    },
                    BranchSpec {
                        family: None,
                        id: "a".into(),
                        priority: -1,
                        next: "first".into(),
                        source: signal,
                    },
                    BranchSpec {
                        family: None,
                        id: "timer".into(),
                        priority: 0,
                        next: "timeout".into(),
                        source: Source::Timer(100),
                    },
                ],
            }
        }

        #[test]
        fn ordinal_arbitration_and_inclusive_deadline() {
            let plan = plan();
            let mut s = Snapshot::default();
            assert!(plan.choose(&s, 99).is_err());
            for id in ["\u{e000}", "\u{10000}"] {
                plan.deliver(&mut s, 90, ("notice", 1), id, json!({"ready":true}))
                    .unwrap();
            }
            for _ in 0..2 {
                let w = plan.choose(&s, 99).unwrap();
                assert_eq!(w.clause, "a");
                assert_eq!(w.emission.as_deref(), Some("\u{10000}"));
                assert_eq!(plan.choose(&s, 100).unwrap().clause, "timer");
                s.deliveries.reverse();
            }
        }

        #[test]
        fn full_buffer_accepts_exact_retries_and_replay_rechecks_winner() {
            let plan = plan();
            let mut s = Snapshot::default();
            let retry = |s: &mut Snapshot, at, id: &str| {
                plan.deliver(s, at, ("notice", 1), id, json!({"ready":true}))
            };
            for i in 0..MAX_AWAIT_DELIVERIES {
                retry(&mut s, 80, &i.to_string()).unwrap();
            }
            assert!(retry(&mut s, 80, "excess").is_err());
            assert_eq!(retry(&mut s, 80, "0").unwrap(), "buffered");
            plan.settle(&mut s, 90).unwrap();
            assert_eq!(retry(&mut s, 110, "0").unwrap(), "consumed");
            assert!(retry(&mut s, 111, "0").is_err());
            assert_eq!(
                plan.resume(&s, "reg", None, &mut Environment::default())
                    .unwrap(),
                ("first", 90)
            );
            assert!(
                plan.resume(&s, "reg", Some(91), &mut Environment::default())
                    .is_err()
            );
            s.winner.as_mut().unwrap().emission = Some("1".into());
            assert!(
                plan.resume(&s, "reg", None, &mut Environment::default())
                    .is_err()
            );
        }
    }
}
#[cfg(all(feature = "databases", unix))]
pub(crate) use runtime::{Bound, Snapshot};
