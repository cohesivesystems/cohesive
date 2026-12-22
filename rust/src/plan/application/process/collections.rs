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
    pipeline: Option<Box<Pipeline>>,
}

struct Pipeline {
    predicate: Option<Expr<Path>>,
    operation: Operation,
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
        let (source, op, predicate) = match self {
            Self::Rows(selection) => (selection.source, selection.operation, selection.predicate),
            // Prior deployments represented cardinality as a reserved leaf.
            Self::Value(mut path) if path.last().is_some_and(|s| s == "$count") => {
                path.pop();
                (path, RowOp::Count, None)
            }
            Self::Value(names) => {
                let (path, kind) = names.resolve(shape)?;
                kind.scalar()?;
                return Ok((
                    Slot {
                        path,
                        pipeline: None,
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
        let predicate = predicate
            .map(|e| bindings.checked(e, Kind::Flag))
            .transpose()?;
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
                pipeline: Some(Box::new(Pipeline {
                    predicate,
                    operation,
                })),
            },
            result,
        ))
    }
}

impl Evaluate for Slot {
    fn evaluate(&self, row: &[Value]) -> Check<Value> {
        use Operation::*;
        let value = self.path.read(row);
        let Some(pipeline) = &self.pipeline else {
            return Ok(value.clone());
        };
        let Value::Records(rows) = value else {
            return Err("invalid recorded collection".into());
        };
        let op = &pipeline.operation;
        // Stream the selected rows. A skipped selector cannot overflow,
        // and short-circuiting consumers never evaluate later predicates.
        let mut selected = rows.iter().filter_map(|item| match &pipeline.predicate {
            None => Some(Ok(item)),
            Some(test) => test
                .test(item, &[])
                .map(|keep| keep.then_some(item))
                .transpose(),
        });
        Ok(match op {
            Count if pipeline.predicate.is_none() => Value::Integer(rows.len() as i64),
            Count => Value::Integer(selected.try_fold(0, |n, item| item.map(|_| n + 1))?),
            Element(index, path) => {
                let at = if pipeline.predicate.is_none() {
                    rows.get(*index)
                } else {
                    // nth would discard an error on an earlier matching row.
                    for _ in 0..*index {
                        selected
                            .next()
                            .transpose()?
                            .ok_or("collection index out of bounds")?;
                    }
                    selected.next().transpose()?
                };
                path.read(at.ok_or("collection index out of bounds")?)
                    .clone()
            }
            Any(expr) | All(expr) => {
                let expected = matches!(op, All(_));
                for item in selected {
                    if expr.test(item?, &[])? != expected {
                        return Ok(Value::Flag(!expected));
                    }
                }
                Value::Flag(expected)
            }
            Sum(expr) => {
                // An exact accumulator covers every bounded set of i64
                // inputs. Check the final conversion to the workflow scalar.
                let mut sum = 0i128;
                for item in selected {
                    sum += i128::from(expr.integer(item?, &[])?);
                }
                Value::Integer(i64::try_from(sum).map_err(|_| "signed 64-bit sum overflow")?)
            }
            Minimum(expr) | Maximum(expr) => {
                let first = selected
                    .next()
                    .transpose()?
                    .ok_or("undefined extremum of empty collection")?;
                let mut result = expr.integer(first, &[])?;
                for item in selected {
                    let n = expr.integer(item?, &[])?;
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
    use crate::plan::codec::process::RowSelection;

    fn field() -> Expr<Vec<String>> {
        Expr::Entity(vec!["n".into()])
    }

    fn run(op: RowOp, numbers: &[i64]) -> Check<Value> {
        pipeline(op, None, numbers)
    }

    fn pipeline(op: RowOp, predicate: Option<Expr<Vec<String>>>, numbers: &[i64]) -> Check<Value> {
        let item = Shape(vec![("n".into(), Kind::Integer)]);
        let shape = Shape(vec![("items".into(), Kind::Collection(Box::new(item)))]);
        let (slot, _) = BoundOperand::Rows(RowSelection {
            source: vec!["items".into()],
            operation: op,
            predicate,
        })
        .resolve(&shape)?;
        let rows = numbers.iter().map(|n| vec![Value::Integer(*n)]).collect();
        slot.evaluate(&[Value::Records(rows)])
    }

    #[test]
    fn filters_preserve_order_duplicates_and_empty_identities() {
        let selected = |op| {
            pipeline(
                op,
                Some(Expr::Le(
                    Box::new(Expr::Lit(Value::Integer(1))),
                    Box::new(field()),
                )),
                &[0, 7, -2, 3, 7],
            )
        };
        assert_eq!(selected(RowOp::Count).unwrap(), Value::Integer(3));
        assert_eq!(selected(RowOp::Sum(field())).unwrap(), Value::Integer(17));
        assert_eq!(
            selected(RowOp::Minimum(field())).unwrap(),
            Value::Integer(3)
        );
        assert_eq!(
            selected(RowOp::Maximum(field())).unwrap(),
            Value::Integer(7)
        );
        assert_eq!(
            selected(RowOp::ElementAt {
                index: 1,
                field: vec!["n".into()]
            })
            .unwrap(),
            Value::Integer(3)
        );
        let none = || Some(Expr::Lit(Value::Flag(false)));
        assert_eq!(
            pipeline(RowOp::Sum(field()), none(), &[1]).unwrap(),
            Value::Integer(0)
        );
        assert_eq!(
            pipeline(RowOp::All(Expr::Lit(Value::Flag(false))), none(), &[1]).unwrap(),
            Value::Flag(true)
        );
        assert!(pipeline(RowOp::Minimum(field()), none(), &[1]).is_err());
        assert!(pipeline(RowOp::Count, Some(field()), &[]).is_err());
    }

    #[test]
    fn filters_are_lazy_and_never_swallow_errors() {
        let int = |n| Box::new(Expr::Lit(Value::Integer(n)));
        let plus_one = || Expr::Add(Box::new(field()), int(1));
        let keep = || Some(Expr::Le(int(0), Box::new(plus_one())));
        let at = |index| RowOp::ElementAt {
            index,
            field: vec!["n".into()],
        };
        assert_eq!(
            pipeline(at(0), keep(), &[3, i64::MAX]).unwrap(),
            Value::Integer(3)
        );
        assert!(
            pipeline(at(1), keep(), &[i64::MAX, 3, 4])
                .unwrap_err()
                .contains("overflow")
        );
        assert_eq!(
            pipeline(
                RowOp::Any(Expr::Lit(Value::Flag(true))),
                keep(),
                &[3, i64::MAX]
            )
            .unwrap(),
            Value::Flag(true)
        );
        let safe = Some(Expr::Le(Box::new(field()), int(3)));
        assert_eq!(
            pipeline(RowOp::Sum(plus_one()), safe, &[3, i64::MAX]).unwrap(),
            Value::Integer(4)
        );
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
