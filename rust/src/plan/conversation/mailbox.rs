//! A role can verify its incident messages and local options. Hidden choices
//! require an authenticated authority. A transport ACK alone settles nothing.
use super::*;

fn bounded(value: &impl Serialize, limit: usize) -> Check<()> {
    // Leave room for a line terminator on the CLI.
    if serde_json::to_vec(value).map_err(|e| e.to_string())?.len() >= limit {
        return Err("protocol.oversize".into());
    }
    Ok(())
}

impl MailboxBinding {
    pub(crate) fn into_parts(self) -> (String, PublicationBinding) {
        (self.role.id, self.publication)
    }
}

impl Program {
    pub(crate) fn check_views(&self, s: &Cursor) -> Check<()> {
        for role in &self.remote_roles {
            bounded(&s.projection(self, role)?, REPLY_LIMIT / 2)?;
        }
        Ok(())
    }

    pub(crate) fn actor(&self, role: &str) -> Check<&Participant> {
        self.participants
            .iter()
            .find(|r| r.role.id == role)
            .ok_or_else(|| "protocol.unknownRole".into())
    }

    pub(crate) fn bound_role(&self, target: &Target) -> Check<String> {
        if self.actor(&target.id)?.role != *target || !self.remote_roles.contains(&target.id) {
            return Err("protocol.unboundRole".into());
        }
        Ok(target.id.clone())
    }

    pub(crate) fn request(
        &self,
        id: &str,
        role: &str,
        pending: Option<Intent>,
    ) -> Check<SyncRequest> {
        let request = SyncRequest {
            pin: self.pin.clone(),
            role: self.actor(role)?.role.clone(),
            instance_id: id.into(),
            pending,
        };
        bounded(&request, REQUEST_LIMIT)?;
        Ok(request)
    }

    pub(crate) fn check_scope(&self, id: &str, role: &str, request: &SyncRequest) -> Check<()> {
        bounded(request, REQUEST_LIMIT)?;
        if request.pin != self.pin
            || request.instance_id != id
            || self.actor(role)?.role != request.role
        {
            return Err("protocol.wrongTarget".into());
        }
        if let Some(intent) = &request.pending {
            self.check_intent(id, role, intent)?;
        }
        Ok(())
    }

    fn incident(&self, role: &Target, input: &Input) -> Check<&Direction> {
        let Input::Message(message) = input else {
            return Err("protocol.expectedMessage".into());
        };
        if !message.addressed_to(self) {
            return Err("protocol.wrongTarget".into());
        }
        let Message {
            id,
            sender,
            flow,
            payload,
            ..
        } = message;
        let d = self.directions.get(flow).ok_or("protocol.unexpected")?;
        if sender != &d.sender || (role != sender && role != &d.receiver) {
            return Err("protocol.wrongSender".into());
        }
        if !named(id) || self.payload(d, payload).is_err() {
            return Err("protocol.malformed".into());
        }
        Ok(d)
    }

    fn check_intent(&self, id: &str, role: &str, intent: &Intent) -> Check<()> {
        let actor = &self.actor(role)?.role;
        if intent.ticket.protocol != self.target || intent.ticket.instance_id != id {
            return Err("protocol.wrongTarget".into());
        }
        if self.incident(actor, &intent.input)?.sender != *actor {
            return Err("protocol.wrongSender".into());
        }
        Ok(())
    }

    pub(crate) fn stage(
        &self,
        id: &str,
        role: &str,
        mailbox: &mut Mailbox,
        intent: Intent,
    ) -> Check<bool> {
        self.check_intent(id, role, &intent)?;
        if let Some(old) = &mailbox.pending {
            return if old == &intent {
                Ok(false)
            } else {
                Err("protocol.busy".into())
            };
        }
        let view = &mailbox.latest.as_ref().ok_or("protocol.pollFirst")?.view;
        if view
            .messages
            .iter()
            .any(|o| o.ticket == intent.ticket && o.input == intent.input)
        {
            return Ok(false);
        }
        if view.ticket.as_ref() != Some(&intent.ticket) {
            return Err("protocol.wrongTarget".into());
        }
        let Input::Message(message) = &intent.input else {
            return Err("protocol.expectedMessage".into());
        };
        let Message { flow, payload, .. } = message;
        if !message.follows(
            view.messages
                .last()
                .filter(|o| o.ticket.position.checked_add(1) == Some(intent.ticket.position)),
        ) {
            return Err("protocol.wrongTarget".into());
        }
        if !view.send.contains(flow) {
            return Err("protocol.unexpected".into());
        }
        if view
            .forward
            .as_ref()
            .is_some_and(|expected| expected != payload)
        {
            return Err("protocol.changedPayload".into());
        }
        // Reject an intent which could never leave the outbox.
        self.request(id, role, Some(intent.clone()))?;
        mailbox.pending = Some(intent);
        Ok(true)
    }

