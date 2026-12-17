//! Ordered bags throughout. Hash tables only locate groups. Their iteration
//! order never determines results, error precedence or join multiplicity.
use super::super::expressions::Read;
use super::{
    Expr, Row, Value,
    wire::{Columns, Measure, Mode, Node, Path, Prepared},
};
use crate::plan::runtime::QueryError;
use std::collections::{HashMap, HashSet};

// Runtime diagnostics never enter the protocol's closed set of query errors.
pub(super) enum Failure {
    Semantic(QueryError),
    Runtime(String),
}
impl From<QueryError> for Failure {
    fn from(error: QueryError) -> Self {
        Self::Semantic(error)
    }
}
impl From<String> for Failure {
    fn from(msg: String) -> Self {
        Self::Runtime(msg)
    }
}
type Result<T> = std::result::Result<T, Failure>;

fn project(cols: &Columns<Expr<Path>>, x: &Row, y: &[Value]) -> Result<Row> {
    cols.iter()
        .map(|(_, e)| e.eval(x, y).map_err(Into::into))
        .collect()
}

impl Measure<Path> {
    fn reduce(&self, name: &str, key: &Row, rows: &[&Row], args: &Row) -> Result<Value> {
        use Measure::*;
        let checked = |n: i128| {
            i64::try_from(n)
                .map(Value::Integer)
                .map_err(|_| QueryError::Overflow(name.into()).into())
        };
        match self {
            Key(path) => Ok(path.read(key).clone()),
            Count => checked(rows.len() as i128),
            CountDistinct(e) => {
                let mut seen = HashSet::new();
                for x in rows {
                    seen.insert(e.eval(x, args)?);
                }
                checked(seen.len() as i128)
            }
            Sum(e) | AvgFloor(e) => {
                // At most usize::MAX signed 64-bit inputs fit exactly in i128.
                // Only narrow after the sum or the floor division.
                let mut n = 0i128;
                for x in rows {
                    n += i128::from(e.integer(x, args)?);
                }
                if matches!(self, AvgFloor(_)) {
                    if rows.is_empty() {
                        return Err(QueryError::Empty(name.into()).into());
                    }
                    n = n.div_euclid(rows.len() as i128);
                }
                checked(n)
            }
            Min(e) | Max(e) => {
                let (first, rest) = rows
                    .split_first()
                    .ok_or_else(|| QueryError::Empty(name.into()))?;
                let mut best = e.integer(first, args)?;
                for x in rest {
                    let n = e.integer(x, args)?;
                    best = if matches!(self, Min(_)) {
                        best.min(n)
                    } else {
                        best.max(n)
                    };
                }
                Ok(Value::Integer(best))
            }
            Any(e) | All(e) => {
                let any = matches!(self, Any(_));
                for x in rows {
                    if e.test(x, args)? == any {
                        return Ok(Value::Flag(any));
                    }
                }
                Ok(Value::Flag(!any))
            }
            Filter(p, m) => {
                let mut kept = Vec::new();
                for x in rows {
                    if p.test(x, args)? {
                        kept.push(*x);
                    }
                }
                m.reduce(name, key, &kept, args)
            }
        }
    }
}

fn group(
    rows: &[Row],
    keys: &Columns<Expr<Path>>,
    measures: &Columns<Measure<Path>>,
    args: &Row,
) -> Result<Vec<Row>> {
    let mut groups: Vec<(Row, Vec<&Row>)> = Vec::new();
    if keys.is_empty() {
        groups.push((vec![], rows.iter().collect()));
    } else {
        let mut indices = HashMap::new();
        for row in rows {
            let key = project(keys, row, args)?;
            let i = *indices.entry(key.clone()).or_insert_with(|| {
                groups.push((key, vec![]));
                groups.len() - 1
            });
            groups[i].1.push(row);
        }
    }
    groups
        .into_iter()
        .map(|(key, group)| {
            measures
                .iter()
                .map(|(name, m)| m.reduce(name, &key, &group, args))
                .collect()
        })
        .collect()
}

// Bound repeated scans and candidate pairs across correlated work.
// Exhaustion rejects the entire request, never a prefix of its rows.
pub(super) fn charge(left: &mut usize, n: usize) -> Result<()> {
    *left = left
        .checked_sub(n)
        .ok_or_else(|| Failure::Runtime("query work limit exceeded".into()))?;
    Ok(())
}

impl Prepared {
    pub(super) fn run(&self, tables: &[Vec<Row>], args: &Row) -> Result<Vec<Row>> {
        let mut budget = super::QueryPlan::WORK_LIMIT;
        self.evaluate(tables, args, &mut budget)
    }

    pub(super) fn join_row(&self, x: &Row, ys: &[Row], out: &mut Vec<Row>) -> Result<()> {
        let Node::LeftJoin(_, _, _, p, required, matched) = self else {
            unreachable!("prepared join")
        };
        let fields = project(required, x, &[])?;
        let start = out.len();
        for y in ys {
            if p.test(x, y)? {
                let mut row = vec![Value::Object(project(matched, x, y)?)];
                row.extend_from_slice(&fields);
                out.push(row);
            }
        }
        if start == out.len() {
            let mut row = vec![Value::Absent];
            row.extend(fields);
            out.push(row);
        }
        Ok(())
    }

    pub(super) fn evaluate(
        &self,
        tables: &[Vec<Row>],
        args: &Row,
        budget: &mut usize,
    ) -> Result<Vec<Row>> {
        use Node::*;
        Ok(match self {
            Scan(index) => {
                charge(budget, tables[*index].len())?;
                tables[*index].clone()
            }
            Page(input, page) => {
                let rows = input.evaluate(tables, args, budget)?;
                let work = rows
                    .len()
                    .saturating_mul(page.order_by.len())
                    .saturating_mul(1 + rows.len().max(1).ilog2() as usize);
                charge(budget, work)?;
                page.select(rows, args)?
            }
            Filter(input, p) => {
                let mut out = Vec::new();
                for x in input.evaluate(tables, args, budget)? {
                    if p.test(&x, args)? {
                        out.push(x);
                    }
                }
                out
            }
            Project(input, cols) => input
                .evaluate(tables, args, budget)?
                .iter()
                .map(|x| project(cols, x, args))
                .collect::<Result<_>>()?,
            Group(input, keys, measures) => {
                group(&input.evaluate(tables, args, budget)?, keys, measures, args)?
            }
            LeftJoin(_, left, right, ..) => {
                let xs = left.evaluate(tables, args, budget)?;
                let ys = right.evaluate(tables, args, budget)?;
                charge(budget, xs.len().saturating_mul(ys.len()))?;
                let mut out = Vec::new();
                for x in xs {
                    self.join_row(&x, &ys, &mut out)?;
                }
                out
            }
            Bind(name, outer, child, _, inputs, mode) => {
                let mut xs = outer.evaluate(tables, args, budget)?;
                charge(budget, xs.len())?;
                for x in &mut xs {
                    let mut rows = child.evaluate(tables, &project(inputs, x, args)?, budget)?;
                    let observed = match mode {
                        Mode::Collect => Value::Records(rows),
                        Mode::Exists => Value::Flag(!rows.is_empty()),
                        Mode::Scalar if rows.len() == 1 => Value::Object(rows.pop().unwrap()),
                        Mode::Scalar => {
                            return Err(QueryError::Cardinality(name.clone(), rows.len()).into());
                        }
                    };
                    x.insert(0, observed);
                }
                xs
            }
        })
    }
}
