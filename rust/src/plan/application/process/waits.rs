//! The local adapter admits only waits it can settle from explicit observations.
//! Labels come from the linked artifact. Input slots become absolute times
//! when a child suspends, so replay never consults a clock or a signal source.
use super::{Check, Kind, Node, Prepared, Row, Shape, Target, Test, Value, expect};
use crate::plan::application::check_target;
use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;

// Project the supported IR.Process.Effect shapes. Unit fields require null:
// this profile never produces a payload binding or evaluates a signal guard.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Edge {
    target: String,
    #[serde(rename = "output")]
    _output: (),
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Path {
    binding: String,
    fields: [String; 1],
}

impl Path {
    fn slot(self, input: &Shape) -> Check<usize> {
        if self.binding != "input" {
            return Err("expected child deadline in input".into());
        }
        let (slot, kind) = input.resolve(&self.fields[0])?;
        expect(kind, Kind::Integer)?;
        Ok(slot)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Binding {
    name: String,
    schema: Target,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Source {
    Interaction {
        contract: Target,
        input: Binding,
        #[serde(rename = "guard")]
        _guard: (),
        #[serde(rename = "obligation")]
        _obligation: (),
    },
    Timer {
        #[serde(rename = "dueAt")]
        due: Path,
    },
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Clause {
    id: String,
    priority: u64,
    source: Source,
    next: Edge,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Policy {
    retention_ms: std::num::NonZeroU64,
    late: String,
    stale: String,
    duplicate: String,
    missing: String,
}

/// D is an input slot during planning and a recorded millisecond instant
/// during execution. Persisted edges are validated by replay before use.
#[derive(Serialize, Deserialize, PartialEq, Clone)]
#[serde(
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub(crate) enum Wait<D> {
    Checkpoint {
        next: String,
    },
    Timer {
        due_at: D,
        next: String,
    },
    Signal {
        contract: Target,
        due_at: D,
        retention_ms: u64,
        received: String,
        expired: String,
    },
}

impl Wait<usize> {
    pub(super) fn checkpoint(edge: Edge) -> Self {
        Self::Checkpoint { next: edge.target }
    }

    pub(super) fn timer(input: &Shape, path: Path, edge: Edge) -> Check<Self> {
        Ok(Self::Timer {
            due_at: path.slot(input)?,
            next: edge.target,
        })
    }

    pub(super) fn signal(
        input: &Shape,
        [delivery, deadline]: [Clause; 2],
        policy: Policy,
    ) -> Check<Self> {
        let (
            Source::Interaction {
                contract,
                input: binding,
                ..
            },
            Source::Timer { due },
        ) = (delivery.source, deadline.source)
        else {
            return Err("expected child signal followed by deadline".into());
        };
        check_target(&contract)?;
        if delivery.id != "delivery"
            || deadline.id != "deadline"
            || delivery.priority >= deadline.priority
            || binding.schema != contract
            || binding.name.trim().is_empty()
            || binding.name == "input"
            || policy.late != "reject"
            || policy.stale != "reject"
            || policy.duplicate != "reusePriorDisposition"
            || policy.missing != "reject"
        {
            return Err("unsupported child signal binding or wait policy".into());
        }
        Ok(Self::Signal {
            contract,
            due_at: due.slot(input)?,
            retention_ms: policy.retention_ms.get(),
            received: delivery.next.target,
            expired: deadline.next.target,
        })
    }

    pub(super) fn bind(&self, input: &Row) -> Wait<i64> {
        let time = |slot: usize| match input[slot] {
            Value::Integer(at) => at,
            _ => unreachable!("admitted deadline"),
        };
        match self {
            Self::Checkpoint { next } => Wait::Checkpoint { next: next.clone() },
            Self::Timer { due_at, next } => Wait::Timer {
                due_at: time(*due_at),
                next: next.clone(),
            },
            Self::Signal {
                contract,
                due_at,
                retention_ms,
                received,
                expired,
            } => Wait::Signal {
                contract: contract.clone(),
                due_at: time(*due_at),
                retention_ms: *retention_ms,
                received: received.clone(),
                expired: expired.clone(),
            },
        }
    }
}

/// Evidence from the trusted driver. It cannot supply a successor or a result.
#[derive(Serialize, Deserialize, PartialEq, Clone)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) enum Observation {
    Continue,
    Clock(i64),
    Delivered { contract: Target, at: i64 },
}

impl Observation {
    pub(crate) fn at(&self) -> Option<i64> {
        match self {
            Self::Continue => None,
            Self::Clock(at) | Self::Delivered { at, .. } => Some(*at),
        }
    }
}

impl Wait<i64> {
    pub(crate) fn resume(&self, observation: &Observation) -> Check<&str> {
        match (self, observation) {
            (Self::Checkpoint { next }, Observation::Continue) => Ok(next),
            (Self::Timer { due_at, next }, Observation::Clock(at)) if at >= due_at => Ok(next),
            (
                Self::Signal {
                    due_at, expired, ..
                },
                Observation::Clock(at),
            ) if at >= due_at => Ok(expired),
            (
                Self::Signal {
                    due_at,
                    contract,
                    received,
                    ..
                },
                Observation::Delivered {
                    contract: actual,
                    at,
                },
            ) if actual == contract && at <= due_at => Ok(received),
            _ => Err("observation does not match child wait or deadline".into()),
        }
    }
}

impl Prepared {
    // Check every continuation before any entity write. The explicit stack
    // bounds Rust stack use even for a long chain of individually small blocks.
    pub(super) fn check_child(&self) -> Check<()> {
        if self.steps.iter().any(|s| s.key.is_none()) {
            return Err("child requires local tasks".into());
        }
        let mut visiting = BTreeSet::new();
        let mut done = BTreeSet::new();
        let mut stack = vec![(&self.entry, None::<&str>, false)];
        while let Some((node, label, leaving)) = stack.pop() {
            if let Some(label) = label {
                if leaving {
                    visiting.remove(label);
                    done.insert(label);
                    continue;
                }
                if done.contains(label) {
                    continue;
                }
                if !visiting.insert(label) {
                    return Err("cyclic child continuation".into());
                }
                stack.push((node, Some(label), true));
            }
            match node {
                Node::Exit { .. } => (),
                Node::Decide(Test::Task(_) | Test::Predicate(_), yes, no) => {
                    stack.push((yes, None, false));
                    stack.push((no, None, false));
                }
                Node::Wait(wait) => {
                    let (a, b) = match wait.as_ref() {
                        Wait::Checkpoint { next } | Wait::Timer { next, .. } => (next, None),
                        Wait::Signal {
                            received, expired, ..
                        } => (received, Some(expired)),
                    };
                    for label in std::iter::once(a).chain(b) {
                        let block = self.blocks.get(label).ok_or("missing child continuation")?;
                        stack.push((block, Some(label), false));
                    }
                }
                _ => return Err("expected local tasks or supported child waits".into()),
            }
        }
        if done.len() != self.blocks.len() {
            return Err("unreachable child continuation".into());
        }
        Ok(())
    }
}
