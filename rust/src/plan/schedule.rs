//! Execute an acyclic activation table lowered by Lean. State labels are opaque.
//! The adapter owns observation decoding and pending effect envelopes. Only the
//! artifact selects successor states and terminal results.
use super::{Artifact, Catalog, Check, Kind, Object, Shape, expect, valid_id};
use serde::{Deserialize, Serialize};
use serde_json::{Value as Json, json};
use std::collections::BTreeSet;

use super::application::{Target, check_target};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Child {
    process: Target,
    contract: Target,
    returned: String,
    failed: String,
    cancellation: String,
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Deserialize)]
#[serde(rename_all = "camelCase")]
enum Observation {
    Accept,
    Refuse,
    Published,
    Delivered,
    Expired,
    Cancel,
    Cleaned,
    Reconcile,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Table {
    initial: String,
    states: Vec<(String, Vec<(Observation, String)>)>,
    exits: Vec<(String, String)>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Spec {
    workflow: Target,
    source: String,
    input: Shape,
    deadline: String,
    delivery_first: bool,
    retention_ms: u64,
    scope: String,
    request: Target,
    accept: String,
    refuse: String,
    receipt: Target,
    event: Target,
    signal: Target,
    cleanup: Child,
    machine: Table,
}

/// A revision-pinned request, publication and timed interaction schedule.
/// Load once per model. Replay consumes only recorded adapter observations.
pub struct Schedule {
    pub(crate) revision: String,
    spec: Spec,
}

impl Table {
    fn edges(&self, phase: &str) -> &[(Observation, String)] {
        self.states
            .iter()
            .find(|(s, _)| s == phase)
            .map_or(&[], |(_, edges)| edges)
    }

    // The producer emits states in topological order. Require every path to
    // terminate. This also bounds the number of records in a valid journal.
    fn validate(&self) -> Check<()> {
        use Observation::*;
        let mut known = BTreeSet::new();
        for (label, token) in &self.exits {
            if !valid_id(label) || token.is_empty() || !known.insert(label) {
                return Err("invalid schedule exit".into());
            }
        }
        for (name, edges) in self.states.iter().rev() {
            let kinds: BTreeSet<_> = edges.iter().map(|(kind, _)| *kind).collect();
            if !valid_id(name)
                || edges.is_empty()
                || kinds.len() != edges.len()
                || kinds.contains(&Accept) != kinds.contains(&Refuse)
                || kinds.contains(&Delivered) != kinds.contains(&Expired)
                || kinds.contains(&Cleaned) != kinds.contains(&Reconcile)
                || edges.iter().any(|(_, next)| !known.contains(next))
                || !known.insert(name)
            {
                return Err(format!("invalid schedule edges at '{name}'"));
            }
        }
        let mut reachable = BTreeSet::from([&self.initial]);
        for (name, edges) in &self.states {
            if !reachable.contains(name)
                || (name == &self.initial) != edges.iter().any(|(k, _)| *k == Accept)
                || (name == &self.initial && edges.len() != 2)
                || edges
                    .iter()
                    .any(|(k, to)| *k == Refuse && !self.edges(to).is_empty())
            {
                return Err(format!(
                    "invalid schedule entry or unreachable state '{name}'"
                ));
            }
            reachable.extend(edges.iter().map(|(_, next)| next));
        }
        if self.states.is_empty() || reachable != known {
            return Err("incomplete schedule".into());
        }
        Ok(())
    }
}

impl Schedule {
    /// Verify the artifact digest, adapter capabilities, deadline slot and finite graph.
    /// A trusted producer must establish the meaning of external contract IDs.
    ///
    /// # Errors
    /// Returns a diagnostic for malformed or unsupported schedules.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let artifact = Artifact::decode(bytes)?;
        let p: Spec =
            serde_json::from_str(artifact.model.get()).map_err(|e| format!("schedule: {e}"))?;
        for target in [
            &p.workflow,
            &p.request,
            &p.receipt,
            &p.signal,
            &p.event,
            &p.cleanup.contract,
            &p.cleanup.process,
        ] {
            check_target(target)?;
        }
        if p.source.is_empty()
            || p.retention_ms == 0
            || p.scope.is_empty()
            || p.accept.is_empty()
            || p.refuse.is_empty()
            || p.accept == p.refuse
            || p.cleanup.cancellation != "propagate"
            || p.cleanup.returned == p.cleanup.failed
            || p.cleanup.returned.is_empty()
            || p.cleanup.failed.is_empty()
        {
            return Err("invalid scheduled request or cleanup contract".into());
        }
        p.input.validate(&Catalog::new(), false)?;
        expect(p.input.resolve(&p.deadline)?.1, Kind::Integer)?;
        p.machine.validate()?;
        Ok(Self {
            revision: artifact.sha256,
            spec: p,
        })
    }
}

/// One delivery identity belongs to one instance. Reusing it with a different
/// payload is an error. The journal stores inputs, never derived phase labels.
#[derive(Serialize, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub(crate) struct Record {
    pub(crate) id: String,
    action: Action,
}

