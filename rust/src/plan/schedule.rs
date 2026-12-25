//! Execute an acyclic activation table lowered by Lean. State labels are opaque.
//! The adapter owns observation decoding and pending effect envelopes. Only the
//! artifact selects successor states and terminal results.
use super::{
    Artifact, Catalog, Check, Kind,
    application::check_target,
    codec::process::{EffectPolicy, Observation, Ownership, Spec, Table},
    expect,
    journal::{Action, Pending, Record, ScheduleStatus},
    valid_id,
};
use std::collections::BTreeSet;

/// A revision-pinned request, publication and timed interaction schedule.
/// Load once per model. Replay consumes only recorded adapter observations.
pub struct Schedule {
    pub(crate) revision: String,
    pub(super) spec: Spec,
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
            || p.cleanup.cancellation != Ownership::Propagate
            || p.cleanup.returned == p.cleanup.failed
            || p.cleanup.returned.is_empty()
            || p.cleanup.failed.is_empty()
        {
            return Err("invalid scheduled request or cleanup contract".into());
        }
        p.input.validate(&Catalog::new(), false)?;
        expect(p.input.resolve(&p.deadline)?.1, Kind::Integer)?;
        p.machine.validate()?;
        if let Some(roles) = &p.effects {
            for policy in [&roles.request, &roles.publication, &roles.compensation] {
                policy.validate()?;
            }
        }
        Ok(Self {
            revision: artifact.sha256,
            spec: p,
        })
    }
}

impl Schedule {
    pub(crate) fn replay(&self, instance: &str, history: &[Record]) -> Check<ScheduleStatus> {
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
                Accept => Pending::Request {
                    key: key("request"),
                    request: p.request.clone(),
                    input: input.clone(),
                    scope: p.scope.clone(),
                    accept: p.accept.clone(),
                    refuse: p.refuse.clone(),
                    receipt_schema: p.receipt.clone(),
                    reply: None,
                },
                Published => Pending::Event {
                    key: key("event"),
                    event: p.event.clone(),
                    receipt: receipt.ok_or("missing receipt")?.clone(),
                },
                Delivered => Pending::Signal {
                    key: key("wait"),
                    signal: p.signal.clone(),
                    due_at: due,
                    delivery_first: p.delivery_first,
                    retention_ms: p.retention_ms,
                },
                Cleaned => Pending::Child {
                    key: key("cleanup"),
                    child: p.cleanup.process.clone(),
                    contract: p.cleanup.contract.clone(),
                    receipt: receipt.ok_or("missing receipt")?.clone(),
                    scope: p.scope.clone(),
                    returned: p.cleanup.returned.clone(),
                    failed: p.cleanup.failed.clone(),
                },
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
        Ok(ScheduleStatus {
            revision: self.revision.clone(),
            workflow: p.workflow.clone(),
            instance: instance.into(),
            phase: phase.clone(),
            outcome: outcome.cloned(),
            pending,
            version: history.len(),
        })
    }
}

#[cfg(all(feature = "databases", unix))]
impl Schedule {
    // Only source location and a forward workflow version may change.
    pub(crate) fn permits_upgrade(&self, next: &Self) -> bool {
        if self.spec.workflow.revision >= next.spec.workflow.revision {
            return false;
        }
        let Ok(mut old) = serde_json::to_value(&self.spec) else {
            return false;
        };
        old["workflow"]["revision"] = next.spec.workflow.revision.into();
        old["source"] = next.spec.source.clone().into();
        serde_json::to_value(&next.spec).is_ok_and(|new| old == new)
    }
}

impl EffectPolicy {
    pub(crate) fn validate(&self) -> Check<()> {
        if !(1..=64).contains(&self.max_attempts)
            || self.initial_delay_ms == 0
            || self.initial_delay_ms > self.max_delay_ms
            || self.max_delay_ms > 86_400_000
            || self
                .retryable
                .iter()
                .any(|s| s.is_empty() || s.len() > 128 || s.contains('\0'))
            || self.retryable.iter().collect::<BTreeSet<_>>().len() != self.retryable.len()
        {
            return Err("invalid external effect policy".into());
        }
        Ok(())
    }
}

impl Schedule {
    #[cfg(unix)]
    pub(crate) fn managed(&self) -> bool {
        self.spec.effects.is_some()
    }

    // A lost worker consumes a lease even when it never reports a failure.
    // An explicit application failure must also be on the retry allowlist.
    #[cfg(all(feature = "databases", unix))]
    pub(crate) fn next_delay(
        &self,
        work: &Pending,
        attempt: i32,
        code: Option<&str>,
    ) -> Check<Option<i32>> {
        let Some(roles) = &self.spec.effects else {
            return Ok(Some(0));
        };
        let policy = match work {
            Pending::Request { .. } => &roles.request,
            Pending::Event { .. } => &roles.publication,
            Pending::Child { .. } => &roles.compensation,
            Pending::Signal { .. } => return Err("signal is not an effect".into()),
        };
        policy.delay(attempt, code)
    }
}

#[cfg(all(feature = "databases", unix))]
impl EffectPolicy {
    pub(crate) fn delay(&self, attempt: i32, code: Option<&str>) -> Check<Option<i32>> {
        let policy = self;
        let n = u64::try_from(attempt).map_err(|_| "invalid attempt")?;
        if n == 0 || n > policy.max_attempts {
            return Err("invalid attempt".into());
        }
        if n == policy.max_attempts
            || code.is_some_and(|c| !policy.retryable.iter().any(|s| s == c))
        {
            return Ok(None);
        }
        let delay = policy
            .initial_delay_ms
            .saturating_mul(1u64 << (n - 1))
            .min(policy.max_delay_ms);
        Ok(Some(i32::try_from(delay).map_err(|_| "delay overflow")?))
    }
}

#[cfg(all(feature = "databases", unix))]
impl super::Target {
    pub(crate) fn effect_contract(&self) -> (&str, u64) {
        (&self.id, self.revision)
    }
}
