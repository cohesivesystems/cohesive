//! A group is identified by all its varying keys, independently of any
//! uniqueness claims on the contributing rows. Track source slots through
//! projection aliases, HAVING, and the required side of outer joins.
use super::*;
use crate::plan::query::{aggregate::Plan, wire::Measure};

struct Lineage<'a> {
    source: &'a Input<'a>,
    fixed: Vec<usize>,
    // None denotes an optional match or a computed value (e.g. SUM).
    columns: Vec<Option<usize>>,
    groups: Option<Vec<usize>>,
}

impl Lineage<'_> {
    fn field(&self, expr: &Expr<Path>) -> Option<usize> {
        if let Expr::Entity(p) = expr
            && let [slot] = p.as_slice()
        {
            self.columns[*slot]
        } else {
            None
        }
    }
}

fn trace<'a>(
    plan: &'a Plan<'a>,
    n: &Prepared,
    path: &str,
    inputs: &mut Inputs,
) -> Admission<Lineage<'a>> {
    let child = format!("{path}.input");
    match n {
        Node::Filter(x, p) if matches!(**x, Node::Scan(_)) => {
            let source = &plan.scans[&child].input;
            let lookup = access::predicate(p, path)?;
            if lookup.key != source.key {
                return Err(fail("page requires the scoped aggregate lookup"));
            }
            Ok(Lineage {
                source,
                fixed: prefix(source, lookup.flag),
                columns: (0..source.shape.0.len()).map(Some).collect(),
                groups: None,
            })
        }
        Node::Filter(x, _) => trace(plan, x, &child, inputs),
        Node::Project(x, cols) => {
            let mut rows = trace(plan, x, &child, inputs)?;
            rows.columns = cols.iter().map(|(_, e)| rows.field(e)).collect();
            Ok(rows)
        }
        Node::LeftJoin(_, l, r, _, cols, _) if matches!(**r, Node::Scan(_)) => {
            let mut rows = trace(plan, l, &format!("{path}.left"), inputs)?;
            let right = &plan.scans[&format!("{path}.right")].input;
            probe(right, rows.groups.is_some(), inputs)?;
            rows.columns = std::iter::once(None)
                .chain(cols.iter().map(|(_, e)| rows.field(e)))
                .collect();
            Ok(rows)
        }
        Node::Group(x, keys, measures) => {
            let mut rows = trace(plan, x, &child, inputs)?;
            if rows.groups.is_some() {
                return Err(fail("page supports one grouping level"));
            }
            let slots = keys
                .iter()
                .map(|(_, e)| {
                    rows.field(e)
                        .ok_or_else(|| fail("page requires direct group keys"))
                })
                .collect::<Admission<Vec<_>>>()?;
            rows.columns = measures
                .iter()
                .map(|(_, m)| match m {
                    Measure::Key(p) if p.len() == 1 => Some(slots[p[0]]),
                    _ => None,
                })
                .collect();
            rows.groups = Some(slots);
            Ok(rows)
        }
        _ => Err(fail(
            "grouped page requires a scoped scan and direct right inputs",
        )),
    }
}

pub(super) fn verify(
    plan: &Plan<'_>,
    input: &Prepared,
    page: &Window,
    q: &QueryPlan,
    inputs: &mut Inputs,
) -> Admission<()> {
    let rows = trace(plan, input, "root.input", inputs)?;
    let source = rows.source;
    let (_, table) = source.binding.adapter.native().expect("aggregate source");
    let access = evidence(table)?;
    let mut covered = BTreeSet::new();
    if page.order_by.len() > 32 {
        return Err(fail("native page exceeds 32 ordering keys"));
    }
    for k in &page.order_by {
        let [i] = k.field.as_slice() else {
            return Err(fail("page requires direct ordering fields"));
        };
        let origin = rows.columns[*i];
        if q.result.0[*i].1 == Kind::Text
            && !origin.is_some_and(|s| access.ascii_fields.contains(source.name(s)))
        {
            return Err(fail(
                "text order needs ASCII evidence on the source group key",
            ));
        }
        if let Some(slot) = origin {
            covered.insert(slot);
        }
    }
    let mut fields = rows.fixed;
    let fixed = fields.len();
    for key in rows
        .groups
        .ok_or_else(|| fail("expected grouped page input"))?
    {
        if !fields.contains(&key) {
            if !covered.contains(&key) {
                return Err(fail("page order must include every varying group key"));
            }
            fields.push(key);
        }
    }
    let index = supporting(source, &fields, fixed)?;
    inputs.insert(source.node.clone(), PageInput::GroupInput { index });
    for scan in plan.scans.values() {
        scan.input.require_index()?;
    }
    Ok(())
}

// Limit the completed relation. The builder retains all upstream work
// probes and failure CTEs, even if the requested page is empty. Reassign
// positions so that result packing cannot restore first-occurrence order.
pub(in crate::plan::query::sql) fn window<'a>(
    q: &'a QueryPlan,
    page: &Window,
    dialect: Dialect,
    from: &str,
    slots: &mut Slots<'a>,
) -> Admission<String> {
    let mut terms = Vec::new();
    for k in &page.order_by {
        let i = k.field[0];
        let mut column = format!("c{i}");
        if q.result.0[i].1 == Kind::Text {
            column = dialect.binary(column);
        }
        terms.push(Term {
            name: q.result.0[i].0.clone(),
            column,
            direction: k.direction,
            bound: argument(q, k, slots)?,
        });
    }
    let predicate = seek(&terms)
        .map(|p| format!(" WHERE {p}"))
        .unwrap_or_default();
    let order = order(&terms);
    let columns = (0..q.result.0.len())
        .map(|i| format!(", l.c{i}"))
        .collect::<String>();
    Ok(format!(
        "SELECT l.ctx, ROW_NUMBER() OVER (ORDER BY {order}) AS pos{columns} FROM {from} l{predicate} ORDER BY {order} {}",
        limit(page)
    ))
}
