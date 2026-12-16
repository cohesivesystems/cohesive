//! Local single-responder profile. A turn never calls an adapter under the
//! entity borrow. The owner routes the ticket, then supplies a typed settlement.
//! All commands go through the regular application linker and decision engine.
use super::{
    Artifact, Bindings, Body, Catalog, Check, Expr, Plan, Row, Shape,
    application::{Action, Application},
    codec::process::{InteractionSpec, REQUEST_PROFILE, REQUEST_STAGES, RequestSchema, Settlement},
    frame::package_application,
    model::enum_catalog,
    transitions::payload,
};
use serde_json::{Value as Json, json, value::RawValue};
use std::sync::Arc;

/// Receiver selection requires the whole contract, independently of the producer.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RequestPin {
    /// Stable interaction ID.
    pub id: String,
    /// Exact contract revision.
    pub revision: u64,
    /// Canonical digest of the layouts and enum dependencies.
    pub fingerprint: String,
}

/// One deployment-owned destination. Replicas are behind this logical name.
pub struct Receiver {
    /// Adapter address within this deployment.
    pub name: String,
    /// The exact contract the adapter implements.
    pub contract: RequestPin,
}

type Projection = Vec<(String, Expr<usize>)>;

/// Admitted immutable program for one seeded entity and one request boundary.
pub struct InteractionPlan {
    pin: RequestPin,
    settlement: Settlement,
    start: Plan,
    success: Plan,
    failure: Plan,
    payload: Projection,
    success_args: Projection,
    failure_args: Projection,
    output: Shape,
    errors: Shape,
    enums: Catalog,
    seed: Row,
}

