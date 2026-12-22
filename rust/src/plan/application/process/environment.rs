//! Continuation types are checked on each path before admission. Replay fills
//! the corresponding frame from journal observations, never from a fresh read.
use super::*;

pub(super) struct Projection {
    pub name: String,
    pub field: Option<String>,
    pub kind: Kind,
}

impl Projection {
    pub(super) fn new(
        name: String,
        field: String,
        kind: Kind,
        schema: Option<Target>,
    ) -> Check<Self> {
        let id = match kind {
            Kind::Integer => "scalar/integer",
            Kind::Flag => "scalar/flag",
            Kind::Text => "scalar/text",
            _ => return Err("expected scalar task result".into()),
        };
        if schema.is_some_and(|s| s.id != id || s.revision != 1) {
            return Err("continuation schema disagrees with operation result".into());
        }
        Ok(Self {
            name,
            field: Some(field),
            kind,
        })
    }

    // Text is the public representation, but a replayed outcome must still
    // belong to the pinned transition's declared result cases.
    pub(super) fn check_outcome(&self, action: &Action, raw: &Json) -> Check<()> {
        if let Action::Command(plan) = action {
            let token = match self.field.as_deref() {
                Some("outcome") => raw,
                None => &raw["outcome"],
                _ => return Ok(()),
            };
            if !plan
                .outcomes
                .values()
                .any(|case| Some(case.wire.as_str()) == token.as_str())
            {
                return Err("undeclared recorded transition outcome".into());
            }
        }
        Ok(())
    }

    // A whole result is pinned to its producer. Only the declared point
    // projection or the public decision fields enter the journal.
    pub(super) fn record(
        name: String,
        shape: Shape,
        producer: &Target,
        schema: Option<Target>,
    ) -> Check<Self> {
        if schema.as_ref() != Some(producer) {
            return Err("result contract must match the pinned operation".into());
        }
        if shape
            .0
            .iter()
            .any(|(_, k)| !matches!(k, Kind::Flag | Kind::Integer | Kind::Text))
        {
            return Err("expected scalar fields in workflow result".into());
        }
        Ok(Self {
            name,
            field: None,
            kind: Kind::Object(Box::new(shape)),
        })
    }
}

// The compiler constructs steps before traversing their control-flow edges.
// Each expression has exactly one owner, so link its slots once when the
// dominating environment is known, before the program can be admitted.
pub(super) struct Formula {
    source: Expr<BoundOperand>,
    linked: std::sync::OnceLock<Expr<collections::Slot>>,
}

impl Formula {
    // Scoped corrections must forward at least one field of their own
    // committed receipt directly, even if other fields are computed.
    pub(super) fn forwards(&self, binding: &str) -> bool {
        matches!(&self.source,Expr::Entity(BoundOperand::Value(path)) if path.len()>1 && path[0]==binding)
    }

    pub(super) fn new(source: Expr<BoundOperand>) -> Self {
        Self {
            source,
            linked: Default::default(),
        }
    }
    pub(super) fn link(&self, env: &Environment, input: &Shape, expected: Kind) -> Check<()> {
        expect(self.infer(env, input)?, expected)
    }

    // Initial state and progress obtain their scalar type from the expression.
    pub(super) fn infer(&self, env: &Environment, input: &Shape) -> Check<Kind> {
        let (expr, kind) = Bindings {
            state: &env.layout,
            command: input,
            enums: &Catalog::new(),
            arithmetic: true,
        }
        .bind(self.source.clone())?;
        kind.scalar()?;
        self.linked
            .set(expr)
            .map_err(|_| "shared process expression".to_owned())?;
        Ok(kind)
    }
    pub(super) fn eval(&self, values: &[Value], input: &[Value]) -> Check<Value> {
        self.linked
            .get()
            .ok_or("unlinked process expression")?
            .eval(values, input)
    }
}

pub(super) struct Operand {
    pub expr: Formula,
    pub slot: usize,
    pub kind: Kind,
}

// Keep the visible shape and values in the same canonical order, as in a
// process token. A formula borrows the row without copying prior records.
// Receipts share the namespace but have no slot in the expression layout.
#[derive(Clone)]
pub(super) struct Environment<T = ()> {
    pub(super) layout: Shape,
    values: Vec<T>,
    receipts: BTreeMap<String, (Target, T)>,
    pub(super) obligations: BTreeMap<String, inbound::Obligation>,
}

