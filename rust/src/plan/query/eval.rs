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

// A snapshot owns its index cache. The first visit scans normally. Later
// visits share buckets by source and ordered column slots, even when the
// corresponding arguments occupy different slots. Keys borrow row values.
type Key<T> = (T, Option<T>);
type Buckets<'a> = HashMap<Key<&'a Value>, Vec<&'a Row>>;
type Indexes<'a> = HashMap<(usize, Key<usize>), Option<Buckets<'a>>>;

fn probe_key(row: &Row, (first, second): Key<usize>) -> Key<&Value> {
    (&row[first], second.map(|i| &row[i]))
}

// None means run the ordinary scan. Some(empty) is a completed lookup.
fn probe<'a, 'b>(
    indexes: &'b mut Indexes<'a>,
    tables: &'a [Vec<Row>],
    source: usize,
    columns: Key<usize>,
    key: Key<&'b Value>,
    budget: &mut usize,
) -> Result<Option<&'b [&'a Row]>> {
    use std::collections::hash_map::Entry;
    let slot = match indexes.entry((source, columns)) {
        Entry::Vacant(first) => {
            first.insert(None);
            return Ok(None);
        }
        Entry::Occupied(repeat) => repeat.into_mut(),
    };
    if slot.is_none() {
        charge(budget, tables[source].len())?;
        let mut index = Buckets::new();
        for row in &tables[source] {
            index.entry(probe_key(row, columns)).or_default().push(row);
        }
        *slot = Some(index);
    }
    let rows = slot
        .as_ref()
        .and_then(|i| i.get(&key))
        .map_or(&[][..], Vec::as_slice);
    charge(budget, 1 + rows.len())?;
    Ok(Some(rows))
}

