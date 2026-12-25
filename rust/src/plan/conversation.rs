//! Admission for the shared-journal interpreter. Roles can only act on
//! offers derived from the global graph. A local trace alone cannot tell
//! whether an unobserved choice advanced or timed out.
mod history;
mod mailbox;
mod reaction;
pub(crate) use super::codec::conversation::{
    EXCHANGE_FAMILY, ExchangeLimits, ExternalParticipant, LOOPBACK_HTTP, LoopbackHttp,
    MAX_EXCHANGE_MS, REPLY_LIMIT, REQUEST_LIMIT,
};
pub(crate) use super::codec::conversation::{
    Input, Intent, JournalRecord, Mailbox, Message, Observation, Rejection, ReplyRoute, SyncReply,
    SyncRequest,
};
use super::{
    Artifact, Catalog, Check, Kind, Target,
    codec::{FRAME_LIMIT, conversation::*},
    infra::{Ordering, Recovery, Settlement},
    model::check_target,
    runtime::PublicationBinding,
    strict,
};
pub(crate) use history::Cursor;
#[cfg(unix)]
pub(crate) use mailbox::TurnProgress;
#[cfg(unix)]
pub(crate) use reaction::WaitLookup;
pub(crate) use reaction::{Reaction, ReactionWork};
use serde::{Serialize, de::DeserializeOwned};
use serde_json::{Value as Json, json};
use std::collections::{BTreeMap, BTreeSet};

pub(crate) struct Program {
    pub pin: String,
    pub target: Target,
    initial: String,
    phases: BTreeMap<String, Phase<Target>>,
    directions: BTreeMap<Target, Direction>,
    participants: Vec<Participant>,
    remote_roles: Vec<String>,
    pub(crate) owners: BTreeMap<String, Target>,
}

// Serde accepts positional records and missing nullable fields. Compare
// the canonical projection too, including the fields nested inside enums.
pub(crate) fn exact<T: DeserializeOwned + Serialize>(raw: &Json) -> Check<T> {
    let decoded = T::deserialize(raw).map_err(|e| format!("protocol: {e}"))?;
    if &json!(decoded) != raw {
        return Err("protocol.noncanonical".into());
    }
    Ok(decoded)
}

pub(crate) fn decode<T: DeserializeOwned + Serialize>(bytes: &[u8]) -> Check<T> {
    if bytes.len() > FRAME_LIMIT {
        return Err("protocol.oversize".into());
    }
    let strict::Exact(raw) = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
    exact(&raw)
}

impl Message {
    // Only a directly preceding offer constrains the returned address.
    // Unrelated choices in the same phase retain their authored meaning.
    fn follows(&self, prior: Option<&Observation>) -> bool {
        let Some(Input::Message(request)) = prior.map(|o| &o.input) else {
            return true;
        };
        request
            .reply_to
            .as_ref()
            .is_none_or(|r| r.message != self.flow || request.reply_to == self.in_reply_to)
    }

    // Both the coordinator and an independently deployed mailbox check
    // address metadata before accepting a new occurrence.
    fn addressed_to(&self, p: &Program) -> bool {
        let valid = |a: &ReplyRoute| a.protocol == p.target && named(&a.registration);
        self.in_reply_to
            .as_deref()
            .is_none_or(|a| valid(a) && a.message == self.flow)
            && self.reply_to.as_deref().is_none_or(|a| {
                valid(a)
                    && p.directions
                        .get(&self.flow)
                        .zip(p.directions.get(&a.message))
                        .is_some_and(|(send, reply)| {
                            send.sender == reply.receiver && send.receiver == reply.sender
                        })
            })
    }
}

fn named(s: &str) -> bool {
    !s.trim().is_empty() && !s.contains('\0')
}

fn reference(t: &Target) -> Check<()> {
    if !named(&t.id) {
        return Err("protocol.invalidIdentity".into());
    }
    check_target(t)
}

