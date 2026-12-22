//! Compile an incoming direction into the same destination used by a flow.
//! The key comes from the trusted ticket or payload, never a CLI argument.
use super::*;
use crate::plan::Shape;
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
    pub(crate) sink: Destination,
    pub(crate) method: String,
    pub(crate) starts: bool,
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
            let sink = Destination::link(
                app,
                &fields,
                &spec.operation,
                &spec.key,
                &spec.arguments,
                Catalog::new(),
                &Catalog::new(),
            )
            .map_err(|e| format!("{}: {e}", spec.location))?;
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
                sink,
                method,
                starts: spec.key.is_none(),
            });
        }
        Ok(out)
    }
}

impl Reaction {
    pub(crate) fn prepare(
        &self,
        app: &Application,
        role: &str,
        observation: &Observation,
    ) -> Check<Option<Work>> {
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
        let mut fields = payload
            .as_object()
            .ok_or("participant.invalidMessage")?
            .clone();
        fields.insert("instanceId".into(), json!(observation.ticket.instance_id));
        let row = self.fields.read(fields, &Catalog::new())?;
        self.sink.prepare(app, Some(row)).map(Some)
    }
}
