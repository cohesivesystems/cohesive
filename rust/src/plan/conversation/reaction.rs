//! Link each exchange to a flow destination or an existing workflow registration.
//! The key comes from the trusted ticket or payload, never a CLI argument.
use super::*;
use crate::plan::{Shape, application::Action, flow};
use crate::{
    Application,
    plan::{
        flow::{Destination, Work},
        infra::{ReactionPlan, WaitRoute},
    },
};

pub(crate) struct Reaction {
    direction: Target,
    fields: Shape,
    action: Handler,
    pub(crate) method: String,
}

enum Handler {
    Invoke(Destination),
    Resume { operation: usize, route: WaitRoute },
}

#[cfg(unix)]
pub(crate) enum WaitLookup {
    Registration {
        instance: Option<String>,
        registration: String,
    },
    Domain(Json),
}

pub(crate) enum ReactionWork<'a> {
    Invoke(&'a Destination, Work),
    #[cfg(unix)]
    Resume {
        operation: usize,
        lookup: WaitLookup,
        message: &'a Message,
        fields: &'a Shape,
    },
}

impl Program {
    pub(crate) fn receiver(&self, role: &Target, owner: &Target) -> Check<String> {
        if self.actor(&role.id)?.role != *role || self.owners.get(&role.id) != Some(owner) {
            return Err("participant.wrongOwner".into());
        }
        Ok(role.id.clone())
    }

    pub(crate) fn reactions(
        &self,
        app: &Application,
        role: &Target,
        specs: &[ReactionPlan],
    ) -> Check<Vec<Reaction>> {
        if specs.is_empty() {
            return Err("participant.empty".into());
        }
        let mut seen = BTreeSet::new();
        let mut resumes = BTreeMap::new();
        let mut out = Vec::with_capacity(specs.len());
        for (slot, spec) in specs.iter().enumerate() {
            let d = self
                .directions
                .get(&spec.message)
                .ok_or("participant.unknownMessage")?;
            if d.receiver != *role
                || d.fields.0.iter().any(|(n, _)| n == "instanceId")
                || !named(&spec.location)
            {
                return Err("participant.wrongMessage".into());
            }
            if !seen.insert((&spec.message, &spec.operation)) {
                return Err("participant.duplicateReaction".into());
            }
            let mut fields = d.fields.clone();
            fields.0.insert(0, ("instanceId".into(), Kind::Text));
            let action = if let Some(route) = &spec.resume {
                // A single return address cannot denote two distinct waits.
                let reply = matches!(route, WaitRoute::Reply);
                if resumes
                    .insert(&spec.message, reply)
                    .is_some_and(|prior| prior || reply)
                {
                    return Err("participant.ambiguousReply".into());
                }
                if !cfg!(unix) {
                    return Err("participant.unsupportedWaitHost".into());
                }
                if spec.key.is_some() || !spec.arguments.is_empty() {
                    return Err("participant.invalidAddress".into());
                }
                let operation = flow::resolve(app, &spec.operation)?;
                let Action::Workflow(w) = &app.ops[operation].action else {
                    return Err("participant.incompatibleWait".into());
                };
                if !app.durable_workflows.contains(&spec.operation) {
                    return Err("participant.requiresJournal".into());
                }
                w.check_receiver(&d.target, &d.fields)?;
                let text = |s: &Shape, name: &str| matches!(s.resolve(name), Ok((_, Kind::Text)));
                let valid = match route {
                    WaitRoute::Exact {
                        instance_id,
                        registration,
                    } => {
                        instance_id != registration
                            && text(&fields, instance_id)
                            && text(&fields, registration)
                    }
                    WaitRoute::Correlate { key, value } => {
                        text(&w.input, key) && text(&fields, value)
                    }
                    WaitRoute::Reply => true,
                };
                if !valid {
                    return Err("participant.invalidAddress".into());
                }
                fields = d.fields.clone();
                Handler::Resume {
                    operation,
                    route: route.clone(),
                }
            } else {
                Handler::Invoke(
                    Destination::link(
                        app,
                        &fields,
                        &spec.operation,
                        &spec.key,
                        &spec.arguments,
                        Catalog::new(),
                        &Catalog::new(),
                    )
                    .map_err(|e| format!("{}: {e}", spec.location))?,
                )
            };
            let method = format!("participant:{slot}");
            if app.lines.contains_key(&method)
                || app
                    .routes
                    .iter()
                    .any(|r| r.admission().is_some_and(|a| a.key == method))
            {
                return Err("participant.ambiguousMethod".into());
            }
            out.push(Reaction {
                direction: d.target.clone(),
                fields,
                action,
                method,
            });
        }
        // Every incoming reply belongs to one specific successor block.
        // Repeated uses of the same direction are independent occurrences.
        for (slot, op) in app.ops.iter().enumerate() {
            let Action::Workflow(w) = &op.action else {
                continue;
            };
            let mut turns = BTreeMap::new();
            for (_, port, reply) in w.exchanges() {
                self.check_port(port, role)?;
                if let Some((response, next)) = reply {
                    self.check_port(response, &port.receiver)?;
                    self.check_next(&port.target, &response.target)?;
                    if specs.iter().any(|s| {
                        s.message == response.target
                            && s.operation.id == op.id
                            && s.operation.revision == op.revision
                    }) {
                        return Err("participant.ambiguousReply".into());
                    }
                    turns.insert(next, &response.target);
                }
            }
            for (label, port, _) in w.exchanges() {
                if let Some(label) = label
                    && !turns.is_empty()
                {
                    self.check_next(
                        turns.get(label).ok_or("participant.indirectTurn")?,
                        &port.target,
                    )?;
                    continue;
                }
                let mut starts = out.iter().filter(|r| r.start() == Some(slot)).peekable();
                if starts.peek().is_none() {
                    return Err("participant.missingStart".into());
                }
                for start in starts {
                    self.check_next(&start.direction, &port.target)?;
                }
            }
        }
        Ok(out)
    }