impl Program {
    pub(crate) fn load(bytes: &[u8]) -> Check<(Self, PublicationBinding, Vec<MailboxBinding>)> {
        let (pin, model) = Artifact::verified_parts(bytes)?;
        let spec: Deployment = decode(model.as_bytes())?;
        let valid_resource =
            |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_');
        if spec.profile != PROFILE || !valid_resource(&spec.publication.resource) {
            return Err("protocol.invalidProfileOrResource".into());
        }
        reference(&spec.target)?;
        if !spec
            .directions
            .is_sorted_by(|a, b| a.target.id < b.target.id)
            || !spec.phases.is_sorted_by(|a, b| a.name < b.name)
        {
            return Err("protocol.invalidCatalog".into());
        }
        let plan = Self {
            pin,
            target: spec.target,
            initial: spec.initial,
            phases: spec
                .phases
                .into_iter()
                .map(|p| (p.name.clone(), p))
                .collect(),
            directions: spec
                .directions
                .into_iter()
                .map(|d| (d.target.clone(), d))
                .collect(),
            participants: spec.participants,
            owners: spec
                .mailboxes
                .iter()
                .flatten()
                .filter_map(|b| b.owner.clone().map(|owner| (b.role.id.clone(), owner)))
                .collect(),
            remote_roles: spec
                .mailboxes
                .iter()
                .flatten()
                .map(|m| m.role.id.clone())
                .collect(),
        };
        plan.validate()?;
        let mut resources = BTreeSet::from([&spec.publication.resource]);
        if let Some(bindings) = &spec.mailboxes {
            if bindings.is_empty() || !bindings.is_sorted_by(|a, b| a.role.id < b.role.id) {
                return Err("protocol.invalidMailboxes".into());
            }
            for b in bindings {
                if let Some(owner) = &b.owner {
                    reference(owner)?;
                    if b.publication.adapter.profile
                        != strict::request_object(super::runtime::POSTGRES_PUBLICATION.as_bytes())
                            .map_err(|_| "invalid PostgreSQL publication profile")?
                    {
                        return Err("participant.wrongAuthority".into());
                    }
                }
                if plan.actor(&b.role.id)?.role != b.role
                    || !valid_resource(&b.publication.resource)
                    || !resources.insert(&b.publication.resource)
                {
                    return Err("protocol.invalidMailboxes".into());
                }
            }
        }
        Ok((plan, spec.publication, spec.mailboxes.unwrap_or_default()))
    }