impl InteractionPlan {
    /// Decode a digest envelope produced with [crate::package] over Lean's
    /// verified interaction. The nested application is private to this plan.
    /// # Errors
    /// Rejects invalid contracts, unverified stages, ambiguous or incompatible
    /// handler bindings, extra operations, and unsupported repository guarantees.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        if bytes.len() > super::codec::FRAME_LIMIT {
            return Err("interaction artifact too large".into());
        }
        let raw = Artifact::verified_model(bytes)?;
        let spec: InteractionSpec<&RawValue> =
            serde_json::from_str(raw).map_err(|e| format!("request program: {e}"))?;
        if spec.profile != REQUEST_PROFILE {
            return Err(format!(
                "unsupported interaction profile '{}'",
                spec.profile
            ));
        }
        let mut app = Application::load(package_application(spec.program.get())?.as_bytes())?;
        if app.roots.len() != 1
            || app.ops.len() != 3
            || app.lines.len() != 3
            || !app.routes.is_empty()
            || app.durable
            || app.receipts.is_some()
        {
            return Err("expected one volatile root with three private commands".into());
        }
        let mut stages = app.ops.drain(..).enumerate();
        let mut stage = |role: &str| -> Check<Plan> {
            let Some((index, op)) = stages.next() else {
                return Err("missing stage".into());
            };
            let Action::Command(plan) = op.action else {
                return Err("expected a local command".into());
            };
            if app.lines.get(role) != Some(&index) || plan.outputs.is_none() || !plan.has_domain() {
                return Err(format!("invalid {role} command binding"));
            }
            Ok(*plan)
        };
        let [start, success, failure] = REQUEST_STAGES;
        let start = stage(start)?;
        let success = stage(success)?;
        let failure = stage(failure)?;
        if start.operation != app.id || start.seeds.len() != 1 {
            return Err("expected one seeded interaction subject".into());
        }
        let ((partition, _), seed) = start.seeds.iter().next().ok_or("missing seed")?;
        if partition != &app.partition {
            return Err("seed outside interaction partition".into());
        }
        if spec.settlement == Settlement::InlineReply {
            // A forged write here would otherwise be silently discarded.
            let Body::Ret(case) = &start.body else {
                return Err("inline admission must be guard-only".into());
            };
            if start.outputs != success.outputs
                || !matches!(&failure.body, Body::Ret(id) if id == case)
                || !matches!(&failure.guards[..], [(Expr::Lit(super::Value::Flag(false)), id)] if id == case)
                || start.outputs.as_ref().map(|o| &o.outcome)
                    != failure.outputs.as_ref().map(|o| &o.outcome)
            {
                return Err("invalid inline response contract".into());
            }
        }
        let pin = super::realization::request_pin(&spec.contract)?;
        let RequestSchema {
            input,
            output,
            errors,
            enums,
            ..
        } = spec.contract;
        let enums = enum_catalog(enums)?;
        for shape in [&input, &output, &errors] {
            shape.validate(&enums, false)?;
            for (_, kind) in &shape.0 {
                kind.scalar()?;
            }
        }
        for plan in [&start, &success, &failure] {
            for (id, schema) in &plan.enums {
                if enums.get(id).is_some_and(|old| old != schema) {
                    return Err(format!("conflicting request enum '{id}'"));
                }
            }
        }
        let bind = |state, command| Bindings {
            state,
            command,
            enums: &enums,
            arithmetic: false,
        };
        let payload =
            bind(&start.state, &start.command).projection("request", spec.payload, &input)?;
        let success_args =
            bind(&start.command, &output).projection("reply", spec.success, &success.command)?;
        let failure_args =
            bind(&start.command, &errors).projection("failure", spec.failure, &failure.command)?;
        Ok(Self {
            seed: seed.clone(),
            pin,
            settlement: spec.settlement,
            start,
            success,
            failure,
            payload,
            success_args,
            failure_args,
            output,
            errors,
            enums,
        })
    }

    /// Inspect the exact demand before selecting an adapter.
    pub fn requirement(&self) -> &RequestPin {
        &self.pin
    }

    /// Bind one logical responder and reserve a finite lifetime receipt budget.
    /// # Errors
    /// Fails before any dispatch for missing or ambiguous bindings, invalid
    /// names, incompatible contracts or a zero budget.
    pub fn bind(self, receivers: &[Receiver], capacity: usize) -> Check<InteractionRuntime> {
        let [receiver] = receivers else {
            return Err("request requires exactly one receiver".into());
        };
        if receiver.name.trim().is_empty() || receiver.contract != self.pin {
            return Err("receiver does not implement this exact request contract".into());
        }
        if capacity == 0 {
            return Err("expected a positive request budget".into());
        }
        Ok(InteractionRuntime {
            row: self.seed.clone(),
            plan: self,
            receiver: receiver.name.clone(),
            owner: Arc::new(()),
            entries: vec![],
            generation: 0,
            capacity,
        })
    }
}

/// Opaque local reply capability. Cloning it preserves the same correlation.
/// The adapter supplies only the terminal payload, never a handler or entity.
#[derive(Debug, Clone)]
pub struct RequestTicket {
    owner: Arc<()>,
    slot: usize,
    receiver: String,
    payload: Json,
}

impl RequestTicket {
    /// The single destination selected at binding.
    pub fn receiver(&self) -> &str {
        &self.receiver
    }
    /// Validated outbound data, evaluated on the original observation.
    pub fn payload(&self) -> &Json {
        &self.payload
    }
}

/// Observable result of an initiating turn.
#[derive(Debug)]
pub enum Turn {
    /// A guard rejected the command. No dispatch or commit occurred.
    Rejected(Json),
    /// Deliver this ticket once. Only deferred requests expose a committed decision here.
    Waiting {
        /// The outbound request and capability to settle it.
        request: RequestTicket,
        /// Published state and events, absent while an inline calculation waits.
        committed: Option<Json>,
    },
}

/// Stable result of consuming one reply.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Resolution {
    /// An intervening commit invalidated an inline snapshot. No writes or events.
    Superseded,
    /// The authored handler's decision, including business rejections.
    Decision(Json),
}

struct Entry {
    generation: usize,
    command: Row,
    settled: Option<(Result<Json, Json>, Resolution)>,
}

