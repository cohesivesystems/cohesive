//! The external finalizer receives exactly the immutable root input and
//! cancellation context. Its reply must name this particular attempt.
use super::*;
use crate::plan::{
    application::check_target,
    codec::process::{Child, Effect, MAX_FINALIZER_MS, Ownership},
};

pub(crate) struct Finalizer {
    child: Child,
    input: Shape,
    acknowledgement: Shape,
    #[cfg_attr(not(all(unix, feature = "databases")), allow(dead_code))]
    pub(crate) timeout_ms: i64,
}

impl Finalizer {
    pub(super) fn link(parent: &Prepared, effect: Effect, timeout: Option<u64>) -> Check<Self> {
        let (Effect::CancellationFinalizer { child }, Some(ms @ 1..=MAX_FINALIZER_MS)) =
            (effect, timeout)
        else {
            return Err("expected bounded request finalizer".into());
        };
        check_target(&child.process)?;
        check_target(&child.contract)?;
        if child.cancellation != Ownership::Propagate
            || child.returned.trim().is_empty()
            || child.failed.trim().is_empty()
            || child.failed == child.returned
            || parent.atomic_isolation.is_some()
            || !parent.scopes.is_empty()
        {
            return Err("invalid cancellation protocol".into());
        }
        let context = Shape(
            ["attemptId", "commandId", "processInstanceId", "reasonCode"]
                .into_iter()
                .map(|name| (name.into(), Kind::Text))
                .collect(),
        );
        Ok(Self {
            child,
            timeout_ms: ms as i64,
            input: Shape(vec![
                ("cancellation".into(), Kind::Object(Box::new(context))),
                ("input".into(), Kind::Object(Box::new(parent.input.clone()))),
            ]),
            acknowledgement: Shape(vec![("attemptId".into(), Kind::Text)]),
        })
    }

    pub(super) fn signature(&self) -> crate::plan::effects::Call<'_> {
        (
            &self.child.contract,
            Some((
                &self.child.process,
                &self.input,
                Some(&self.acknowledgement),
            )),
        )
    }

    #[cfg(all(unix, feature = "databases"))]
    pub(crate) fn request(
        &self,
        key: String,
        input: Json,
        context: Json,
    ) -> crate::plan::journal::Pending {
        crate::plan::journal::Pending::Request {
            key,
            request: self.child.contract.clone(),
            receipt_schema: self.child.process.clone(),
            scope: "cancellation".into(),
            input: Object::from_iter([("input".into(), input), ("cancellation".into(), context)]),
            accept: self.child.returned.clone(),
            refuse: self.child.failed.clone(),
            reply: Some(self.acknowledgement.clone()),
        }
    }

    #[cfg(all(unix, feature = "databases"))]
    pub(crate) fn acknowledged(
        &self,
        action: &crate::plan::journal::Action,
        attempt: &str,
    ) -> bool {
        matches!(action,crate::plan::journal::Action::Replied{case,value,receipt}
            if case==&self.child.returned && !receipt.is_empty() && value==&serde_json::json!({"attemptId":attempt}))
    }
}