    fn validate(&self) -> Check<()> {
        let mut roles = BTreeMap::new();
        for d in self.directions.values() {
            reference(&d.target)?;
            for role in [&d.sender, &d.receiver] {
                reference(role)?;
                if roles.insert(&role.id, role).is_some_and(|old| old != role) {
                    return Err("protocol.roleRevision".into());
                }
            }
            if d.sender == d.receiver
                || !named(&d.location)
                || !matches!(d.requires.ordering, Ordering::Total | Ordering::Unordered)
                || !matches!(d.requires.recovery, Recovery::None | Recovery::UntilSettled)
                || d.requires.settlement != Settlement::Delivery
            {
                return Err(format!("protocol.unsupportedDirection {}", d.target.id));
            }
            d.fields.validate(&Catalog::new(), false)?;
            if !d
                .fields
                .0
                .iter()
                .all(|(key, k)| named(key) && matches!(k, Kind::Text | Kind::Integer | Kind::Flag))
            {
                return Err("protocol.invalidLayout".into());
            }
        }
        // Traverse both ways. Exit reachability is structural, not liveness.
        let mut incoming: BTreeMap<&str, Vec<&str>> = BTreeMap::new();
        let mut exits = Vec::new();
        let mut pending = vec![self.initial.as_str()];
        let mut seen = BTreeSet::new();
        let mut used = BTreeSet::new();
        while let Some(name) = pending.pop() {
            if !seen.insert(name) {
                continue;
            }
            let p = self.phases.get(name).ok_or("protocol.missingPhase")?;
            if !named(name)
                || p.choices.is_empty()
                || !p.choices.is_sorted_by(|a, b| a.0.id < b.0.id)
                || p.timeout
                    .as_ref()
                    .is_some_and(|(ms, _)| *ms == 0 || *ms > i64::MAX as u64)
            {
                return Err(format!("protocol.invalidPhase {name}"));
            }
            if let Some(origin) = &p.origin {
                reference(origin)?;
            }
            let prior = if let Some(id) = &p.forward_from {
                if name == self.initial {
                    return Err("protocol.invalidForward".into());
                }
                Some(self.directions.get(id).ok_or("protocol.invalidForward")?)
            } else {
                None
            };
            let edges = p
                .choices
                .iter()
                .map(|(id, n)| (Some(id), n))
                .chain(p.timeout.iter().map(|(_, n)| (None, n)));
            for (id, next) in edges {
                if let Some(id) = id {
                    let d = self.directions.get(id).ok_or("protocol.unknownDirection")?;
                    used.insert(id);
                    if prior
                        .is_some_and(|prev| prev.receiver != d.sender || prev.fields != d.fields)
                    {
                        return Err("protocol.invalidForward".into());
                    }
                }
                match next {
                    Next::Enter { phase } => {
                        let dest = self.phases.get(phase).ok_or("protocol.missingPhase")?;
                        if dest.forward_from.as_ref().is_some_and(|f| Some(f) != id) {
                            return Err("protocol.invalidForward".into());
                        }
                        incoming.entry(phase).or_default().push(name);
                        pending.push(phase);
                    }
                    Next::Finish { outcome } if named(outcome) => exits.push(name),
                    _ => return Err("protocol.invalidOutcome".into()),
                }
            }
        }
        if seen.len() != self.phases.len() || used.len() != self.directions.len() {
            return Err("protocol.unreachable".into());
        }
        while let Some(name) = exits.pop() {
            if seen.remove(name) {
                exits.extend(incoming.remove(name).unwrap_or_default());
            }
        }
        if !seen.is_empty() {
            return Err("protocol.stranded".into());
        }
        if roles.len() != self.participants.len() {
            return Err("protocol.roleCoverage".into());
        }
        for (role, participant) in roles.values().zip(&self.participants) {
            let steps = self.phases.values().filter_map(|p| {
                let mut send = Vec::new();
                let mut receive = Vec::new();
                for (id, _) in &p.choices {
                    let d = &self.directions[id];
                    if &d.sender == *role {
                        send.push(id.clone());
                    }
                    if &d.receiver == *role {
                        receive.push(id.clone());
                    }
                }
                (!send.is_empty() || !receive.is_empty()).then(|| LocalStep {
                    phase: p.name.clone(),
                    send,
                    receive,
                })
            });
            if *role != &participant.role || !steps.eq(participant.steps.iter().cloned()) {
                return Err(format!("protocol.invalidProjection {}", role.id));
            }
        }
        Ok(())
    }

    pub(crate) fn explain(&self) -> Json {
        json!({"profile":PROFILE, "target":self.target,"revision":self.pin,
            "initial":self.initial, "phases":self.phases.values().collect::<Vec<_>>(),
            "directions":self.directions.values().collect::<Vec<_>>(), "participants": self.participants})
    }
}

impl Program {
    pub(crate) fn sender(&self, role: &str, o: &Observation) -> Check<()> {
        let Input::Message(Message { sender, .. }) = &o.input else {
            return Err("protocol.expectedMessage".into());
        };
        if sender.id != role || !self.participants.iter().any(|r| &r.role == sender) {
            return Err("protocol.wrongSender".into());
        }
        Ok(())
    }
    pub(crate) fn key(&self, id: &str) -> Check<String> {
        if !named(id) {
            return Err("protocol.wrongTarget".into());
        }
        // Changing revision must find the old state and reject its pin.
        Ok(format!(
            "protocol:{}",
            super::fingerprint(&json!([self.target.id, id]).to_string())
        ))
    }
}

#[cfg(test)]
mod tests;