/// One volatile entity owner. Callers release the mutable borrow before
/// doing IO. Dropping the owner loses pending tickets and receipts.
pub struct InteractionRuntime {
    row: Row,
    plan: InteractionPlan,
    receiver: String,
    owner: Arc<()>,
    generation: usize,
    entries: Vec<Entry>,
    capacity: usize,
}

impl InteractionRuntime {
    /// Inspect the last committed row. Inline pending writes are never visible.
    pub fn snapshot(&self) -> Json {
        json!(self.plan.start.state.object(&self.row))
    }

    /// Run admission and prepare the request before publishing any change.
    /// Each call starts a new invocation. No IO occurs inside this turn.
    /// # Errors
    /// Rejects malformed commands, exhausted receipt capacity or unsafe evaluation.
    pub fn start(&mut self, input: Json) -> Check<Turn> {
        let plan = &self.plan.start;
        let command = plan.command_row(input).map_err(|e| e.first())?;
        let decision = plan.decide(&self.row, &command)?;
        if !decision.applied {
            return Ok(Turn::Rejected(json!(decision.response(plan))));
        }
        if self.entries.len() >= self.capacity {
            return Err("interaction receipt budget exhausted".into());
        }
        let request = RequestTicket {
            owner: self.owner.clone(),
            slot: self.entries.len(),
            receiver: self.receiver.clone(),
            payload: json!(payload(&self.plan.payload, &self.row, &command)?),
        };
        let committed = if self.plan.settlement == Settlement::Deferred {
            let result = json!(decision.response(plan));
            self.row = decision.after;
            self.generation += 1;
            Some(result)
        } else {
            None
        };
        self.entries.push(Entry {
            generation: self.generation,
            command,
            settled: None,
        });
        Ok(Turn::Waiting { request, committed })
    }

    pub(super) fn pending(&self, ticket: &RequestTicket) -> Check<()> {
        if !Arc::ptr_eq(&self.owner, &ticket.owner) {
            return Err("foreign reply channel".into());
        }
        if self
            .entries
            .get(ticket.slot)
            .is_none_or(|e| e.settled.is_some())
        {
            return Err("request is not pending".into());
        }
        Ok(())
    }

    /// Consume a successful result or a declared domain failure. Transport
    /// failure is neither. An identical retry returns the stored resolution.
    /// # Errors
    /// Foreign tickets, malformed replies, conflicting redelivery and failed
    /// evaluation return an error without changing state or consuming a new reply.
    pub fn settle(
        &mut self,
        ticket: &RequestTicket,
        reply: Result<Json, Json>,
    ) -> Check<Resolution> {
        if !Arc::ptr_eq(&self.owner, &ticket.owner) {
            return Err("foreign reply channel".into());
        }
        let entry = self.entries.get_mut(ticket.slot).ok_or("unknown request")?;
        if let Some((prior, outcome)) = &entry.settled {
            if prior != &reply {
                return Err("conflicting reply".into());
            }
            return Ok(outcome.clone());
        }
        let plan = &self.plan;
        let (data, shape, route, args) = match &reply {
            Ok(v) => (v, &plan.output, &plan.success, &plan.success_args),
            Err(v) => (v, &plan.errors, &plan.failure, &plan.failure_args),
        };
        let fields = data.as_object().ok_or("expected a reply record")?;
        if fields.len() != shape.0.len() {
            return Err("unexpected reply fields".into());
        }
        let response = shape.read(fields.clone(), &plan.enums)?;
        let outcome =
            if plan.settlement == Settlement::InlineReply && entry.generation != self.generation {
                Resolution::Superseded
            } else {
                let input = json!(payload(args, &entry.command, &response)?);
                let command = route.command_row(input).map_err(|e| e.first())?;
                let decision = route.decide(&self.row, &command)?;
                let result = Resolution::Decision(json!(decision.response(route)));
                if decision.applied {
                    self.row = decision.after;
                    self.generation += 1;
                }
                result
            };
        entry.settled = Some((reply, outcome.clone()));
        Ok(outcome)
    }
}