    fn check_port(
        &self,
        port: &crate::plan::codec::process::ExchangePort,
        sender: &Target,
    ) -> Check<()> {
        let d = self
            .directions
            .get(&port.target)
            .ok_or("participant.unknownMessage")?;
        if d.sender != *sender
            || d.sender != port.sender
            || d.receiver != port.receiver
            || d.fields != port.fields
        {
            return Err("participant.wrongDirection".into());
        }
        Ok(())
    }

    fn check_next(&self, from: &Target, to: &Target) -> Check<()> {
        for (incoming, next) in self.phases.values().flat_map(|p| &p.choices) {
            if incoming != from {
                continue;
            }
            let Next::Enter { phase } = next else {
                return Err("participant.noReplyTurn".into());
            };
            if !self.phases[phase].choices.iter().any(|(id, _)| id == to) {
                return Err("participant.noReplyTurn".into());
            }
        }
        Ok(())
    }
}

impl Reaction {
    pub(crate) fn needs_journal(&self) -> bool {
        !matches!(&self.action, Handler::Invoke(sink) if !sink.starts_workflow())
    }

    pub(crate) fn start(&self) -> Option<usize> {
        match &self.action {
            Handler::Invoke(sink) if sink.starts_workflow() => Some(sink.operation),
            _ => None,
        }
    }

    #[cfg(unix)]
    pub(crate) fn reply_contract(&self, op: usize) -> Option<&Target> {
        matches!(self.action, Handler::Resume { operation, route: WaitRoute::Reply } if operation == op)
            .then_some(&self.direction)
    }

    pub(crate) fn prepare<'a>(
        &'a self,
        app: &Application,
        role: &str,
        observation: &'a Observation,
    ) -> Check<Option<ReactionWork<'a>>> {
        let Input::Message(message) = &observation.input else {
            return Err("participant.invalidMessage".into());
        };
        let Message {
            sender,
            flow,
            payload,
            in_reply_to,
            ..
        } = message;
        if sender.id == role || *flow != self.direction {
            return Ok(None);
        }
        Ok(Some(match &self.action {
            Handler::Invoke(sink) => {
                let mut fields = payload
                    .as_object()
                    .ok_or("participant.invalidMessage")?
                    .clone();
                fields.insert("instanceId".into(), json!(observation.ticket.instance_id));
                let row = self.fields.read(fields, &Catalog::new())?;
                ReactionWork::Invoke(sink, sink.prepare(app, Some(row))?)
            }
            #[cfg(unix)]
            Handler::Resume { operation, route } => {
                let text = |name: &str| {
                    if name == "instanceId" {
                        Ok(observation.ticket.instance_id.clone())
                    } else {
                        payload[name]
                            .as_str()
                            .filter(|s| !s.is_empty())
                            .map(str::to_owned)
                            .ok_or("participant.invalidAddress")
                    }
                };
                // A stale exact reply must never fall back to a domain match.
                let lookup = match (route, in_reply_to) {
                    (WaitRoute::Reply, Some(address)) => WaitLookup::Registration {
                        instance: None,
                        registration: address.registration.clone(),
                    },
                    (
                        WaitRoute::Exact {
                            instance_id,
                            registration,
                        },
                        None,
                    ) => WaitLookup::Registration {
                        instance: Some(text(instance_id)?),
                        registration: text(registration)?,
                    },
                    (WaitRoute::Correlate { key, value }, None) => {
                        WaitLookup::Domain(json!({ (key): text(value)? }))
                    }
                    _ => return Err("participant.invalidAddress".into()),
                };
                ReactionWork::Resume {
                    operation: *operation,
                    lookup,
                    message,
                    fields: &self.fields,
                }
            }
            #[cfg(not(unix))]
            Handler::Resume { .. } => return Err("participant.unsupportedWaitHost".into()),
        }))
    }
}
