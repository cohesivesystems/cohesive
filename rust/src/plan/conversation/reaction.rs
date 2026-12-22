//! Link each exchange to a flow destination or an existing workflow registration.
//! The key comes from the trusted ticket or payload, never a CLI argument.
use super::*;
use crate::plan::{Shape, application::Action, flow};
use crate::{
    Application,
    plan::{
        flow::{Destination, Work},
        infra::ReactionPlan,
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
    Resume {
        operation: usize,
        instance: String,
        registration: String,
    },
}

pub(crate) enum ReactionWork {
    Invoke(usize, Work),
    #[cfg(unix)]
    Resume {
        operation: usize,
        instance: String,
        signal: crate::plan::application::Signal,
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
            let action = if let Some((instance, registration)) = &spec.resume {
                if !cfg!(unix) {
                    return Err("participant.unsupportedWaitHost".into());
                }
                if spec.key.is_some()
                    || !spec.arguments.is_empty()
                    || instance == registration
                    || [instance, registration]
                        .iter()
                        .any(|name| !matches!(fields.resolve(name), Ok((_, Kind::Text))))
                {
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
                fields = d.fields.clone();
                Handler::Resume {
                    operation,
                    instance: instance.clone(),
                    registration: registration.clone(),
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
        Ok(out)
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

    pub(crate) fn prepare(
        &self,
        app: &Application,
        role: &str,
        observation: &Observation,
    ) -> Check<Option<ReactionWork>> {
        let Input::Message {
            sender,
            flow,
            payload,
            ..
        } = &observation.input
        else {
            return Err("participant.invalidMessage".into());
        };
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
                ReactionWork::Invoke(sink.operation, sink.prepare(app, Some(row))?)
            }
            #[cfg(unix)]
            Handler::Resume {
                operation,
                instance,
                registration,
            } => {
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
                let signal = crate::plan::application::Signal {
                    registration: text(registration)?,
                    contract: self.direction.clone(),
                    shape: self.fields.clone(),
                    payload: payload.clone(),
                };
                ReactionWork::Resume {
                    operation: *operation,
                    instance: text(instance)?,
                    signal,
                }
            }
            #[cfg(not(unix))]
            Handler::Resume { .. } => return Err("participant.unsupportedWaitHost".into()),
        }))
    }
}
