//! The local adapter admits only waits it can settle from explicit observations.
//! Labels come from the linked artifact. Input slots become absolute times
//! when a child suspends, so replay never consults a clock or a signal source.
use super::{Check, Kind, Node, Prepared, Row, Shape, Target, Test, Value, expect};
use crate::plan::application::check_target;
use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;

use crate::plan::codec::process::{
    AwaitPolicy, AwaitSource, Clause, Continuation, Disposition, MissingTarget, ValuePath,
};

// The process codec represents richer scheduling contracts than the local
// child runner. Reject any work the runner cannot perform before journaling.
fn target(edge: Continuation) -> Check<String> {
    if edge.output.is_some() {
        return Err("child wait cannot produce a continuation binding".into());
    }
    Ok(edge.target)
}

fn deadline(input: &Shape, path: ValuePath) -> Check<usize> {
    let [field] = path.fields.as_slice() else {
        return Err("expected a direct child deadline field".into());
    };
    if path.binding != "input" {
        return Err("expected child deadline in input".into());
    }
    let (slot, kind) = input.resolve(field)?;
    expect(kind, Kind::Integer)?;
    Ok(slot)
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
    pub(super) fn checkpoint(edge: Continuation) -> Check<Self> {
        Ok(Self::Checkpoint {
            next: target(edge)?,
        })
    }

    pub(super) fn timer(input: &Shape, path: ValuePath, edge: Continuation) -> Check<Self> {
        Ok(Self::Timer {
            due_at: deadline(input, path)?,
            next: target(edge)?,
        })
    }

    pub(super) fn signal(input: &Shape, clauses: Vec<Clause>, policy: AwaitPolicy) -> Check<Self> {
        let [delivery, timeout]: [Clause; 2] = clauses
            .try_into()
            .map_err(|_| "expected exactly two child wait clauses")?;
        let (
            AwaitSource::Interaction {
                contract,
                input: binding,
                guard: None,
                obligation: None,
            },
            AwaitSource::Timer { due_at },
        ) = (delivery.source, timeout.source)
        else {
            return Err("expected unguarded child signal followed by deadline".into());
        };
        check_target(&contract)?;
        if delivery.id != "delivery"
            || timeout.id != "deadline"
            || delivery.priority < 0
            || timeout.priority > i128::from(u64::MAX)
            || delivery.priority >= timeout.priority
            || binding.schema != contract
            || binding.name.trim().is_empty()
            || binding.name == "input"
            || policy.retention_ms == 0
            || policy.late != Disposition::Reject
            || policy.stale != Disposition::Reject
            || policy.duplicate != Disposition::ReusePrior
            || policy.missing != MissingTarget::Reject
        {
            return Err("unsupported child signal binding or wait policy".into());
        }
        Ok(Self::Signal {
            contract,
            due_at: deadline(input, due_at)?,
            retention_ms: policy.retention_ms,
            received: target(delivery.next)?,
            expired: target(timeout.next)?,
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
    // Match Effect.resumeWait. An ineligible observation selects no edge.
    // The journal decides how to report that to a delivery client.
    pub(crate) fn resume(&self, previous: Option<i64>, observation: &Observation) -> Option<&str> {
        if previous
            .zip(observation.at())
            .is_some_and(|(prior, at)| at < prior)
        {
            return None;
        }
        match (self, observation) {
            (Self::Checkpoint { next }, Observation::Continue) => Some(next),
            (Self::Timer { due_at, next }, Observation::Clock(at)) if at >= due_at => Some(next),
            (
                Self::Signal {
                    due_at, expired, ..
                },
                Observation::Clock(at),
            ) if at >= due_at => Some(expired),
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
            ) if actual == contract && at <= due_at => Some(received),
            _ => None,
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_continue_crosses_a_checkpoint_and_only_a_due_clock_crosses_a_timer() {
        let cut = Wait::Checkpoint {
            next: "open".into(),
        };
        assert_eq!(cut.resume(Some(12), &Observation::Continue), Some("open"));
        assert_eq!(cut.resume(None, &Observation::Clock(12)), None);
        let timer = Wait::Timer {
            due_at: 10,
            next: "scan".into(),
        };
        assert_eq!(timer.resume(None, &Observation::Continue), None);
        assert_eq!(timer.resume(None, &Observation::Clock(9)), None);
        assert_eq!(timer.resume(None, &Observation::Clock(10)), Some("scan"));
        assert_eq!(timer.resume(Some(12), &Observation::Clock(11)), None);
    }

    #[test]
    fn first_eligible_signal_or_clock_wins_at_the_deadline() {
        let contract = |revision| Target {
            id: "scan".into(),
            revision,
        };
        let wait = Wait::Signal {
            contract: contract(1),
            due_at: 20,
            retention_ms: 1,
            received: "yes".into(),
            expired: "no".into(),
        };
        let scan = |revision, at| Observation::Delivered {
            contract: contract(revision),
            at,
        };
        assert_eq!(wait.resume(Some(20), &scan(1, 20)), Some("yes"));
        assert_eq!(wait.resume(Some(20), &scan(1, 19)), None);
        assert_eq!(wait.resume(None, &scan(1, 21)), None);
        assert_eq!(wait.resume(None, &scan(2, 20)), None);
        assert_eq!(wait.resume(None, &Observation::Clock(19)), None);
        assert_eq!(wait.resume(Some(20), &Observation::Clock(20)), Some("no"));
        assert_eq!(wait.resume(Some(21), &Observation::Clock(20)), None);
    }
}