fn leading_key(predicate: &Expr<Path>) -> Option<(Key<usize>, Key<usize>)> {
    let mut terms = super::access::leading_equalities(predicate);
    let (column, argument) = terms.next()?;
    let (second_column, second_argument) = terms.next().unzip();
    Some(((column, second_column), (argument, second_argument)))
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
        self.indexed(tables, args, budget, &mut Indexes::new())
    }

    fn indexed<'a>(
        &self,
        tables: &'a [Vec<Row>],
        args: &Row,
        budget: &mut usize,
        indexes: &mut Indexes<'a>,
    ) -> Result<Vec<Row>> {
        use Node::*;
        Ok(match self {
            Scan(index) => {
                charge(budget, tables[*index].len())?;
                tables[*index].clone()
            }
            Join(left, right, test, fields, fallback) => {
                let xs = left.indexed(tables, args, budget, indexes)?;
                let ys = right.indexed(tables, args, budget, indexes)?;
                charge(budget, xs.len().saturating_mul(ys.len()))?;
                let mut out = Vec::new();
                for x in xs {
                    let start = out.len();
                    for y in &ys {
                        if test.test(&x, y)? {
                            out.push(project(fields, &x, y)?);
                        }
                    }
                    if out.len() == start
                        && let Some(cols) = fallback
                    {
                        out.push(project(cols, &x, &[])?);
                    }
                }
                out
            }
            SumOver(name, input, value, parts, order) => {
                let mut rows = input.indexed(tables, args, budget, indexes)?;
                let keys = 1 + parts.len() + order.len();
                charge(
                    budget,
                    rows.len()
                        .saturating_mul(keys)
                        .saturating_mul(1 + rows.len().max(1).ilog2() as usize),
                )?;
                super::page::sum_over(&mut rows, name, value, parts, order)?;
                rows
            }
            Page(input, page) => {
                let rows = input.indexed(tables, args, budget, indexes)?;
                let work = rows
                    .len()
                    .saturating_mul(page.order_by.len())
                    .saturating_mul(1 + rows.len().max(1).ilog2() as usize);
                charge(budget, work)?;
                page.select(rows, args)?
            }
            Filter(input, p) => {
                let mut out = Vec::new();
                if let Scan(source) = **input
                    && tables[source].len() > 1
                    && let Some((columns, parameters)) = leading_key(p)
                    && let Some(rows) = probe(
                        indexes,
                        tables,
                        source,
                        columns,
                        probe_key(args, parameters),
                        budget,
                    )?
                {
                    for &row in rows {
                        if p.test(row, args)? {
                            out.push(row.clone());
                        }
                    }
                    return Ok(out);
                }
                for x in input.indexed(tables, args, budget, indexes)? {
                    if p.test(&x, args)? {
                        out.push(x);
                    }
                }
                out
            }
            Project(input, cols) => input
                .indexed(tables, args, budget, indexes)?
                .iter()
                .map(|x| project(cols, x, args))
                .collect::<Result<_>>()?,
            Group(input, keys, measures) => group(
                &input.indexed(tables, args, budget, indexes)?,
                keys,
                measures,
                args,
            )?,
            LeftJoin(_, left, right, ..) => {
                let xs = left.indexed(tables, args, budget, indexes)?;
                let ys = right.indexed(tables, args, budget, indexes)?;
                charge(budget, xs.len().saturating_mul(ys.len()))?;
                let mut out = Vec::new();
                for x in xs {
                    self.join_row(&x, &ys, &mut out)?;
                }
                out
            }
            Bind(name, outer, child, _, inputs, mode) => {
                let mut xs = outer.indexed(tables, args, budget, indexes)?;
                charge(budget, xs.len())?;
                for x in &mut xs {
                    let mut rows =
                        child.indexed(tables, &project(inputs, x, args)?, budget, indexes)?;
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

#[cfg(test)]
mod tests {
    use super::*;
    use Value::Integer;

    #[test]
    fn repeated_probes_preserve_duplicates_order_and_the_work_bound() {
        let tables = [vec![
            vec![Integer(1), Integer(3)],
            vec![Integer(2), Integer(4)],
            vec![Integer(1), Integer(2)],
        ]];
        let equality = Expr::Eq(
            Box::new(Expr::Command(vec![0])),
            Box::new(Expr::Entity(vec![0])),
        );
        let filter = Node::Filter(Box::new(Node::Scan(0)), equality);
        let mut indexes = Indexes::new();
        // Scan 3, build 3, probe one match, miss, probe two matches.
        let mut budget = 12;
        for (key, expected) in [(1, vec![3, 2]), (2, vec![4]), (3, vec![]), (1, vec![3, 2])] {
            let rows = filter
                .indexed(&tables, &vec![Integer(key)], &mut budget, &mut indexes)
                .ok()
                .unwrap();
            assert_eq!(
                rows,
                expected
                    .into_iter()
                    .map(|n| vec![Integer(key), Integer(n)])
                    .collect::<Vec<_>>()
            );
        }
        assert_eq!(budget, 0);
        assert!(
            filter
                .indexed(&tables, &vec![Integer(1)], &mut budget, &mut indexes)
                .is_err()
        );
    }

    fn eq(field: usize, param: usize) -> Expr<Path> {
        Expr::Eq(
            Box::new(Expr::Entity(vec![field])),
            Box::new(Expr::Command(vec![param])),
        )
    }

    fn both(left: Expr<Path>, right: Expr<Path>) -> Expr<Path> {
        Expr::Both(Box::new(left), Box::new(right))
    }

    #[test]
    fn either_association_uses_only_the_leading_equalities() {
        let a = eq(0, 1);
        let b = eq(1, 0);
        let c = Expr::Lit(Value::Flag(false));
        let expected = Some(((0, Some(1)), (1, Some(0))));
        assert_eq!(
            leading_key(&both(a.clone(), both(b.clone(), c.clone()))),
            expected
        );
        assert_eq!(
            leading_key(&both(both(a.clone(), b.clone()), c.clone())),
            expected
        );
        assert_eq!(
            leading_key(&both(both(a.clone(), c.clone()), b)),
            Some(((0, None), (1, None)))
        );
        assert_eq!(leading_key(&both(c, a)), None);
    }

    #[test]
    fn composite_probes_preserve_order_and_charge_only_matching_pairs() {
        let tables = [vec![
            vec![Integer(1), Integer(3), Integer(4)],
            vec![Integer(1), Integer(2), Integer(5)],
            vec![Integer(1), Integer(3), Integer(6)],
            vec![Integer(2), Integer(3), Integer(7)],
        ]];
        let mut indexes = Indexes::new();
        let filter = Node::Filter(Box::new(Node::Scan(0)), both(eq(0, 1), eq(1, 0)));
        let mut budget = 12; // scan four, index four, two hits plus one probe, one miss
        for key in [3, 3, 9] {
            let rows = filter
                .indexed(
                    &tables,
                    &vec![Integer(key), Integer(1)],
                    &mut budget,
                    &mut indexes,
                )
                .ok()
                .unwrap();
            if key == 3 {
                assert_eq!(rows, vec![tables[0][0].clone(), tables[0][2].clone()]);
            } else {
                assert!(rows.is_empty());
            }
        }
        assert_eq!(budget, 0);
        assert!(matches!(
            filter.indexed(&tables, &vec![Integer(3), Integer(1)], &mut budget, &mut indexes),
            Err(Failure::Runtime(message)) if message == "query work limit exceeded"
        ));
    }

    #[test]
    fn indexed_rows_match_a_scan_with_reversed_operands_and_a_residual() {
        let tables = [vec![
            vec![Integer(3), Integer(1), Integer(2)],
            vec![Integer(3), Integer(1), Integer(1)],
            vec![Integer(3), Integer(1), Integer(2)],
            vec![Integer(4), Integer(1), Integer(2)],
        ]];
        let reversed = Expr::Eq(
            Box::new(Expr::Command(vec![0])),
            Box::new(Expr::Entity(vec![1])),
        );
        let residual = Expr::Le(
            Box::new(Expr::Lit(Integer(2))),
            Box::new(Expr::Entity(vec![2])),
        );
        let p = both(eq(0, 1), both(reversed, residual));
        let filter = Node::Filter(Box::new(Node::Scan(0)), p.clone());
        let mut indexes = Indexes::new();
        let mut budget = 100;
        for site in [4, 3, 5, 4] {
            let args = vec![Integer(1), Integer(site)];
            let expected: Vec<_> = tables[0]
                .iter()
                .filter(|row| p.test(row, &args).unwrap())
                .cloned()
                .collect();
            let observed = filter
                .indexed(&tables, &args, &mut budget, &mut indexes)
                .ok()
                .unwrap();
            assert_eq!(observed, expected);
        }
    }

    #[test]
    fn a_later_miss_cannot_hide_an_earlier_overflow() {
        let tables = [vec![
            vec![Integer(1), Integer(2)],
            vec![Integer(3), Integer(4)],
        ]];
        let one = Expr::Lit(Integer(1));
        let add = Expr::Add(
            Box::new(Expr::Lit(Integer(i64::MAX))),
            Box::new(one.clone()),
        );
        let overflow = Expr::Le(Box::new(add), Box::new(one));
        let mut budget = 100;
        for (predicate, fails) in [
            (both(eq(0, 0), both(overflow.clone(), eq(1, 1))), true),
            (both(both(eq(0, 0), eq(1, 1)), overflow), false),
        ] {
            let filter = Node::Filter(Box::new(Node::Scan(0)), predicate);
            let mut indexes = Indexes::new();
            let args = vec![Integer(1), Integer(9)];
            for _ in 0..2 {
                let result = filter.indexed(&tables, &args, &mut budget, &mut indexes);
                if fails {
                    assert!(
                        matches!(result, Err(Failure::Runtime(reason)) if reason == "signed 64-bit addition overflow")
                    );
                } else {
                    assert!(result.is_ok_and(|rows| rows.is_empty()));
                }
            }
        }
    }

    #[test]
    fn correlated_stockout_stays_inside_the_normal_work_limit() {
        use crate::plan::{Kind, Shape};
        // All requests share one location. A location-only bucket would
        // revisit 16,384 unrelated SKUs for each of the 256 outer rows.
        let requests: Vec<Row> = (0..256).map(|_| vec![Integer(37), Integer(0)]).collect();
        let stock = (1..=16_384)
            .map(|sku| vec![Integer(37), Integer(sku)])
            .collect();
        let query = Node::Bind(
            "available".into(),
            Box::new(Node::Scan(0)),
            Box::new(Node::Filter(
                Box::new(Node::Scan(1)),
                both(eq(0, 0), eq(1, 1)),
            )),
            Shape(vec![
                ("site".into(), Kind::Integer),
                ("sku".into(), Kind::Integer),
            ]),
            vec![
                ("site".into(), Expr::Entity(vec![0])),
                ("sku".into(), Expr::Entity(vec![1])),
            ],
            Mode::Exists,
        );
        let rows = query.run(&[requests, stock], &vec![]).ok().unwrap();
        assert_eq!(rows.len(), 256);
        assert!(rows.iter().all(|r| r[0] == Value::Flag(false)));
    }
}
