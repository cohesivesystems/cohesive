//! Compile the single-occurrence fragment. The source is checked against
//! the pinned publisher, and only the selected row is in scope at the sink.
use super::{
    Bindings, Body, Catalog, Check, Expr, Kind, Row, Shape, Value,
    application::Action,
    codec::{ComputationSpec, Emission},
    computation::{ComputationPlan, windows::Window},
    expect, infra,
    runtime::NamedEvent,
    transitions::payload,
    valid_id,
};
use crate::Application;
use serde_json::{Value as Json, json};
use std::{collections::BTreeMap, sync::Arc};

/// A deployment has one exact definition per operator ID. Equal uses share
/// prepared slots while retaining independent delivery and settlement.
pub(crate) type Operators<'a> = BTreeMap<&'a str, (&'a ComputationSpec, Arc<ComputationPlan>)>;

#[derive(Clone)]
pub(crate) struct Flow {
    pub(crate) sink: Destination,
    pub(crate) execution: infra::FlowExecution,
    producer: Option<usize>,
    computation: Arc<ComputationPlan>,
}

/// Shared terminal mapping for stream flows and confirmed protocol messages.
#[derive(Clone)]
pub(crate) struct Destination {
    pub(crate) operation: usize,
    key: Option<usize>,
    arguments: Vec<(String, Expr<usize>)>,
}

pub(crate) enum Work {
    Filtered,
    Late,
    Invalid(Json),
    Command(String, Row),
    Start(Json),
}

// A declared vocabulary alone cannot establish a publication site.
fn emits(body: &Body<usize>, event: &super::Target) -> bool {
    match body {
        Body::Ret(_) => false,
        Body::Set(_, _, next) => emits(next, event),
        Body::Branch(_, a, b) => emits(a, event) || emits(b, event),
        Body::Emit(fact, next) => {
            matches!(fact, Emission::Named(t, _) if t == event) || emits(next, event)
        }
    }
}

impl ComputationSpec {
    pub(crate) fn windowed(&self) -> bool {
        self.scan.as_ref().is_some_and(|scan| scan.window.is_some())
    }

    pub(crate) fn is_stateful(&self) -> bool {
        self.scan.is_some()
    }
}

impl Flow {
    pub(crate) fn starts_workflow(&self) -> bool {
        self.sink.starts_workflow()
    }
    pub(crate) fn publisher<'a>(&self, app: &'a Application) -> Option<&'a str> {
        self.producer.map(|i| app.ops[i].id.as_str())
    }

    /// A filter is not a proof of termination. Eliminate all roots until
    /// no direction can produce another, including calls inside workflows.
    pub(crate) fn check_feedback<'a>(
        app: &Application,
        flows: impl Iterator<Item = &'a Self>,
    ) -> Check<()> {
        let mut remaining: Vec<_> = flows.collect();
        while !remaining.is_empty() {
            let mut next = Vec::new();
            for f in &remaining {
                let Some(p) = f.producer else { continue };
                if remaining.iter().any(|other| {
                    let action = &app.ops[other.sink.operation].action;
                    other.sink.operation == p || matches!(action, Action::Workflow(w) if w.calls(p))
                }) {
                    next.push(*f);
                }
            }
            if next.len() == remaining.len() {
                return Err("unsupported flow feedback".into());
            }
            remaining = next;
        }
        Ok(())
    }

    pub(crate) fn link<'a>(
        app: &Application,
        spec: &'a infra::FlowPlan,
        operators: &mut Operators<'a>,
    ) -> Check<Self> {
        use infra::Stream;
        let (source, enums, producer) = match &spec.stream {
            Stream::Changes(_) => {
                return Err("complete changes require a maintenance subscription".into());
            }
            Stream::Published(event, Some(producer)) => {
                let slot = resolve(app, producer)?;
                let Action::Command(op) = &app.ops[slot].action else {
                    return Err("expected emitting command".into());
                };
                let (_, shape) = op
                    .outputs
                    .as_ref()
                    .and_then(|o| o.events.as_ref())
                    .and_then(|events| events.iter().find(|(id, _)| id == event))
                    .filter(|_| emits(&op.body, event))
                    .ok_or("missing publication site")?;
                (shape.clone(), op.enums.clone(), Some(slot))
            }
            Stream::Published(_, None) => return Err("flow requires exact publisher".into()),
            Stream::Updates(u) => (
                Shape(
                    u.columns
                        .iter()
                        .map(|c| (c.label.clone(), Kind::Text))
                        .collect(),
                ),
                Catalog::new(),
                None,
            ),
        };
        let definition = &spec.computation;
        let id = definition.target.id.as_str();
        let computation = if let Some((prior, plan)) = operators.get(id) {
            if *prior != definition {
                return Err(format!("conflicting computation '{id}'"));
            }
            Arc::clone(plan)
        } else {
            let plan = Arc::new(
                ComputationPlan::prepare(definition.clone())
                    .map_err(|e| format!("{id}@{}: {e}", definition.target.revision))?,
            );
            operators.insert(id, (definition, Arc::clone(&plan)));
            plan
        };
        if source != computation.input {
            return Err(format!("{id}: computation input does not match stream"));
        }
        for (_, kind) in &source.0 {
            if let Kind::Enum(name) = kind
                && enums.get(name) != computation.enums.get(name)
            {
                return Err(format!("{id}: incompatible source enum '{name}'"));
            }
        }
        let sink = Destination::link(
            app,
            &computation.output,
            &spec.operation,
            &spec.key,
            &spec.arguments,
            enums,
            &computation.enums,
        )?;
        Ok(Self {
            execution: spec.execution.clone(),
            producer,
            computation,
            sink,
        })
    }

    /// Validate the complete input before looking up private state.
    pub(crate) fn read(&self, stream: &infra::Stream, raw: Json) -> Check<Row> {
        let fields = match stream {
            infra::Stream::Changes(_) => {
                return Err("complete changes require a maintenance subscription".into());
            }
            infra::Stream::Published(event, _) => {
                let envelope: NamedEvent<String, super::Object> =
                    serde_json::from_value(raw).map_err(|_| "malformed flow event")?;
                if envelope.r#type != event.id || envelope.revision != event.revision {
                    return Err("incorrect flow event revision".into());
                }
                envelope.payload
            }
            infra::Stream::Updates(_) => {
                serde_json::from_value(raw).map_err(|_| "expected update row")?
            }
        };
        self.computation.input.read(fields, &self.computation.enums)
    }

    pub(crate) fn window(&self, row: &Row) -> Check<Option<Window>> {
        self.computation.window(row)
    }

    pub(crate) fn closed_through(&self, watermark: i64) -> Check<i64> {
        self.computation.closed_through(watermark)
    }

    /// Use a bounded storage key even for very long input text. The actual
    /// key is independently checked inside the checkpoint on every restore.
    pub(crate) fn cell(&self, row: &Row, window: Option<Window>) -> Check<Option<String>> {
        Ok(self.computation.cell(row)?.map(|key| match window {
            None => super::fingerprint(key),
            Some(w) => super::fingerprint(&format!("{}:{key}", w.start)),
        }))
    }

    /// A filtered or invalid destination is conclusive. Return the candidate
    /// checkpoint alongside the decision so only the transaction can publish it.
    pub(crate) fn prepare(
        &self,
        app: &Application,
        input: &Row,
        prior: Option<Json>,
        window: Option<Window>,
    ) -> Check<(Work, Option<Json>)> {
        let (selected, checkpoint) = if self.computation.cell(input)?.is_some() {
            let prior = prior
                .map(|raw| {
                    if !raw.is_object() {
                        return Err("malformed scan checkpoint");
                    }
                    serde_json::from_value(raw).map_err(|_| "malformed scan checkpoint")
                })
                .transpose()?;
            let (checkpoint, selected) = self.computation.advance(input, prior, window)?;
            (selected, Some(json!(checkpoint)))
        } else {
            if prior.is_some() {
                return Err("unexpected scan checkpoint".into());
            }
            (self.computation.project(input)?, None)
        };
        Ok((self.sink.prepare(app, selected)?, checkpoint))
    }
}

