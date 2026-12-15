//! Link a bodyless create and command to the same scoped read projection.
use super::{Body, Check, Object, Plan, valid_id};
#[cfg(feature = "host")]
use super::{Row, Value};
use serde::Deserialize;

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub(super) struct Spec {
    id: String,
    revision: u64,
    target: String,
    target_revision: u64,
    path: String,
    initial: Object,
}

pub(crate) struct Prepared {
    pub(crate) path: String,
    #[cfg(feature = "host")]
    initial: Row,
    #[cfg(feature = "host")]
    identity: usize,
}

impl Spec {
    pub(super) fn prepare(self, plan: &Plan) -> Check<Prepared> {
        let domain = plan
            .domain
            .as_ref()
            .ok_or("collection requires an entity")?;
        let get = plan
            .read
            .as_ref()
            .ok_or("collection requires a point read")?;
        if self.id.is_empty()
            || self.id == plan.operation
            || !(1..=(1 << 53) - 1).contains(&self.revision)
            || self.target != plan.entity
            || !domain.domain.contains(&self.target, self.target_revision)
        {
            return Err("invalid create identity or unresolved root".into());
        }
        if !plan.command.0.is_empty() {
            return Err("collection command must be empty".into());
        }
        let segments = self
            .path
            .strip_prefix('/')
            .ok_or("expected absolute create path")?;
        if !segments.split('/').all(valid_id) {
            return Err("expected literal create path".into());
        }
        // Every literal segment here is a valid ID, so overlap reduces to matching
        // all fixed segments at equal depth. Never dispatch by registration order.
        if self.path.split('/').count() == plan.route.split('/').count()
            && self
                .path
                .split('/')
                .zip(plan.route.split('/'))
                .all(|(s, t)| t == "{id}" || s == t)
        {
            return Err("overlapping POST routes".into());
        }
        if !plan
            .guards
            .iter()
            .all(|(_, id)| (400..500).contains(&plan.statuses[plan.outcomes[id].index]))
            || !success(&plan.body, plan)
        {
            return Err("projected commands require 2xx success and 4xx rejection".into());
        }
        Prepared::initializer(plan, &get.partition, self.path, self.initial)
    }
}

impl Prepared {
    pub(super) fn initializer(
        plan: &Plan,
        partition: &str,
        path: String,
        initial: Object,
    ) -> Check<Self> {
        let domain = plan
            .domain
            .as_ref()
            .ok_or("initializer requires declared entity")?;
        if initial.len() != plan.state.0.len() {
            return Err("initializer must match the state shape".into());
        }
        let initial = plan.state.read(initial, &plan.enums)?;
        let _identity = domain.initializer_slot(&initial, partition)?;
        if !plan.safe_fields(&initial) {
            return Err("unsafe collection initializer".into());
        }
        Ok(Prepared {
            path,
            #[cfg(feature = "host")]
            initial,
            #[cfg(feature = "host")]
            identity: _identity,
        })
    }
}

fn success(body: &Body<usize>, plan: &Plan) -> bool {
    match body {
        Body::Ret(id) => (200..300).contains(&plan.statuses[plan.outcomes[id].index]),
        Body::Set(_, _, next) | Body::Emit(_, next) => success(next, plan),
        Body::Branch(_, a, b) => success(a, plan) && success(b, plan),
    }
}

#[cfg(feature = "host")]
impl Prepared {
    /// Supply the adapter's fresh ID. Recheck the complete row before insertion
    /// because the model can constrain identity as well as the constant fields.
    pub(crate) fn candidate(&self, plan: &Plan, id: &str) -> Option<Row> {
        let mut row = self.initial.clone();
        row[self.identity] = Value::Text(id.to_owned());
        plan.safe(&row).then_some(row)
    }
}
