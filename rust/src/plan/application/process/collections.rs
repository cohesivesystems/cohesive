//! Resolve workflow paths and pure, single-row selectors at admission.
//! Evaluation borrows the recorded rows in their original order.
use super::*;
use crate::plan::{
    codec::process::{REPLY_ROWS, RowOp},
    expressions::{Evaluate, Field, Read},
};

type Path = Vec<usize>;
pub(in crate::plan) struct Slot {
    path: Path,
    operation: Option<Operation>,
}

enum Operation {
    Count,
    Element(usize, Path),
    Sum(Expr<Path>),
    Minimum(Expr<Path>),
    Maximum(Expr<Path>),
    Any(Expr<Path>),
    All(Expr<Path>),
}

impl Field for BoundOperand {
    type Slot = Slot;

    fn resolve(self, shape: &Shape) -> Check<(Slot, Kind)> {
        let (source, op) = match self {
            Self::Rows { source, operation } => (source, operation),
            // Prior deployments represented cardinality as a reserved leaf.
            Self::Value(mut path) if path.last().is_some_and(|s| s == "$count") => {
                path.pop();
                (path, RowOp::Count)
            }
            Self::Value(names) => {
                let (path, kind) = names.resolve(shape)?;
                kind.scalar()?;
                return Ok((
                    Slot {
                        path,
                        operation: None,
                    },
                    kind,
                ));
            }
        };
        let (path, kind) = source.resolve(shape)?;
        let Kind::Collection(item) = kind else {
            return Err("expected collection operand".into());
        };
        // Selectors cannot recursively enumerate rows or capture the outer
        // environment. The command root has no fields in this lexical scope.
        let bindings = Bindings {
            state: &item,
            command: &Shape(vec![]),
            enums: &Catalog::new(),
            arithmetic: true,
        };
        let (operation, result) = match op {
            RowOp::Count => (Operation::Count, Kind::Integer),
            RowOp::ElementAt { index, field } => {
                if index >= REPLY_ROWS as u64 {
                    return Err("index exceeds reply row bound".into());
                }
                let (leaf, k) = field.resolve(&item)?;
                k.scalar()?;
                (Operation::Element(index as usize, leaf), k)
            }
            RowOp::Sum(e) => (
                Operation::Sum(bindings.checked(e, Kind::Integer)?),
                Kind::Integer,
            ),
            RowOp::Minimum(e) => (
                Operation::Minimum(bindings.checked(e, Kind::Integer)?),
                Kind::Integer,
            ),
            RowOp::Maximum(e) => (
                Operation::Maximum(bindings.checked(e, Kind::Integer)?),
                Kind::Integer,
            ),
            RowOp::Any(e) => (Operation::Any(bindings.checked(e, Kind::Flag)?), Kind::Flag),
            RowOp::All(e) => (Operation::All(bindings.checked(e, Kind::Flag)?), Kind::Flag),
        };
        Ok((
            Slot {
                path,
                operation: Some(operation),
            },
            result,
        ))
    }
}