#[derive(Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Action {
    Start(Object),
    Settle {
        case: String,
        receipt: Option<String>,
    },
    Published,
    Delivered {
        contract: Target,
        at: i64,
    },
    Clock(i64),
    Cancel,
    Finalize(String),
}

impl Schedule {
    pub(crate) fn replay(&self, instance: &str, history: &[Record]) -> Check<Json> {
        use Observation::*;
        let p = &self.spec;
        let mut ids = BTreeSet::new();
        if history.len() > p.machine.states.len() + 1
            || history
                .iter()
                .any(|e| !valid_id(&e.id) || !ids.insert(&e.id))
        {
            return Err("invalid or duplicate observation identity".into());
        }
        let Some((
            Record {
                action: Action::Start(input),
                ..
            },
            rest,
        )) = history.split_first()
        else {
            return Err("expected start as the first observation".into());
        };
        if input.len() != p.input.0.len() {
            return Err("unexpected workflow fields".into());
        }
        p.input.read(input.clone(), &Catalog::new())?;
        let due = input[&p.deadline]
            .as_i64()
            .ok_or("expected integer deadline")?;
        let mut phase = &p.machine.initial;
        let mut receipt = None;
        for record in rest {
            let observation = match &record.action {
                Action::Settle {
                    case,
                    receipt: Some(token),
                } if case == &p.accept && !token.is_empty() => {
                    receipt = Some(token);
                    Accept
                }
                Action::Settle {
                    case,
                    receipt: None,
                } if case == &p.refuse => Refuse,
                Action::Published => Published,
                Action::Delivered { contract, at } if contract == &p.signal => {
                    if *at > due || (*at == due && !p.delivery_first) {
                        return Err("late interaction, submit a clock observation".into());
                    }
                    Delivered
                }
                Action::Clock(at) if *at >= due => Expired,
                Action::Cancel => Cancel,
                Action::Finalize(case) if case == &p.cleanup.returned => Cleaned,
                Action::Finalize(case) if case == &p.cleanup.failed => Reconcile,
                _ => return Err(format!("unsupported observation '{}'", record.id)),
            };
            phase = &p
                .machine
                .edges(phase)
                .iter()
                .find(|(k, _)| *k == observation)
                .ok_or_else(|| format!("observation '{}' unavailable in '{phase}'", record.id))?
                .1;
        }
        let mut pending = vec![];
        let key = |role: &str| format!("{}:{instance}:{role}", self.revision);
        for (k, _) in p.machine.edges(phase) {
            let effect = match k {
                Accept => json!({"key":key("request"),"request":p.request,"input":input,
                    "scope":p.scope,"accept":p.accept,"refuse":p.refuse,"receiptSchema":p.receipt}),
                Published => {
                    json!({"key":key("event"),"event":p.event,"receipt":receipt.ok_or("missing receipt")?})
                }
                Delivered => json!({"key":key("wait"),"signal":p.signal,"dueAt":due,
                    "deliveryFirst":p.delivery_first,"retentionMs":p.retention_ms}),
                Cleaned => {
                    json!({"key":key("cleanup"),"child":p.cleanup.process,"contract":p.cleanup.contract,
                    "receipt":receipt.ok_or("missing receipt")?,"scope":p.scope,
                    "returned":p.cleanup.returned,"failed":p.cleanup.failed})
                }
                Refuse | Expired | Cancel | Reconcile => continue,
            };
            pending.push(effect);
        }
        let outcome = p
            .machine
            .exits
            .iter()
            .find(|(s, _)| s == phase)
            .map(|(_, v)| v);
        Ok(
            json!({"revision":self.revision,"workflow":p.workflow,"instance":instance,
            "phase":phase,"outcome":outcome,"pending":pending,"version":history.len()}),
        )
    }
}
