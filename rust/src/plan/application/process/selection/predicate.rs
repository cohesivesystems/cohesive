//! Retain only the scalar reads needed by the guard. An unselected
//! collection projection can fail, so defer its error until that path runs.
use super::*;
use crate::plan::expressions::{Evaluate, Field};

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) enum FrozenField {
    Candidate(BoundOperand),
    Fault(Kind, String),
}

pub(crate) struct Slot(Check<collections::Slot>);

impl Field for FrozenField {
    type Slot = Slot;
    fn resolve(self, shape: &Shape) -> Check<(Slot, Kind)> {
        match self {
            Self::Candidate(path) => {
                let (slot, kind) = path.resolve(shape)?;
                Ok((Slot(Ok(slot)), kind))
            }
            Self::Fault(kind, message) => Ok((Slot(Err(message)), kind)),
        }
    }
}

impl Evaluate for Slot {
    fn evaluate(&self, row: &[Value]) -> Check<Value> {
        self.0.as_ref().map_err(Clone::clone)?.evaluate(row)
    }
}

fn capture(field: &BoundOperand, shape: &Shape, row: &Row) -> Check<Expr<FrozenField>> {
    let (slot, kind) = field.clone().resolve(shape)?;
    Ok(match slot.evaluate(row) {
        Ok(value) => Expr::Lit(value),
        Err(reason) => Expr::Entity(FrozenField::Fault(kind, reason)),
    })
}

pub(super) fn freeze(
    expr: &Expr<BoundOperand>,
    binder: &str,
    shape: &Shape,
    input: &Row,
    env: &Environment<Value>,
) -> Check<Expr<FrozenField>> {
    use Expr::*;
    let sub = |e| freeze(e, binder, shape, input, env).map(Box::new);
    Ok(match expr {
        Lit(v) => Lit(v.clone()),
        Case(..) => return Err("unsupported enum in guard".into()),
        Command(field) => capture(field, shape, input)?,
        Entity(field) => {
            let mut relative = field.clone();
            let path = match &mut relative {
                BoundOperand::Value(names) => names,
                BoundOperand::Rows(selection) => &mut selection.source,
            };
            if path.first().is_some_and(|n| n == binder) {
                path.remove(0);
                Entity(FrozenField::Candidate(relative))
            } else {
                capture(field, &env.layout, env.row())?
            }
        }
        ScaleBy(a, n) => ScaleBy(sub(a)?, *n),
        Add(a, b) => Add(sub(a)?, sub(b)?),
        Sub(a, b) => Sub(sub(a)?, sub(b)?),
        Eq(a, b) => Eq(sub(a)?, sub(b)?),
        Le(a, b) => Le(sub(a)?, sub(b)?),
        Both(a, b) => Both(sub(a)?, sub(b)?),
        Choose(p, a, b) => Choose(sub(p)?, sub(a)?, sub(b)?),
    })
}

pub(super) fn test(expr: &Expr<FrozenField>, shape: &Shape, payload: Value) -> Check<bool> {
    let Value::Object(row) = payload else {
        return Err("expected guard record".into());
    };
    Bindings {
        state: shape,
        command: &Shape(vec![]),
        enums: &Catalog::new(),
        arithmetic: true,
    }
    .checked(expr.clone(), Kind::Flag)?
    .test(&row, &[])
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::codec::process::{RowOp, RowSelection};

    #[test]
    fn registered_guard_preserves_unit_conversion_and_checks_overflow() {
        let field = Expr::Entity(BoundOperand::Value(vec![
            "candidate".into(),
            "units".into(),
        ]));
        let expr = Expr::Le(
            Box::new(Expr::ScaleBy(Box::new(field), 1000)),
            Box::new(Expr::Command(BoundOperand::Value(vec!["limit".into()]))),
        );
        let input = Shape(vec![("limit".into(), Kind::Integer)]);
        let frozen = freeze(
            &expr,
            "candidate",
            &input,
            &vec![Value::Integer(2000)],
            &Environment::default(),
        )
        .unwrap();
        let stored = serde_json::to_vec(&frozen).unwrap();
        let restored = serde_json::from_slice(&stored).unwrap();
        let shape = Shape(vec![("units".into(), Kind::Integer)]);
        let run = |n| test(&restored, &shape, Value::Object(vec![Value::Integer(n)]));
        assert!(run(2).unwrap());
        assert!(!run(3).unwrap());
        assert!(run(i64::MAX).is_err());
    }

    #[test]
    fn prior_collection_fault_stays_lazy_across_registration_round_trip() {
        let item = Shape(vec![("price".into(), Kind::Integer)]);
        let record = Shape(vec![("items".into(), Kind::Collection(Box::new(item)))]);
        let mut env = Environment::default();
        env.bind(
            "a",
            &Kind::Object(Box::new(record)),
            None,
            Value::Object(vec![Value::Records(vec![])]),
        )
        .unwrap();
        let minimum = Expr::Entity(BoundOperand::Rows(RowSelection {
            source: vec!["a".into(), "items".into()],
            operation: RowOp::Minimum(Expr::Entity(vec!["price".into()])),
            predicate: None,
        }));
        let expr = Expr::Choose(
            Box::new(Expr::Entity(BoundOperand::Value(vec![
                "candidate".into(),
                "special".into(),
            ]))),
            Box::new(Expr::Lit(Value::Flag(true))),
            Box::new(Expr::Le(
                Box::new(minimum),
                Box::new(Expr::Lit(Value::Integer(10))),
            )),
        );
        let frozen = freeze(&expr, "candidate", &Shape(vec![]), &vec![], &env).unwrap();
        let stored = serde_json::to_vec(&frozen).unwrap();
        let restored = serde_json::from_slice(&stored).unwrap();
        let shape = Shape(vec![("special".into(), Kind::Flag)]);
        let run = |flag| test(&restored, &shape, Value::Object(vec![Value::Flag(flag)]));
        assert!(run(true).unwrap());
        assert!(run(false).is_err());
    }
}
