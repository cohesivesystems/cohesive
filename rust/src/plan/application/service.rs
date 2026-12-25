//! Resolve the declared interface only once, before publishing routes.
//! Membership includes the result authority. A successful commit projection
//! cannot authorize a full decision, a direct call or another observation.
use super::{Action, Check, Endpoint, Linker, check_target, valid_id};
use crate::plan::codec::{ServiceCall, ServiceDefinition};
use std::collections::{BTreeMap, BTreeSet};

impl Endpoint {
    pub(super) fn service_call(&self) -> ServiceCall {
        use ServiceCall::*;
        match self {
            Self::Http(_, _, t, _) | Self::JsonLines(_, t) => Invoke(t.clone()),
            Self::Decision(_, _, t, _, None) => Decision(t.clone()),
            Self::Decision(_, _, t, _, Some(q)) | Self::Action(_, _, t, _, q, ..) => {
                Action(t.clone(), q.clone())
            }
            Self::Transaction(_, _, _, t, _, q) => Transaction(t.clone(), q.clone()),
            Self::View(_, _, t, _) => View(t.clone()),
            Self::Admission(_, _, t, _) => Admit(t.clone()),
        }
    }
}

impl Linker {
    pub(super) fn check_service(
        &self,
        service: &ServiceDefinition,
        offered: &[ServiceCall],
        creates: &BTreeMap<usize, usize>,
    ) -> Check<()> {
        check_target(&service.target)?;
        if service.target.id.trim_ascii().is_empty() || service.operations.is_empty() {
            return Err("expected a named service with operations".into());
        }
        let mut contracts = BTreeSet::new();
        let mut previous = None;
        for (id, call) in &service.operations {
            if !valid_id(id) || previous.is_some_and(|last| last >= id) || !contracts.insert(call) {
                return Err(format!("{id}: ambiguous or noncanonical service operation"));
            }
            previous = Some(id);
            // A transport is free to bind only a subset. Even a member with
            // no route must reference definitions present in this artifact.
            if !self.valid_call(call, creates)? {
                return Err(format!("{id}: incompatible service operation"));
            }
        }
        for call in offered {
            if !contracts.contains(call) {
                return Err(format!(
                    "{}: undeclared service operation {call:?}",
                    service.target.id
                ));
            }
        }
        Ok(())
    }

    fn valid_call(&self, call: &ServiceCall, creates: &BTreeMap<usize, usize>) -> Check<bool> {
        let resolve = |t: &super::Target| self.resolve(t.clone());
        let operation = |t| resolve(t).map(|i| &self.ops[i]);
        Ok(match call {
            ServiceCall::Invoke(t) => {
                resolve(t)?;
                true
            }
            ServiceCall::Decision(t) => matches!(operation(t)?.action, Action::Command(_)),
            ServiceCall::Action(t, q) => {
                let i = resolve(t)?;
                let command = &self.ops[i];
                let query = operation(q)?;
                !creates.contains_key(&i)
                    && command.root == query.root
                    && matches!(command.action, Action::Command(_))
                    && matches!(query.action, Action::Query(_))
            }
            #[cfg(feature = "host")]
            ServiceCall::View(t) => matches!(&operation(t)?.action, Action::Catalog(q)
                if matches!(q.params.0.as_slice(), [(_, crate::plan::Kind::Text)])),
            #[cfg(feature = "host")]
            ServiceCall::Admit(t) => matches!(operation(t)?.action, Action::Workflow(_)),
            #[cfg(feature = "host")]
            ServiceCall::Transaction(t, q) => {
                matches!((&operation(t)?.action, &operation(q)?.action),
                (Action::Workflow(w), Action::Catalog(q)) if w.atomic_isolation.is_some()
                && matches!(q.params.0.as_slice(), [(_, crate::plan::Kind::Text)])
                && w.input.0 == q.params.0)
            }
            #[cfg(not(feature = "host"))]
            ServiceCall::View(_) | ServiceCall::Admit(_) | ServiceCall::Transaction(..) => false,
        })
    }
}