pub(super) fn resolve(app: &Application, target: &super::Target) -> Check<usize> {
    app.ops
        .iter()
        .position(|op| op.id == target.id && op.revision == target.revision)
        .ok_or_else(|| format!("unknown operation {}@{}", target.id, target.revision))
}

impl Destination {
    pub(crate) fn starts_workflow(&self) -> bool {
        self.key.is_none()
    }

    pub(crate) fn link(
        app: &Application,
        selected: &Shape,
        target: &super::Target,
        key_name: &Option<String>,
        arguments: &[(String, Expr<String>)],
        mut enums: Catalog,
        source_enums: &Catalog,
    ) -> Check<Self> {
        let operation = resolve(app, target)?;
        let (key, shape, destination) = match (&app.ops[operation].action, key_name) {
            (Action::Command(op), Some(name)) => {
                let (slot, kind) = selected.resolve(name)?;
                expect(kind, Kind::Text)?;
                (Some(slot), &op.command, Some(&op.enums))
            }
            (Action::Workflow(w), None) => (None, &w.input, None),
            _ => return Err("expected keyed command or workflow flow destination".into()),
        };
        // Sink expressions may refer to application enum literals that the
        // pure operator never uses. Keep those out of its standalone pin.
        for (id, schema) in source_enums.iter().chain(destination.into_iter().flatten()) {
            if enums.get(id).is_some_and(|prior| prior != schema) {
                return Err(format!("incompatible flow enum '{id}'"));
            }
            enums.entry(id.clone()).or_insert_with(|| schema.clone());
        }
        let output = Bindings {
            state: selected,
            command: &Shape(Vec::new()),
            enums: &enums,
            arithmetic: false,
        };
        let arguments = output.projection("flow", arguments.to_vec(), shape)?;
        Ok(Self {
            operation,
            key,
            arguments,
        })
    }