    /// Check everything a recipient can know without access to hidden phases.
    pub(crate) fn validate_reply(&self, id: &str, role: &str, reply: &SyncReply) -> Check<()> {
        self.check_scope(id, role, &reply.request)?;
        let v = &reply.view;
        if v.role != reply.request.role
            || v.send.is_empty() == v.ticket.is_some()
            || v.ticket.as_ref().is_some_and(|t| {
                t.protocol != self.target || t.instance_id != id || t.position != reply.position
            })
        {
            return Err("protocol.wrongTarget".into());
        }
        let mut seen = BTreeSet::new();
        let mut previous = None;
        for o in &v.messages {
            self.incident(&v.role, &o.input)?;
            let Input::Message(message) = &o.input else {
                return Err("protocol.expectedMessage".into());
            };
            if o.ticket.protocol != self.target
                || o.ticket.instance_id != id
                || o.ticket.position >= reply.position
                || o.time_ms > i64::MAX as u64
                || !seen.insert(&message.id)
                || previous.is_some_and(|prior: &Observation| {
                    prior.ticket.position >= o.ticket.position || prior.time_ms > o.time_ms
                })
                || !message.follows(previous.filter(|prior| {
                    prior.ticket.position.checked_add(1) == Some(o.ticket.position)
                }))
            {
                return Err("protocol.invalidProjection".into());
            }
            previous = Some(o);
        }
        let enabled = if v.send.is_empty() && v.receive.is_empty() {
            v.forward.is_none() && v.deadline_ms.is_none()
        } else {
            self.actor(role)?.steps.iter().any(|step| {
                if step.send != v.send || step.receive != v.receive { return false; }
                let phase = &self.phases[&step.phase];
                if v.deadline_ms.is_some() != (v.ticket.is_some() && phase.timeout.is_some())
                    || v.deadline_ms.is_some_and(|t| t > i64::MAX as u64) {
                    return false;
                }
                match (&phase.forward_from, &v.forward) {
                    (Some(from), Some(value)) if v.ticket.is_some() => {
                        v.messages.last().is_some_and(|o| {
                            o.ticket.position + 1 == reply.position &&
                            matches!(&o.input, Input::Message(Message {flow, payload, ..}) if flow == from && payload == value)
                        })
                    }
                    (_, None) => phase.forward_from.is_none() || v.ticket.is_none(),
                    _ => false,
                }
            })
        };
        if !enabled {
            return Err("protocol.invalidProjection".into());
        }
        Ok(())
    }
}

// The send receipt is also the registration. Every occurrence carries
// its own address, including on consecutive uses of the same contract.
#[cfg(unix)]
impl Intent {
    pub(crate) fn expect_reply(&mut self, expected: &Target) -> Check<()> {
        let Input::Message(request) = &mut self.input else {
            return Err("participant.invalidTurn".into());
        };
        request.reply_to = Some(Box::new(ReplyRoute {
            protocol: self.ticket.protocol.clone(),
            message: expected.clone(),
            registration: request.id.clone(),
        }));
        Ok(())
    }

    pub(crate) fn registration(&self) -> Check<&ReplyRoute> {
        let Input::Message(request) = &self.input else {
            return Err("participant.invalidTurn".into());
        };
        request
            .reply_to
            .as_deref()
            .filter(|route| {
                route.registration == request.id && route.protocol == self.ticket.protocol
            })
            .ok_or_else(|| "participant.invalidTurn".into())
    }

    pub(crate) fn is_turn(
        &self,
        port: &crate::plan::codec::process::ExchangePort,
        payload: &Json,
        expected: &Target,
    ) -> bool {
        matches!(&self.input, Input::Message(m)
            if m.flow == port.target && m.sender == port.sender && &m.payload == payload)
            && self.registration().is_ok_and(|r| &r.message == expected)
    }