impl<T> Default for Environment<T> {
    fn default() -> Self {
        Self {
            layout: Shape(vec![]),
            values: vec![],
            receipts: BTreeMap::new(),
            obligations: BTreeMap::new(),
        }
    }
}

impl<T> Environment<T> {
    fn position(&self, name: &str) -> Result<usize, usize> {
        self.layout
            .0
            .binary_search_by(|(key, _)| key.as_str().cmp(name))
    }

    pub(super) fn bind(
        &mut self,
        name: &str,
        kind: &Kind,
        receipt: Option<&Target>,
        value: T,
    ) -> Check<()> {
        let slot = self.position(name);
        if name == "input" || !valid_id(name) || slot.is_ok() || self.receipts.contains_key(name) {
            return Err(format!("invalid or duplicate continuation binding {name}"));
        }
        if let Some(schema) = receipt {
            expect(kind.clone(), Kind::Text)?;
            self.receipts
                .insert(name.to_owned(), (schema.clone(), value));
        } else {
            let index = slot.expect_err("new binding");
            self.layout.0.insert(index, (name.to_owned(), kind.clone()));
            self.values.insert(index, value);
        }
        Ok(())
    }

    pub(super) fn receipt(&self, name: &str) -> Check<&T> {
        self.receipts
            .get(name)
            .map(|(_, v)| v)
            .ok_or_else(|| format!("missing confirmed receipt {name}"))
    }

    // Recurrence may carry an accepted receipt under its exact contract.
    pub(super) fn resolve(&self, name: &str) -> Check<(&Kind, Option<&Target>, &T)> {
        if let Some((schema, value)) = self.receipts.get(name) {
            return Ok((&Kind::Text, Some(schema), value));
        }
        let i = self
            .position(name)
            .map_err(|_| format!("unbound continuation value {name}"))?;
        Ok((&self.layout.0[i].1, None, &self.values[i]))
    }
}

impl Environment {
    pub(super) fn success(&mut self, step: &Step, input: &Shape) -> Check<()> {
        for arg in &step.operands {
            arg.expr.link(self, input, arg.kind.clone())?;
        }
        if let Some(p) = &step.projection {
            self.bind(&p.name, &p.kind, None, ())?;
        }
        Ok(())
    }
}

impl Environment<Value> {
    pub(super) fn row(&self) -> &Row {
        &self.values
    }

    pub(super) fn project(&mut self, output: &Projection, raw: Json) -> Check<()> {
        let value = if let Kind::Object(shape) = &output.kind {
            let Json::Object(fields) = raw else {
                return Err("invalid recorded result object".into());
            };
            if fields.len() != shape.0.len() {
                return Err("recorded result fields differ from projection".into());
            }
            Value::Object(shape.read(fields, &Catalog::new())?)
        } else {
            let value: Value =
                serde_json::from_value(raw).map_err(|_| "invalid recorded scalar")?;
            expect(value.kind()?, output.kind.clone())?;
            value
        };
        self.bind(&output.name, &output.kind, None, value)
    }
}

