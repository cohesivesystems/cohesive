//! Continuation types are checked on each path before admission. Replay fills
//! the corresponding frame from journal observations, never from a fresh read.
use super::*;

pub(super) struct Projection {
    pub name: String,
    pub field: String,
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
        Ok(Self { name, field, kind })
    }
}

pub(super) struct Operand {
    pub name: String,
    pub slot: usize,
    pub kind: Kind,
}

// Admission carries only the contract. Execution carries the same contract
// with a checked value. Receipt authority never follows from text alone.
#[derive(Clone)]
pub(super) struct Entry<T> {
    pub kind: Kind,
    pub receipt: Option<Target>,
    pub value: T,
}

#[derive(Clone)]
pub(super) struct Environment<T = ()>(BTreeMap<String, Entry<T>>);

impl<T> Default for Environment<T> {
    fn default() -> Self {
        Self(BTreeMap::new())
    }
}

impl<T> Environment<T> {
    pub(super) fn bind(
        &mut self,
        name: &str,
        kind: &Kind,
        receipt: Option<&Target>,
        value: T,
    ) -> Check<()> {
        if name == "input" || !valid_id(name) || self.0.contains_key(name) {
            return Err(format!("invalid or duplicate continuation binding {name}"));
        }
        self.0.insert(
            name.to_owned(),
            Entry {
                kind: kind.clone(),
                receipt: receipt.cloned(),
                value,
            },
        );
        Ok(())
    }

    pub(super) fn resolve(&self, name: &str) -> Check<&Entry<T>> {
        self.0
            .get(name)
            .ok_or_else(|| format!("unbound continuation value {name}"))
    }

    fn operand(&self, arg: &Operand) -> Check<&T> {
        let entry = self.resolve(&arg.name)?;
        if entry.receipt.is_some() || entry.kind != arg.kind {
            return Err(format!("incompatible command argument {}", arg.name));
        }
        Ok(&entry.value)
    }
}

impl Environment {
    pub(super) fn success(&mut self, step: &Step) -> Check<()> {
        for arg in &step.operands {
            self.operand(arg)?;
        }
        if let Some(p) = &step.projection {
            self.bind(&p.name, &p.kind, None, ())?;
        }
        Ok(())
    }
}

impl Environment<Value> {
    pub(super) fn project(&mut self, output: &Projection, raw: Json) -> Check<()> {
        let value: Value = serde_json::from_value(raw).map_err(|_| "invalid recorded scalar")?;
        expect(value.kind()?, output.kind.clone())?;
        self.bind(&output.name, &output.kind, None, value)
    }
}

impl Step {
    pub(super) fn arguments(&self, base: Option<&Row>, frame: &Frame) -> Check<Option<Row>> {
        if self.operands.is_empty() {
            return Ok(None);
        }
        let mut row = base.ok_or("missing command template")?.clone();
        for arg in &self.operands {
            row[arg.slot] = frame.results.operand(arg)?.clone();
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
        present.success(&read).unwrap();
        let mut arg = Operand {
            name: "count".into(),
            slot: 0,
            kind: Kind::Integer,
        };
        assert!(absent.operand(&arg).is_err());
        present.operand(&arg).unwrap();
        assert!(present.success(&read).is_err());
        arg.kind = Kind::Text;
        assert!(present.operand(&arg).is_err());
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
        assert_eq!(env.resolve("ok").unwrap().value, Value::Flag(false));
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
        assert_eq!(
            env.resolve("ticket").unwrap().receipt.as_ref(),
            Some(&schema)
        );
        assert!(
            env.operand(&Operand {
                name: "ticket".into(),
                slot: 0,
                kind: Kind::Text
            })
            .is_err()
        );
    }
}