    pub(crate) fn prepare(&self, app: &Application, selected: Option<Row>) -> Check<Work> {
        let Some(selected) = selected else {
            return Ok(Work::Filtered);
        };
        let args = json!(payload(&self.arguments, &selected, &Vec::new())?);
        match &app.ops[self.operation].action {
            Action::Command(op) => {
                let Some(Value::Text(key)) = self.key.map(|i| &selected[i]) else {
                    return Err("missing flow key".into());
                };
                if !valid_id(key) {
                    return Ok(Work::Invalid(json!("invalidKey")));
                }
                Ok(match op.command_row(args) {
                    Ok(row) => Work::Command(key.clone(), row),
                    Err(issues) => Work::Invalid(json!(issues)),
                })
            }
            Action::Workflow(w) => Ok(
                match w.bind(
                    app,
                    serde_json::from_value(args.clone())
                        .map_err(|_| "expected workflow arguments")?,
                ) {
                    Ok(_) => Work::Start(args),
                    Err(reason) => Work::Invalid(json!(reason)),
                },
            ),
            _ => Err("unexpected flow target".into()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn projected_key_and_input_are_checked_before_dispatch() {
        let fixture: Json = serde_json::from_str(include_str!("storage_vectors.json")).unwrap();
        let bytes = crate::package(&fixture["model"].to_string()).unwrap();
        let app = Application::load(bytes.as_bytes()).unwrap();
        let mut spec: infra::FlowPlan = serde_json::from_value(json!({
            "target":{"id":"test/refund","revision":1},
            "stream":{"published":[{"id":"fulfillment/stock-reserved","revision":1},
                                     {"id":"fulfillment/reserve","revision":2}]},
            "requires":{"delivery":"atLeastOnce","ordering":"unordered","recovery":"untilSettled","settlement":"commandOnce"},
            "execution":{"batchSize":16,"idleMs":50,"retryMs":25,"maxRetryMs":1000},
            "realization":{"connection":"primary","variant":serde_json::from_str::<Json>(infra::RETAINED_COMMANDS).unwrap()},
            "operation":{"id":"fulfillment/release","revision":1},
            "computation":{"profile":super::super::codec::COMPUTATION_PROFILE,
                "target":{"id":"test/operator","revision":1},
                "input":[["sku","text"],["quantity","integer"]],
                "output":[["item","text"],["units","integer"]],"enums":[],
                "body":{"predicate":{"le":[{"lit":0},{"entity":"quantity"}]},
                         "columns":[["item",{"entity":"sku"}],["units",{"entity":"quantity"}]]}},
            "key":"item","arguments":[["quantity",{"entity":"units"}]]
        }))
        .unwrap();
        let mut operators = Operators::new();
        let plan = Flow::link(&app, &spec, &mut operators).unwrap();
        let mut sibling = spec.clone();
        sibling.target.id = "test/other".into();
        let other = Flow::link(&app, &sibling, &mut operators).unwrap();
        assert!(Arc::ptr_eq(&plan.computation, &other.computation));
        let standalone = crate::package(&json!(spec.computation).to_string()).unwrap();
        let detached = ComputationPlan::load(standalone.as_bytes()).unwrap();
        assert_eq!(plan.computation.explain(), detached.explain());
        let mut conflict = spec.clone();
        conflict.computation.body.predicate = Expr::Lit(Value::Flag(true));
        assert!(
            matches!(Flow::link(&app, &conflict, &mut operators), Err(e) if e.contains("conflicting computation"))
        );
        let mut wrong = spec.clone();
        wrong.computation.input.0.swap(0, 1);
        assert!(
            matches!(Flow::link(&app, &wrong, &mut Operators::new()), Err(e) if e.contains("input does not match stream"))
        );
        let prepare = |sku: &str, n: i64| {
            let row = plan.read(&spec.stream,json!({
            "type":"fulfillment/stock-reserved","revision":1,"payload":{"sku":sku,"quantity":n}
        })).unwrap();
            plan.prepare(&app, &row, None, None).unwrap().0
        };
        assert!(matches!(prepare("a", -1), Work::Filtered));
        assert!(matches!(prepare("a/b", 1), Work::Invalid(_)));
        assert!(matches!(prepare("a", 0), Work::Command(..)));
        assert!(matches!(prepare("a", i64::MAX), Work::Invalid(_)));
        assert!(
            matches!(prepare("a",7),Work::Command(id,args) if id=="a" && args==[Value::Integer(7)])
        );
        assert!(
            plan.read(&spec.stream, json!({"sku":"a","quantity":7}))
                .is_err()
        );

        spec.stream =
            serde_json::from_value(json!({"changes":{"id":"orders","revision":1}})).unwrap();
        assert!(
            matches!(Flow::link(&app, &spec, &mut Operators::new()), Err(reason) if reason.contains("maintenance subscription"))
        );
    }
}
