//! PostgreSQL pushdown for a flat relation consumed by a grouped view.
//! Each CTE has positional columns. The view owns final ordering, so source
//! encounter order is unobservable. No LIMIT or detail key enters a window.
use super::{
    compose::{Env, Rows, project},
    *,
};
use crate::plan::{
    application::Application,
    codec::{Direction, PageColumn},
    infra::{Placement, ReadTable},
    query::wire::Measure,
};
use Sql::{Flag, Number, Text};
use target::{Op, Table as Source};

struct Compiler<'a> {
    query: &'a QueryPlan,
    scope: &'a str,
    tables: &'a [ReadTable],
    placements: &'a [Placement],
    inputs: Vec<Cte>,
    errors: Vec<Select>,
}

fn read(r: &Rows) -> Select {
    Select::from(Source::new(&r.name).alias("x"))
}
fn fields(r: &Rows) -> impl Iterator<Item = Sql> + '_ {
    (0..r.shape.0.len()).map(|i| col("x", &format!("c{i}")))
}
fn cell(r: &Rows, key: &PageColumn<Path>, ordered: bool) -> Sql {
    let (value, kind) = Env::field(&r.cells("x"), &key.field);
    if ordered && kind == Kind::Text {
        Sql::Utf16(Box::new(value))
    } else {
        value
    }
}

impl Compiler<'_> {
    fn emit(&mut self, query: Select, shape: Shape) -> Rows {
        let name = format!("r{}", self.inputs.len());
        self.inputs
            .push(Cte::Query(name.clone(), query.project("hit", Flag(true))));
        Rows { name, shape }
    }

    fn scan(&mut self, index: usize) -> Check<Rows> {
        let e = &self.query.sources[index].entity;
        let shape = e.fields.clone();
        let (select, fields) = if let Some(t) = self.tables.iter().find(|t| t.subject.id == e.id) {
            let keys = t.keys.iter().map(|name| col("s", name)).collect();
            let identity = Sql::JsonArray(keys).cast(Scalar::Text);
            let fields = shape
                .0
                .iter()
                .map(|(n, k)| {
                    if n == &e.identity {
                        identity.clone()
                    } else if n == &e.partition {
                        Text(self.scope.into()).cast(Scalar::Text)
                    } else {
                        tables::read_column(t, n).cast(scalar(k))
                    }
                })
                .collect::<Vec<_>>();
            (
                Select::from(Source::new(&t.table).in_schema("public").alias("s")),
                fields,
            )
        } else {
            let select = Select::from(Source::new("entities").in_schema("cohesive").alias("s"))
                .filter(col("s", "root").eq(Text(e.id.clone())))
                .filter(col("s", "route").eq(tables::ledger_route(
                    self.placements,
                    &e.id,
                    self.scope,
                )));
            let fields = shape
                .0
                .iter()
                .map(|(name, k)| {
                    // The ledger key is the indexed representation of the identity.
                    if name == &e.identity && *k == Kind::Text {
                        return col("s", "key");
                    }
                    Sql::JsonMember(Box::new(col("s", "body")), name.clone(), scalar(k))
                })
                .collect();
            (select, fields)
        };
        Ok(self.emit(project(select, fields), shape))
    }

    fn lower(&mut self, node: &Prepared) -> Check<Rows> {
        use Node::*;
        let env = |input: &Rows| Env {
            x: input.cells("x"),
            y: vec![(param("key").cast(Scalar::Text), Kind::Text)],
        };
        Ok(match node {
            Scan(i) => self.scan(*i)?,
            Filter(x, p) => {
                let x = self.lower(x)?;
                let scope = env(&x);
                let condition = match access::direct_equality(p) {
                    Some((field, arg)) => {
                        tables::key_equals(scope.x[field].0.clone(), scope.y[arg].0.clone())
                    }
                    None => scope.expr(p).0,
                };
                let q = read(&x).filter(condition);
                self.emit(project(q, fields(&x)), x.shape.clone())
            }
            Project(x, cols) => {
                let x = self.lower(x)?;
                let (vals, s) = env(&x).project(cols);
                self.emit(project(read(&x), vals), s)
            }
            Join(l, r, test, cols, fallback) => {
                let x = self.lower(l)?;
                let y = self.lower(r)?;
                let both = Env::new(&x, &y);
                let (mut values, s) = both.project(cols);
                let on = both.expr(test).0;
                let right = Source::new(y.name).alias("a");
                let q = if let Some(miss) = fallback {
                    let (defaults, _) = env(&x).project(miss);
                    values = values
                        .into_iter()
                        .zip(defaults)
                        .map(|(v, d)| Sql::Case(vec![(col("a", "hit"), v)], Some(Box::new(d))))
                        .collect();
                    read(&x).left_join(right, on)
                } else {
                    read(&x).join(right, on)
                };
                self.emit(project(q, values), s)
            }
            Group(x, keys, measures) => {
                let x = self.lower(x)?;
                let scope = env(&x);
                let (by, layout) = scope.project(keys);
                let mut query = read(&x);
                for key in &by {
                    query = query.group_by(key.clone());
                }
                let mut values = Vec::new();
                let mut shape = Shape(vec![]);
                for (name, m) in measures {
                    let (expr, kind) = match m {
                        Measure::Key(p) => (by[p[0]].clone(), layout.0[p[0]].1.clone()),
                        Measure::Sum(v) => (
                            Sql::Sum(Box::new(scope.expr(v).0))
                                .coalesce(Number(0))
                                .cast(Scalar::BigInt),
                            Kind::Integer,
                        ),
                        Measure::Count => (Sql::Count, Kind::Integer),
                        _ => return Err("grouped read supports key, sum and count measures".into()),
                    };
                    values.push(expr);
                    shape.0.push((name.clone(), kind));
                }
                self.emit(project(query, values), shape)
            }
            SumOver(name, x, value, parts, order) => {
                let x = self.lower(x)?;
                let keys = parts.iter().map(|k| cell(&x, k, false)).collect();
                let terms = order
                    .iter()
                    .map(|key| match key.direction {
                        Direction::Asc => Order::Asc(cell(&x, key, true)),
                        Direction::Desc => Order::Desc(cell(&x, key, true)),
                    })
                    .collect();
                let sum = Sql::WindowSum(Box::new(Env::field(&x.cells("x"), value).0), keys, terms)
                    .coalesce(Number(0))
                    .cast(Scalar::BigInt);
                let query = project(read(&x), std::iter::once(sum).chain(fields(&x)));
                // A strict prefix requires a total order within every partition.
                // Check the input independently of any subsequent row filters.
                if !order.is_empty() {
                    let mut duplicates = read(&x).project("payload", Sql::Null.cast(Scalar::Json));
                    for k in parts.iter().chain(order) {
                        duplicates = duplicates.group_by(cell(&x, k, false));
                    }
                    self.errors
                        .push(duplicates.having(Sql::Count.binary(Op::Gt, Number(1))));
                }
                let mut shape = x.shape;
                shape.0.insert(0, (name.clone(), Kind::Integer));
                self.emit(query, shape)
            }
            _ => return Err(
                "grouped read requires a flat SQL relation without paging or correlated subqueries"
                    .into(),
            ),
        })
    }
}

