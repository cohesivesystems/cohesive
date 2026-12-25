//! One serial suspension owns all the live waits of a finite scheduled fork.
//! Each label belongs to one branch and is visited at most once, so it also
//! identifies a subscription occurrence within this particular suspension.
use super::*;
use crate::plan::codec::process::HandlerMode;
use serde::Serialize;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct BranchEntry {
    id: String,
    entry: String,
    mode: Option<HandlerMode>,
}

impl BranchEntry {
    fn order(&self) -> u8 {
        match self.mode {
            Some(HandlerMode::Interrupting) => 0,
            Some(HandlerMode::NonInterrupting) => 1,
            None => 2,
        }
    }
}

#[cfg_attr(not(all(feature = "databases", unix)), allow(dead_code))]
pub(super) struct Plan {
    branches: Vec<BranchEntry>,
    pub(super) matches: BTreeMap<String, selection::Plan>,
    waits: BTreeMap<String, Wait<usize>>,
    join: String,
    pub(super) next: String,
}

impl Plan {
    pub(super) fn compile(
        fork: Flow,
        raw: &mut BTreeMap<String, Flow>,
        input: &Shape,
    ) -> Check<Self> {
        let Flow::ScheduledFork {
            branches,
            limits,
            join,
        } = fork
        else {
            return Err("expected scheduled fork".into());
        };
        let Some(Flow::Join { policy, next }) = raw.remove(&join) else {
            return Err("missing scope join".into());
        };
        let JoinMode::EventScope { handlers } = policy.mode else {
            return Err("expected event scope".into());
        };
        let n = branches.len() as u64;
        if n < 2
            || n != handlers.len() as u64 + 1
            || limits.minimum_parallelism != n
            || limits.maximum_parallelism != n
            || limits.maximum_items != n
            || limits.maximum_starts_per_activation != n
            || !limits.capacity_domains.is_empty()
            || policy.failure != JoinFailure::FailFast
            || policy.cancellation != Remaining::Await
            || policy.order != Arbitration::BranchIdentity
            || policy.winners.is_some()
            || policy.on_cancellation.is_some()
            || next.output.is_some()
        {
            return Err("invalid event scope limits or policy".into());
        }
        let mut modes: BTreeMap<_, _> = handlers.into_iter().collect();
        if modes.len() + 1 != branches.len() {
            return Err("duplicate scope handler".into());
        }
        let mut plan = Self {
            branches: vec![],
            matches: BTreeMap::new(),
            waits: BTreeMap::new(),
            join,
            next: next.target,
        };
        let mut ids = BTreeSet::new();
        for branch in branches {
            if !valid_id(&branch.id)
                || !ids.insert(branch.id.clone())
                || branch.capacity.is_some()
                || branch.entry.output.is_some()
            {
                return Err("invalid scope branch".into());
            }
            let mode = modes.remove(&branch.id);
            let entry = branch.entry.target;
            if mode.is_some() && !matches!(raw.get(&entry), Some(Flow::AwaitMatch { .. })) {
                return Err("handler must start at awaitMatch".into());
            }
            let member = BranchEntry {
                id: branch.id,
                entry,
                mode,
            };
            plan.take(&member.entry, &member, raw, input, &mut BTreeSet::new())?;
            plan.branches.push(member);
        }
        if !modes.is_empty() {
            return Err("unknown handler branch".into());
        }
        plan.branches.sort_by(|a, b| {
            a.order()
                .cmp(&b.order())
                .then_with(|| a.id.encode_utf16().cmp(b.id.encode_utf16()))
        });
        Ok(plan)
    }

