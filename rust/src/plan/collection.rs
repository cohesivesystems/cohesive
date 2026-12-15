//! Link a bodyless create and command to the same scoped read projection.
use super::{Body, Check, Object, Plan};
#[cfg(feature = "host")]
use super::{Row, Value};
pub(crate) struct Prepared {
    #[cfg(feature = "host")]
    initial: Row,
    #[cfg(feature = "host")]
    identity: usize,
}

// A projected POST returns either the admitted read or a rejection code.
pub(super) fn check_projection(plan: &Plan, statuses: &[u16]) -> Check<()> {
    if !plan.command.0.is_empty() {
        return Err("collection command must be empty".into());
    }
    if !plan
        .guards
        .iter()
        .all(|(_, id)| (400..500).contains(&statuses[plan.outcomes[id].index]))
        || !success(&plan.body, plan, statuses)
    {
        return Err("projected commands require 2xx success and 4xx rejection".into());
    }
    Ok(())
}

impl Prepared {
    pub(super) fn initializer(plan: &Plan, partition: &str, initial: Object) -> Check<Self> {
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
            #[cfg(feature = "host")]
            initial,
            #[cfg(feature = "host")]
            identity: _identity,
        })
    }
}

fn success(body: &Body<usize>, plan: &Plan, statuses: &[u16]) -> bool {
    match body {
        Body::Ret(id) => (200..300).contains(&statuses[plan.outcomes[id].index]),
        Body::Set(_, _, next) | Body::Emit(_, next) => success(next, plan, statuses),
        Body::Branch(_, a, b) => success(a, plan, statuses) && success(b, plan, statuses),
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