    pub(crate) fn answer<'a>(&self, answer: &'a Observation) -> Check<&'a Message> {
        let route = self.registration()?;
        if answer.ticket.protocol == self.ticket.protocol
            && answer.ticket.instance_id == self.ticket.instance_id
            && Some(answer.ticket.position) == self.ticket.position.checked_add(1)
            && let Input::Message(message) = &answer.input
            && message.flow == route.message
            && message.in_reply_to.as_deref() == Some(route)
        {
            return Ok(message);
        }
        Err("participant.wrongReply".into())
    }

    // A poll can cover the outbound echo, the response, or both. Only
    // authoritative progress past the response can establish its absence.
    pub(crate) fn progress<'a>(&self, reply: &'a SyncReply) -> Check<TurnProgress<'a>> {
        let route = self.registration()?;
        if reply.request.pending.as_ref() == Some(self) && reply.rejection.is_some() {
            return Ok(TurnProgress::Missed);
        }
        if !reply
            .view
            .messages
            .iter()
            .any(|o| o.ticket == self.ticket && o.input == self.input)
        {
            return Err("participant.missingEcho".into());
        }
        let expected = self
            .ticket
            .position
            .checked_add(1)
            .ok_or("participant.invalidTurn")?;
        if reply.position <= expected {
            return Ok(TurnProgress::Waiting);
        }
        if let Some(observation) = reply
            .view
            .messages
            .iter()
            .find(|o| o.ticket.position == expected)
            && matches!(&observation.input,Input::Message(m) if m.flow==route.message)
        {
            self.answer(observation)?;
            return Ok(TurnProgress::Received(observation));
        }
        Ok(TurnProgress::Missed)
    }
}

#[cfg(unix)]
pub(crate) enum TurnProgress<'a> {
    Waiting,
    Received(&'a Observation),
    Missed,
}

impl Mailbox {
    // An application-owned workflow can spend only the next ticket after
    // its own start or recorded response. Never borrow a later occurrence.
    #[cfg(unix)]
    pub(crate) fn workflow_reply(
        &self,
        position: u64,
        instance: &str,
        contract: &Target,
        payload: &Json,
        emission: &str,
    ) -> Check<Option<Intent>> {
        let view = &self.latest.as_ref().ok_or("participant.missingReply")?.view;
        let Some(ticket) = view
            .ticket
            .as_ref()
            .filter(|t| position.checked_add(1) == Some(t.position))
        else {
            return Ok(None);
        };
        let prior = view
            .messages
            .last()
            .filter(|o| o.ticket.position == position)
            .ok_or("participant.invalidOrigin")?;
        let Input::Message(request) = &prior.input else {
            return Err("participant.invalidOrigin".into());
        };
        if request.sender == view.role
            || !self
                .settlements
                .as_ref()
                .and_then(|s| s.last())
                .is_some_and(|group| group.iter().any(|r| r["workflow"] == instance))
        {
            return Err("participant.invalidOrigin".into());
        }
        Ok(Some(Intent {
            ticket: ticket.clone(),
            input: Input::Message(Message {
                id: emission.into(),
                sender: view.role.clone(),
                flow: contract.clone(),
                payload: payload.clone(),
                reply_to: None,
                in_reply_to: request.reply_to.clone().filter(|r| r.message == *contract),
            }),
        }))
    }

    pub(crate) fn confirm(&mut self, reply: SyncReply) -> Check<bool> {
        if self.pending.is_none() && self.latest.as_ref() == Some(&reply) {
            return Ok(false);
        }
        if self.pending != reply.request.pending {
            return Err("protocol.unmatchedReply".into());
        }
        if let Some(prior) = &self.latest {
            if prior.request.pin != reply.request.pin
                || prior.request.role != reply.request.role
                || prior.request.instance_id != reply.request.instance_id
            {
                return Err("protocol.wrongTarget".into());
            }
            if prior.position > reply.position
                || !reply.view.messages.starts_with(&prior.view.messages)
                || prior.position == reply.position && prior.view != reply.view
            {
                return Err("protocol.regression".into());
            }
            // Preserve the last receipt across unchanged idle polls.
            if self.pending.is_none()
                && prior.position == reply.position
                && reply.rejection.is_none()
            {
                return Ok(false);
            }
        }
        match (&self.pending, &reply.rejection) {
            (None, None) => (),
            (Some(intent), reason) => {
                let accepted = reply
                    .view
                    .messages
                    .iter()
                    .any(|o| o.ticket == intent.ticket && o.input == intent.input);
                match reason {
                    None if accepted => (),
                    None => return Err("protocol.missingReceipt".into()),
                    Some(Rejection::Stale)
                        if !accepted && reply.position > intent.ticket.position => {}
                    Some(Rejection::Conflict) if !accepted => (),
                    _ => return Err("protocol.invalidReceipt".into()),
                }
            }
            _ => return Err("protocol.invalidReceipt".into()),
        }
        self.latest = Some(reply);
        self.pending = None;
        Ok(true)
    }
}