impl Step {
    pub(super) fn arguments(
        &self,
        base: Option<&Row>,
        frame: &Frame,
        input: &Row,
    ) -> Check<Option<Row>> {
        if self.operands.is_empty() {
            return Ok(None);
        }
        let mut row = base.ok_or("missing command template")?.clone();
        let values = frame.results.row();
        for arg in &self.operands {
            row[arg.slot] = arg.expr.eval(values, input)?;
        }
        Ok(Some(row))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn only_the_present_edge_can_supply_an_operand() {
        let read = Step {
            projection: Some(
                Projection::new("count".into(), "available".into(), Kind::Integer, None).unwrap(),
            ),
            operands: vec![],
            operation: 0,
            key: Some(0),
            payload: None,
            copies: vec![],
        };
        let absent = Environment::default();
        let mut present = absent.clone();
        let input = Shape(vec![]);
        present.success(&read, &input).unwrap();
        let arg = || Formula::new(Expr::Entity(BoundOperand::Value(vec!["count".into()])));
        assert!(arg().link(&absent, &input, Kind::Integer).is_err());
        arg().link(&present, &input, Kind::Integer).unwrap();
        assert!(present.success(&read, &input).is_err());
        assert!(arg().link(&present, &input, Kind::Text).is_err());
        assert!(
            Projection::new(
                "count".into(),
                "available".into(),
                Kind::Integer,
                Some(Target {
                    id: "scalar/integer".into(),
                    revision: 2
                })
            )
            .is_err()
        );
    }

    #[test]
    fn replay_checks_types_and_keeps_receipts_opaque() {
        let flag = Projection::new("ok".into(), "applied".into(), Kind::Flag, None).unwrap();
        let mut env = Environment::<Value>::default();
        assert!(env.project(&flag, json!("false")).is_err());
        env.project(&flag, json!(false)).unwrap();
        assert!(env.project(&flag, json!(true)).is_err());
        assert_eq!(env.resolve("ok").unwrap().2, &Value::Flag(false));
        let schema = Target {
            id: "inspection/ticket".into(),
            revision: 2,
        };
        env.bind(
            "ticket",
            &Kind::Text,
            Some(&schema),
            Value::Text("secret".into()),
        )
        .unwrap();
        assert_eq!(env.resolve("ticket").unwrap().1, Some(&schema));
        assert_eq!(env.row(), &[Value::Flag(false)]);
    }
    #[test]
    fn sorted_records_share_the_expression_evaluator_and_exclude_receipts() {
        let target = Target {
            id: "stock".into(),
            revision: 3,
        };
        let shape = Shape(vec![
            ("sku".into(), Kind::Text),
            ("units".into(), Kind::Integer),
        ]);
        let mut env = Environment::default();
        let mut frame = Environment::<Value>::default();
        // Reverse lexical order and different JSON key order must produce the
        // same slots. The token in between is inaccessible to expressions.
        for (name, count) in [("z", 7), ("a", 3)] {
            let record =
                Projection::record(name.into(), shape.clone(), &target, Some(target.clone()))
                    .unwrap();
            env.bind(name, &record.kind, None, ()).unwrap();
            frame
                .project(&record, json!({"units":count,"sku":"A"}))
                .unwrap();
        }
        env.bind("receipt", &Kind::Text, Some(&target), ()).unwrap();
        frame
            .bind(
                "receipt",
                &Kind::Text,
                Some(&target),
                Value::Text("token".into()),
            )
            .unwrap();
        let input = Shape(vec![("enabled".into(), Kind::Flag)]);
        let field = |name: &str| {
            Box::new(Expr::Entity(BoundOperand::Value(vec![
                name.into(),
                "units".into(),
            ])))
        };
        let overflow = Expr::Add(field("z"), Box::new(Expr::Lit(Value::Integer(i64::MAX))));
        let expr = Formula::new(Expr::Choose(
            Box::new(Expr::Command(BoundOperand::Value(vec!["enabled".into()]))),
            Box::new(Expr::Sub(field("z"), field("a"))),
            Box::new(overflow),
        ));
        expr.link(&env, &input, Kind::Integer).unwrap();
        assert_eq!(
            expr.eval(frame.row(), &[Value::Flag(true)]).unwrap(),
            Value::Integer(4)
        );
        assert!(
            expr.eval(frame.row(), &[Value::Flag(false)])
                .unwrap_err()
                .contains("overflow")
        );
        let token = Formula::new(Expr::Entity(BoundOperand::Value(vec!["receipt".into()])));
        assert!(token.link(&env, &input, Kind::Text).is_err());
    }

    #[test]
    fn structured_results_require_the_declared_shape_and_revision() {
        let schema = Target {
            id: "operation".into(),
            revision: 2,
        };
        let shape = Shape(vec![
            ("applied".into(), Kind::Flag),
            ("outcome".into(), Kind::Text),
        ]);
        let stale = Target {
            revision: 1,
            ..schema.clone()
        };
        assert!(
            Projection::record("decision".into(), shape.clone(), &schema, Some(stale)).is_err()
        );
        let p =
            Projection::record("decision".into(), shape, &schema, Some(schema.clone())).unwrap();
        let mut env = Environment::<Value>::default();
        for raw in [
            json!(false),
            json!({"applied":true}),
            json!({"applied":1,"outcome":"ok"}),
            json!({"applied":true,"outcome":"ok","state":{}}),
        ] {
            assert!(env.project(&p, raw).is_err());
            assert!(env.row().is_empty());
        }
        env.project(&p, json!({"applied":false,"outcome":"rejected"}))
            .unwrap();
        assert_eq!(
            env.row(),
            &[Value::Object(vec![
                Value::Flag(false),
                Value::Text("rejected".into())
            ])]
        );
    }
}
