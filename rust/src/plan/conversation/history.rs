//! One serial acceptance boundary. The cursor and occurrence index are
//! derived by replay. No caller supplies a continuation or mailbox.
use super::*;
use Rejection as Reject;

pub(crate) struct Cursor {
    pub record: JournalRecord,
    state: Next,
    due: Option<u64>,
    occurrences: BTreeMap<String, usize>,
}

impl Program {
    fn deadline(&self, state: &Next, entered: u64) -> Result<Option<u64>, Reject> {
        if entered > i64::MAX as u64 {
            return Err(Reject::Clock);
        }
        if let Next::Enter { phase } = state
            && let Some((duration, _)) = self.phases[phase].timeout
        {
            let due = entered + duration;
            if due > i64::MAX as u64 {
                return Err(Reject::Clock);
            }
            return Ok(Some(due));
        }
        Ok(None)
    }

    pub(crate) fn start(&self, id: &str, ms: u64) -> Result<Cursor, Reject> {
        if !named(id) {
            return Err(Reject::WrongTarget);
        }
        let state = Next::Enter {
            phase: self.initial.clone(),
        };
        let due = self.deadline(&state, ms)?;
        Ok(Cursor {
            record: JournalRecord {
                instance_id: id.into(),
                started_ms: ms,
                history: Vec::new(),
            },
            state,
            due,
            occurrences: BTreeMap::new(),
        })
    }

    pub(crate) fn restore(&self, id: &str, record: JournalRecord) -> Result<Cursor, Reject> {
        if record.instance_id != id {
            return Err(Reject::History);
        }
        let mut state = self.start(id, record.started_ms)?;
        for o in record.history {
            if !state.accept(self, o)? {
                return Err(Reject::History);
            }
        }
        Ok(state)
    }

    pub(super) fn payload(&self, direction: &Direction, payload: &Json) -> Result<(), Reject> {
        let fields = payload.as_object().ok_or(Reject::Malformed)?;
        if fields.len() != direction.fields.0.len() {
            return Err(Reject::Malformed);
        }
        direction
            .fields
            .read(fields.clone(), &Catalog::new())
            .map_err(|_| Reject::Malformed)?;
        Ok(())
    }

    fn message(
        &self,
        phase: &Phase<Target>,
        message: &Message,
        prior: Option<&Observation>,
    ) -> Result<Next, Reject> {
        let Message {
            sender,
            flow,
            payload,
            ..
        } = message;
        let (_, next) = phase
            .choices
            .iter()
            .find(|(id, _)| id == flow)
            .ok_or(Reject::Unexpected)?;
        let direction = &self.directions[flow];
        if sender != &direction.sender {
            return Err(Reject::WrongSender);
        }
        self.payload(direction, payload)?;
        if let Some(address) = &message.reply_to {
            let Next::Enter { phase } = next else {
                return Err(Reject::WrongTarget);
            };
            if !self.phases[phase]
                .choices
                .iter()
                .any(|(id, _)| id == &address.message)
            {
                return Err(Reject::WrongTarget);
            }
        }
        if !message.follows(prior) {
            return Err(Reject::WrongTarget);
        }
        if let Some(expected) = &phase.forward_from {
            let Some(Input::Message(Message {
                flow,
                payload: original,
                ..
            })) = prior.map(|p| &p.input)
            else {
                return Err(Reject::History);
            };
            if flow != expected {
                return Err(Reject::History);
            }
            if payload != original {
                return Err(Reject::ChangedPayload);
            }
        }
        Ok(next.clone())
    }
}