impl Evaluate for Slot {
    fn evaluate(&self, row: &[Value]) -> Check<Value> {
        use Operation::*;
        let value = self.path.read(row);
        let Some(op) = &self.operation else {
            return Ok(value.clone());
        };
        let Value::Records(rows) = value else {
            return Err("invalid recorded collection".into());
        };
        Ok(match op {
            Count => Value::Integer(rows.len() as i64),
            Element(index, path) => path
                .read(rows.get(*index).ok_or("collection index out of bounds")?)
                .clone(),
            Any(expr) | All(expr) => {
                let expected = matches!(op, All(_));
                for item in rows {
                    if expr.test(item, &[])? != expected {
                        return Ok(Value::Flag(!expected));
                    }
                }
                Value::Flag(expected)
            }
            Sum(expr) => {
                // An exact accumulator covers every bounded set of i64
                // inputs. Check the final conversion to the workflow scalar.
                let mut sum = 0i128;
                for item in rows {
                    sum += i128::from(expr.integer(item, &[])?);
                }
                Value::Integer(i64::try_from(sum).map_err(|_| "signed 64-bit sum overflow")?)
            }
            Minimum(expr) | Maximum(expr) => {
                let (first, rest) = rows
                    .split_first()
                    .ok_or("undefined extremum of empty collection")?;
                let mut result = expr.integer(first, &[])?;
                for item in rest {
                    let n = expr.integer(item, &[])?;
                    result = if matches!(op, Minimum(_)) {
                        result.min(n)
                    } else {
                        result.max(n)
                    };
                }
                Value::Integer(result)
            }
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn field() -> Expr<Vec<String>> {
        Expr::Entity(vec!["n".into()])
    }

    fn run(op: RowOp, numbers: &[i64]) -> Check<Value> {
        let item = Shape(vec![("n".into(), Kind::Integer)]);
        let shape = Shape(vec![("items".into(), Kind::Collection(Box::new(item)))]);
        let (slot, _) = BoundOperand::Rows {
            source: vec!["items".into()],
            operation: op,
        }
        .resolve(&shape)?;
        let rows = numbers.iter().map(|n| vec![Value::Integer(*n)]).collect();
        slot.evaluate(&[Value::Records(rows)])
    }

    #[test]
    fn ordered_selection_and_empty_collections() {
        let at = |index| RowOp::ElementAt {
            index,
            field: vec!["n".into()],
        };
        assert_eq!(run(at(1), &[9, 3, 7]).unwrap(), Value::Integer(3));
        assert!(run(at(1), &[9]).is_err());
        assert!(
            run(at(REPLY_ROWS as u64), &[])
                .unwrap_err()
                .contains("bound")
        );
        assert_eq!(run(RowOp::Count, &[]).unwrap(), Value::Integer(0));
        assert_eq!(run(RowOp::Sum(field()), &[]).unwrap(), Value::Integer(0));
        assert!(run(RowOp::Minimum(field()), &[]).is_err());
        assert!(run(RowOp::Maximum(field()), &[]).is_err());
        assert_eq!(
            run(RowOp::Minimum(field()), &[7, -9, 4]).unwrap(),
            Value::Integer(-9)
        );
        assert_eq!(
            run(RowOp::Maximum(field()), &[7, -9, 4]).unwrap(),
            Value::Integer(7)
        );
    }

    #[test]
    fn projections_are_typed_before_enumeration_and_sums_are_exact() {
        assert!(run(RowOp::All(field()), &[]).is_err());
        assert!(run(RowOp::Sum(Expr::Entity(vec!["absent".into()])), &[]).is_err());
        assert!(run(RowOp::Sum(Expr::Command(vec!["n".into()])), &[]).is_err());
        let max = i64::MAX;
        assert_eq!(
            run(RowOp::Sum(field()), &[max, 1, -1]).unwrap(),
            Value::Integer(max)
        );
        assert!(
            run(RowOp::Sum(field()), &[max, 1])
                .unwrap_err()
                .contains("overflow")
        );
        let plus_one = Expr::Add(Box::new(field()), Box::new(Expr::Lit(Value::Integer(1))));
        assert_eq!(
            run(RowOp::Sum(plus_one), &[1, 1, 2]).unwrap(),
            Value::Integer(7)
        );
    }

    #[test]
    fn quantifiers_stop_at_the_first_decisive_row() {
        let int = |n| Box::new(Expr::Lit(Value::Integer(n)));
        let plus_one = || Box::new(Expr::Add(Box::new(field()), int(1)));
        let any = || RowOp::Any(Expr::Le(int(1), plus_one()));
        let all = || RowOp::All(Expr::Le(plus_one(), int(0)));
        assert_eq!(run(any(), &[]).unwrap(), Value::Flag(false));
        assert_eq!(run(all(), &[]).unwrap(), Value::Flag(true));
        assert_eq!(run(any(), &[0, i64::MAX]).unwrap(), Value::Flag(true));
        assert_eq!(run(all(), &[0, i64::MAX]).unwrap(), Value::Flag(false));
        assert!(run(any(), &[-1, i64::MAX]).is_err());
        assert!(run(all(), &[-1, i64::MAX]).is_err());
    }
}