    // Post-order membership permits diamonds but rejects cycles, foreign
    // entries and shared labels between independently cancellable branches.
    fn take(
        &mut self,
        label: &str,
        member: &BranchEntry,
        raw: &mut BTreeMap<String, Flow>,
        input: &Shape,
        seen: &mut BTreeSet<String>,
    ) -> Check<()> {
        if label == self.join || seen.contains(label) {
            return Ok(());
        }
        let targets = match raw
            .remove(label)
            .ok_or("missing, cyclic or shared scope continuation")?
        {
            Flow::AwaitMatch { clauses, policy } => {
                if member.mode == Some(HandlerMode::Interrupting) && member.entry != label {
                    return Err("an interrupt cannot rearm".into());
                }
                let targets = clauses
                    .iter()
                    .map(|c| c.next.target.clone())
                    .collect::<Vec<_>>();
                let plan = selection::Plan::alternatives(input, clauses, policy)?;
                if plan.accepts_requests() {
                    return Err("reply obligations cannot cross a scope".into());
                }
                self.matches.insert(label.into(), plan);
                targets
            }
            Flow::Timer { due_at, next } => {
                let target = next.target.clone();
                self.waits
                    .insert(label.into(), Wait::timer(input, due_at, next)?);
                vec![target]
            }
            Flow::DurableCut { resume } => {
                let target = resume.target.clone();
                self.waits.insert(label.into(), Wait::checkpoint(resume)?);
                vec![target]
            }
            _ => return Err("unsupported operation in event scope".into()),
        };
        for target in targets {
            self.take(&target, member, raw, input, seen)?;
        }
        seen.insert(label.into());
        Ok(())
    }

    pub(super) fn link(&self, input: &Shape, catalog: &mut inbound::Catalog) -> Check<()> {
        for plan in self.matches.values() {
            plan.link(input, &Environment::default(), catalog, |_, _| Ok(()))?;
        }
        Ok(())
    }
}

#[cfg(all(feature = "databases", unix))]
mod runtime {
    use super::*;

    #[derive(Debug, PartialEq, Eq, Serialize, Deserialize)]
    #[serde(deny_unknown_fields)]
    pub(crate) struct BoundScope {
        branches: Vec<BranchEntry>,
        matches: BTreeMap<String, MatchPlan>,
        waits: BTreeMap<String, Wait<i64>>,
        join: String,
    }

    impl Plan {
        pub(in super::super) fn freeze(&self, shape: &Shape, input: &Row) -> Check<BoundScope> {
            let mut matches = BTreeMap::new();
            for (label, plan) in &self.matches {
                matches.insert(
                    label.clone(),
                    plan.freeze(shape, input, &Environment::default())?,
                );
            }
            let mut waits = BTreeMap::new();
            for (label, wait) in &self.waits {
                let bound = wait.bind(input);
                if matches!(bound,Wait::Timer{due_at,..} if due_at<=0) {
                    return Err("invalid scope deadline".into());
                }
                waits.insert(label.clone(), bound);
            }
            Ok(BoundScope {
                branches: self.branches.clone(),
                matches,
                waits,
                join: self.join.clone(),
            })
        }
    }