impl Cursor {
    // False denotes exact redelivery. Arrival time can differ on retry.
    pub(crate) fn accept(&mut self, p: &Program, o: Observation) -> Result<bool, Reject> {
        let history = &self.record.history;
        if o.ticket.protocol != p.target || o.ticket.instance_id != self.record.instance_id {
            return Err(Reject::WrongTarget);
        }
        if let Input::Message(message) = &o.input {
            let id = &message.id;
            if !named(id) {
                return Err(Reject::Malformed);
            }
            if !message.addressed_to(p) {
                return Err(Reject::WrongTarget);
            }
            if let Some(&at) = self.occurrences.get(id)
                && (history[at].ticket != o.ticket || history[at].input != o.input)
            {
                return Err(Reject::Conflict);
            }
        }
        let at = usize::try_from(o.ticket.position).map_err(|_| Reject::WrongTarget)?;
        if let Some(old) = history.get(at) {
            return if old.input == o.input {
                Ok(false)
            } else {
                Err(Reject::Stale)
            };
        }
        let Next::Enter { phase } = &self.state else {
            return Err(Reject::Closed);
        };
        if at != history.len() {
            return Err(Reject::WrongTarget);
        }
        if o.time_ms > i64::MAX as u64
            || o.time_ms
                < history
                    .last()
                    .map_or(self.record.started_ms, |last| last.time_ms)
        {
            return Err(Reject::Clock);
        }
        let phase = &p.phases[phase];
        let next = match &o.input {
            Input::Timeout => {
                let Some((_, next)) = &phase.timeout else {
                    return Err(Reject::Premature);
                };
                if !self.due.is_some_and(|ms| ms <= o.time_ms) {
                    return Err(Reject::Premature);
                }
                next.clone()
            }
            Input::Message(message) => {
                let next = p.message(phase, message, history.last())?;
                if self.due.is_some_and(|ms| ms < o.time_ms) {
                    return Err(Reject::Late);
                }
                next
            }
        };
        let due = p.deadline(&next, o.time_ms)?;
        // Publish nothing to the in-memory cursor until every check succeeds.
        if let Input::Message(Message { id, .. }) = &o.input {
            self.occurrences.insert(id.clone(), at);
        }
        self.state = next;
        self.due = due;
        self.record.history.push(o);
        Ok(true)
    }

    fn ticket(&self, p: &Program) -> Option<Ticket> {
        matches!(self.state, Next::Enter { .. }).then(|| Ticket {
            protocol: p.target.clone(),
            instance_id: self.record.instance_id.clone(),
            position: self.record.history.len() as u64,
        })
    }

    pub(crate) fn status(&self, p: &Program) -> Json {
        json!(Status {
            state: self.state.clone(),
            deadline_ms: self.due,
            ticket: self.ticket(p)
        })
    }

    // A role cannot infer the next local state from its transcript. Only the
    // authority can publish its current options across an invisible branch.
    pub(crate) fn view(&self, p: &Program, role: &str) -> Check<Json> {
        Ok(json!(self.projection(p, role)?))
    }

    pub(crate) fn projection(&self, p: &Program, role: &str) -> Check<View<Observation>> {
        let actor = p.actor(role)?;
        let mut visible = Vec::new();
        for o in &self.record.history {
            if let Input::Message(Message { flow, .. }) = &o.input {
                let d = &p.directions[flow];
                if d.sender == actor.role || d.receiver == actor.role {
                    visible.push(o.clone());
                }
            }
        }
        let mut view = View {
            role: actor.role.clone(),
            messages: visible,
            send: vec![],
            receive: vec![],
            ticket: None,
            deadline_ms: None,
            forward: None,
        };
        if let Next::Enter { phase } = &self.state
            && let Some(step) = actor.steps.iter().find(|s| s.phase == *phase)
        {
            view.send = step.send.clone();
            view.receive = step.receive.clone();
            if !step.send.is_empty() {
                view.ticket = self.ticket(p);
                view.deadline_ms = self.due;
                if p.phases[phase].forward_from.is_some()
                    && let Some(Input::Message(Message { payload, .. })) =
                        self.record.history.last().map(|o| &o.input)
                {
                    view.forward = Some(payload.clone());
                }
            }
        }
        Ok(view)
    }
}