/// Compile once, with one bound argument, one snapshot and a result overflow sentinel.
pub(crate) fn compile(
    query: &QueryPlan,
    app: &Application,
    tables: &[ReadTable],
    placements: &[Placement],
    budget: u64,
) -> Check<String> {
    if !matches!(query.params.0.as_slice(), [(_, Kind::Text)])
        || !query
            .source_slots()
            .all(|s| app.queries().any(|(_, q)| q.source_slots().any(|e| e == s)))
    {
        return Err(
            "grouped read requires one text key and exact registered catalog sources".into(),
        );
    }
    query.storage_sources(app, tables)?;
    let mut compiler = Compiler {
        query,
        scope: &app.partition,
        tables,
        placements,
        inputs: vec![],
        errors: vec![],
    };
    let rows = compiler.lower(&query.plan)?;
    if rows.shape.0.len() > 100 {
        return Err("grouped projection exceeds PostgreSQL array width".into());
    }
    compiler
        .errors
        .push(read(&rows).project("payload", Sql::JsonArray(fields(&rows).collect())));
    // UNION ALL has no ordering guarantee. A marker is either observed, or
    // max_rows + 1 data rows precede it and the host rejects the extra row.
    // Never truncate to the budget itself or publish a partial response.
    let template = Select::derived(compiler.errors, "v")
        .column(col("v", "payload"))
        .limit(Number(budget as i64 + 1))
        .compile_with(Dialect::Postgres, &compiler.inputs)
        .map_err(|e| e.to_string())?;
    if template.parameters() != ["key"] {
        return Err("grouped read must use its argument".into());
    }
    Ok(template.into_parts().0)
}