    // The inbox and the complete captured rounds share the same row lock.
    // Reconstruct the cursor from observations, never trust a second copy.
    #[derive(Default, Debug, Serialize, Deserialize)]
    #[serde(deny_unknown_fields)]
    pub(crate) struct ScopeJournal {
        rounds: Vec<Round>,
        winner: Option<String>,
        inbox: BTreeMap<String, Snapshot>,
    }
    #[derive(Debug, Serialize, Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Round {
        at: i64,
        inputs: BTreeMap<String, Snapshot>,
    }
    struct Cursor<'a> {
        live: Vec<Option<&'a str>>,
        winner: Option<usize>,
        at: Option<i64>,
    }

    impl BoundScope {
        pub(crate) fn latest(&self) -> Option<i64> {
            self.matches
                .values()
                .filter_map(MatchPlan::latest_due)
                .chain(self.waits.values().filter_map(|w| match w {
                    Wait::Timer { due_at, .. } => Some(*due_at),
                    _ => None,
                }))
                .max()
        }

        fn cursor(&self, history: &ScopeJournal, previous: Option<i64>) -> Check<Cursor<'_>> {
            let mut c = Cursor {
                live: self
                    .branches
                    .iter()
                    .map(|b| Some(b.entry.as_str()))
                    .collect(),
                winner: None,
                at: previous,
            };
            for round in &history.rounds {
                self.apply_round(&mut c, round)?;
            }
            if c.winner.map(|i| &self.branches[i].id) != history.winner.as_ref() {
                return Err("divergent scope winner".into());
            }
            Ok(c)
        }

        fn apply_round<'a>(&'a self, c: &mut Cursor<'a>, round: &Round) -> Check<()> {
            if c.at.is_some_and(|prev| round.at < prev)
                || round.at <= 0
                || c.live.iter().all(Option::is_none)
            {
                return Err("invalid scope observation order".into());
            }
            for (label, snapshot) in &round.inputs {
                if !c.live.contains(&Some(label.as_str())) {
                    return Err("inactive scope registration".into());
                }
                // A higher-ranked interrupt may suppress eligible signals
                // lower in the same snapshot. Validate those receipts too.
                if !snapshot.settled() {
                    self.matches
                        .get(label)
                        .ok_or("unexpected scope inbox")?
                        .check_superseded(snapshot, c.at, round.at)?;
                }
            }
            let mut progressed = false;
            let mut used = 0;
            for (i, branch) in self.branches.iter().enumerate() {
                let Some(label) = c.live[i] else { continue };
                let next = if label == self.join {
                    label
                } else if let Some(plan) = self.matches.get(label) {
                    let Some(snapshot) = round.inputs.get(label) else {
                        if plan.due().is_some_and(|due| due <= round.at) {
                            return Err("missing due subscription".into());
                        }
                        continue;
                    };
                    used += 1;
                    let (next, observed) =
                        plan.resume(snapshot, label, c.at, &mut Environment::default())?;
                    if observed != round.at {
                        return Err("divergent scope activation time".into());
                    }
                    if branch.mode == Some(HandlerMode::Interrupting) {
                        c.winner = Some(i);
                        c.live.fill(None);
                        c.live[i] = (next != self.join).then_some(next);
                        progressed = true;
                        break;
                    }
                    next
                } else {
                    match self.waits.get(label) {
                        Some(Wait::Timer { due_at, .. }) if *due_at > round.at => continue,
                        Some(Wait::Timer { next, .. } | Wait::Checkpoint { next }) => next.as_str(),
                        _ => return Err("unknown scope position".into()),
                    }
                };
                progressed = true;
                c.live[i] = (next != self.join).then_some(next);
                if next == self.join && branch.mode.is_none() {
                    c.winner = Some(i);
                }
            }
            if !progressed || used != round.inputs.values().filter(|s| s.settled()).count() {
                return Err("divergent scope snapshot".into());
            }
            if c.winner.is_some() {
                for entry in &mut c.live {
                    if entry.is_some_and(|label| self.matches.contains_key(label)) {
                        *entry = None;
                    }
                }
            }
            c.at = Some(round.at);
            Ok(())
        }

        pub(crate) fn replay(&self, h: &ScopeJournal, prior: Option<i64>) -> Check<i64> {
            let c = self.cursor(h, prior)?;
            if !h.inbox.is_empty() || c.winner.is_none() || c.live.iter().any(Option::is_some) {
                return Err("unsettled event scope".into());
            }
            c.at.ok_or("empty scope journal".into())
        }

        pub(crate) fn due(&self, h: &ScopeJournal) -> Check<Option<i64>> {
            let c = self.cursor(h, None)?;
            Ok(self.next_due(c, h))
        }

        fn next_due(&self, c: Cursor<'_>, h: &ScopeJournal) -> Option<i64> {
            c.live
                .into_iter()
                .flatten()
                .map(|label| {
                    if h.inbox.contains_key(label) {
                        return 0;
                    }
                    if let Some(plan) = self.matches.get(label) {
                        return plan.due().unwrap_or(i64::MAX);
                    }
                    match self.waits.get(label) {
                        Some(Wait::Timer { due_at, .. }) => *due_at,
                        _ => 0,
                    }
                })
                .min()
        }

        pub(crate) fn advance(&self, h: &mut ScopeJournal, at: i64) -> Check<Option<i64>> {
            let mut c = self.cursor(h, None)?;
            let mut inputs = std::mem::take(&mut h.inbox);
            for (i, label) in c.live.iter().copied().enumerate() {
                let Some(label) = label else { continue };
                let Some(plan) = self.matches.get(label) else {
                    continue;
                };
                if plan.due().is_none_or(|due| due > at) && !inputs.contains_key(label) {
                    continue;
                }
                plan.settle(inputs.entry(label.to_owned()).or_default(), at)?;
                if self.branches[i].mode == Some(HandlerMode::Interrupting) {
                    break;
                }
            }
            let round = Round { at, inputs };
            self.apply_round(&mut c, &round)?;
            h.rounds.push(round);
            h.winner = c.winner.map(|i| self.branches[i].id.clone());
            Ok(self.next_due(c, h))
        }

        pub(crate) fn registrations(&self, h: &ScopeJournal) -> Check<Vec<(&str, &MatchPlan)>> {
            Ok(self
                .cursor(h, None)?
                .live
                .into_iter()
                .flatten()
                .filter_map(|label| self.matches.get(label).map(|plan| (label, plan)))
                .collect())
        }

        pub(crate) fn accepts_message(
            &self,
            label: &str,
            message: &crate::plan::application::OutboundMessage,
        ) -> bool {
            self.matches
                .get(label)
                .is_some_and(|plan| plan.accepts_message(message))
        }

        pub(crate) fn deliver(
            &self,
            h: &mut ScopeJournal,
            label: &str,
            at: i64,
            contract: (&str, u64),
            id: &str,
            payload: Json,
        ) -> Check<&'static str> {
            let plan = self
                .matches
                .get(label)
                .ok_or("missing scope registration")?;
            for round in &mut h.rounds {
                for (name, s) in &mut round.inputs {
                    if s.contains(id) {
                        if name != label {
                            return Err("reused scope emission".into());
                        }
                        let status = plan.deliver(s, at, contract, id, payload)?;
                        return Ok(if s.settled() { status } else { "superseded" });
                    }
                }
            }
            if !self.cursor(h, None)?.live.contains(&Some(label))
                || h.inbox
                    .iter()
                    .any(|(name, s)| name != label && s.contains(id))
            {
                return Err("stale scope delivery".into());
            }
            plan.deliver(
                h.inbox.entry(label.into()).or_default(),
                at,
                contract,
                id,
                payload,
            )
        }
    }
    #[cfg(test)]
    mod tests {
        use super::*;
        use serde_json::json;

        // Race an accepted handler against body completion in a single snapshot.
        fn race(mode: HandlerMode) -> BoundScope {
            let timer = serde_json::from_value(json!({
                "retention":60, "branches":[{
                    "id":"alarm", "priority":0, "next":"cleanup", "source":{"Timer":5}
                }]
            }))
            .unwrap();
            BoundScope {
                branches: vec![
                    BranchEntry {
                        id: "alarm".into(),
                        entry: "subscription".into(),
                        mode: Some(mode),
                    },
                    BranchEntry {
                        id: "body".into(),
                        entry: "work".into(),
                        mode: None,
                    },
                ],
                matches: BTreeMap::from([("subscription".into(), timer)]),
                waits: BTreeMap::from([
                    (
                        "work".into(),
                        Wait::Timer {
                            due_at: 5,
                            next: "join".into(),
                        },
                    ),
                    (
                        "cleanup".into(),
                        Wait::Timer {
                            due_at: 8,
                            next: "join".into(),
                        },
                    ),
                ]),
                join: "join".into(),
            }
        }

        #[test]
        fn match_and_body_completion_share_an_activation() {
            for (mode, winner) in [
                (HandlerMode::Interrupting, "alarm"),
                (HandlerMode::NonInterrupting, "body"),
            ] {
                let plan = race(mode);
                let mut h = ScopeJournal::default();
                assert_eq!(plan.advance(&mut h, 5).unwrap(), Some(8));
                assert_eq!(h.winner.as_deref(), Some(winner));
                assert!(plan.registrations(&h).unwrap().is_empty());
                assert!(plan.replay(&h, None).is_err());
                let mut restored = serde_json::from_value(json!(h)).unwrap();
                assert_eq!(plan.advance(&mut restored, 8).unwrap(), None);
                assert_eq!(plan.replay(&restored, None).unwrap(), 8);
            }
        }

        #[test]
        fn replay_checks_clocks_winner_and_wait_evidence() {
            let plan = race(HandlerMode::Interrupting);
            let mut h = ScopeJournal::default();
            plan.advance(&mut h, 5).unwrap();
            plan.advance(&mut h, 8).unwrap();
            assert!(plan.replay(&h, Some(6)).is_err());
            let mut changed = json!(h);
            changed["rounds"][0]["at"] = json!(6);
            assert!(
                plan.replay(&serde_json::from_value(changed).unwrap(), None)
                    .is_err()
            );
            h.winner = Some("body".into());
            assert!(plan.replay(&h, None).is_err());
            h.winner = Some("alarm".into());
            h.rounds[0].inputs.clear();
            assert!(plan.replay(&h, None).is_err());
        }
    }
}
#[cfg(all(feature = "databases", unix))]
pub(crate) use runtime::{BoundScope, ScopeJournal};
