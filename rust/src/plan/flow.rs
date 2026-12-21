//! Compile the single-occurrence fragment. The source is checked against
//! the pinned publisher, and only the selected row is in scope at the sink.
use super::{
    Bindings, Body, Catalog, Check, Expr, Kind, Row, Shape, Value, application::Action,
    codec::Emission, expect, infra, runtime::NamedEvent, transitions::payload, valid_id,
};
use crate::Application;
use serde_json::{Value as Json, json};

#[derive(Clone)]
pub(crate) struct Flow {
    pub(crate) operation: usize,
    pub(crate) execution: infra::FlowExecution,
    producer: Option<usize>,
    source: Shape,
    enums: Catalog,
    predicate: Expr<usize>,
    columns: Vec<Expr<usize>>,
    key: Option<usize>,
    arguments: Vec<(String, Expr<usize>)>,
}

pub(crate) enum Work {
    Filtered,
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

impl Flow {
    pub(crate) fn starts_workflow(&self) -> bool {
        self.key.is_none()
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
                    let action = &app.ops[other.operation].action;
                    other.operation == p || matches!(action, Action::Workflow(w) if w.calls(p))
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

    pub(crate) fn link(app: &Application, spec: &infra::FlowPlan) -> Check<Self> {
        use infra::Stream;
        let resolve = |target: &super::Target| {
            app.ops
                .iter()
                .position(|op| op.id == target.id && op.revision == target.revision)
                .ok_or_else(|| format!("unknown operation {}@{}", target.id, target.revision))
        };
        let (source, enums, producer) = match &spec.stream {
            Stream::Changes(_) => {
                return Err("complete changes require a maintenance subscription".into());
            }
            Stream::Published(event, Some(producer)) => {
                let slot = resolve(producer)?;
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
        let empty = Shape(Vec::new());
        let input = Bindings {
            state: &source,
            command: &empty,
            enums: &enums,
            arithmetic: false,
        };
        let predicate = input.checked(spec.selection.predicate.clone(), Kind::Flag)?;
        let mut selected = Shape(Vec::new());
        let mut columns = Vec::new();
        for (name, expr) in &spec.selection.columns {
            let (bound, kind) = input.bind(expr.clone())?;
            selected.0.push((name.clone(), kind));
            columns.push(bound);
        }
        selected.validate(&enums, false)?;
        let operation = resolve(&spec.operation)?;
        let (key, shape) = match (&app.ops[operation].action, &spec.key) {
            (Action::Command(op), Some(name)) => {
                let (slot, kind) = selected.resolve(name)?;
                expect(kind, Kind::Text)?;
                for (_, kind) in &selected.0 {
                    if let Kind::Enum(id) = kind
                        && op.enums.contains_key(id)
                        && op.enums.get(id) != enums.get(id)
                    {
                        return Err("incompatible flow enum".into());
                    }
                }
                (Some(slot), &op.command)
            }
            (Action::Workflow(w), None) => (None, &w.input),
            _ => return Err("expected keyed command or workflow flow destination".into()),
        };
        let output = Bindings {
            state: &selected,
            ..input
        };
        let arguments = output.projection("flow", spec.arguments.clone(), shape)?;
        Ok(Self {
            execution: spec.execution.clone(),
            producer,
            operation,
            source,
            enums,
            predicate,
            columns,
            key,
            arguments,
        })
    }

    /// Broken source evidence stops settlement. Invalid destination input
    /// is a conclusive observation and must not block later occurrences.
    pub(crate) fn prepare(
        &self,
        app: &Application,
        stream: &infra::Stream,
        raw: Json,
    ) -> Check<Work> {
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
        let source = self.source.read(fields, &self.enums)?;
        if !self.predicate.test(&source, &[])? {
            return Ok(Work::Filtered);
        }
        let selected = self
            .columns
            .iter()
            .map(|e| e.eval(&source, &[]))
            .collect::<Check<Row>>()?;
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
            "selection":{"predicate":{"le":[{"lit":0},{"entity":"quantity"}]},
                         "columns":[["item",{"entity":"sku"}],["units",{"entity":"quantity"}]]},
            "key":"item","arguments":[["quantity",{"entity":"units"}]]
        }))
        .unwrap();
        let plan = Flow::link(&app, &spec).unwrap();
        let prepare = |sku: &str, n: i64| {
            plan.prepare(&app,&spec.stream,json!({
            "type":"fulfillment/stock-reserved","revision":1,"payload":{"sku":sku,"quantity":n}
        })).unwrap()
        };
        assert!(matches!(prepare("a", -1), Work::Filtered));
        assert!(matches!(prepare("a/b", 1), Work::Invalid(_)));
        assert!(matches!(prepare("a", 0), Work::Command(..)));
        assert!(matches!(prepare("a", i64::MAX), Work::Invalid(_)));
        assert!(
            matches!(prepare("a",7),Work::Command(id,args) if id=="a" && args==[Value::Integer(7)])
        );
        assert!(
            plan.prepare(&app, &spec.stream, json!({"sku":"a","quantity":7}))
                .is_err()
        );

        spec.stream =
            serde_json::from_value(json!({"changes":{"id":"orders","revision":1}})).unwrap();
        assert!(
            matches!(Flow::link(&app, &spec), Err(reason) if reason.contains("maintenance subscription"))
        );
    }
}
