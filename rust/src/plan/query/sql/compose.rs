//! Each occurrence carries a context and a position. Parent occurrences,
//! including repeated keys, have independent child invocations. All CTEs
//! share one rendering pass, parameter namespace and snapshot.
use super::*;
use crate::plan::codec::placement::{Accumulator, Correlation, ResultEncoding};
use crate::plan::query::{aggregate::Plan, placement::AggregateContract, wire::Mode};
use Sql::{Count, JsonObject, Number};
use target::{Op, Scalar, Table as Source};

pub(super) struct Rows {
    pub name: String,
    pub shape: Shape,
}
type Cells = Vec<(Sql, Kind)>;
impl Rows {
    pub(super) fn cells(&self, alias: &str) -> Cells {
        self.shape
            .0
            .iter()
            .enumerate()
            .map(|(i, (_, k))| (col(alias, &format!("c{i}")), k.clone()))
            .collect()
    }
}

/// Required nested records travel as JSON until a field is selected.
pub(super) struct Env {
    pub(super) x: Cells,
    pub(super) y: Cells,
}

impl Env {
    pub fn new(input: &Rows, args: &Rows) -> Self {
        Self {
            x: input.cells("x"),
            y: args.cells("a"),
        }
    }
    pub(super) fn field(fields: &Cells, p: &Path) -> (Sql, Kind) {
        let (mut value, mut kind) = fields[p[0]].clone();
        for &slot in &p[1..] {
            let Kind::Object(shape) = kind else {
                unreachable!("admitted required path")
            };
            let (label, k) = &shape.0[slot];
            value = Sql::JsonMember(Box::new(value), label.clone(), scalar(k));
            kind = k.clone();
        }
        if matches!(kind, Kind::Text | Kind::Enum(_)) {
            value = value.binary_text();
        }
        (value, kind)
    }
    pub fn expr(&self, e: &Expr<Path>) -> (Sql, Kind) {
        let value = match e {
            Expr::Entity(p) => return Self::field(&self.x, p),
            Expr::Command(p) => return Self::field(&self.y, p),
            Expr::Lit(Value::Flag(v)) => Sql::Flag(*v),
            Expr::Lit(Value::Integer(n)) => {
                return (Number(*n).cast(Scalar::BigInt), Kind::Integer);
            }
            Expr::Lit(Value::Text(t)) => {
                return (
                    Sql::Text(t.clone()).cast(Scalar::Text).binary_text(),
                    Kind::Text,
                );
            }
            Expr::Add(a, b) | Expr::Sub(a, b) => {
                let op = if matches!(e, Expr::Add(..)) {
                    Op::Add
                } else {
                    Op::Sub
                };
                return (self.expr(a).0.binary(op, self.expr(b).0), Kind::Integer);
            }
            Expr::ScaleBy(a, k) => {
                return (
                    self.expr(a).0.binary(Op::Mul, Number(*k as i64)),
                    Kind::Integer,
                );
            }
            Expr::Choose(p, a, b) => {
                let (v, k) = self.expr(a);
                return (
                    Sql::Case(vec![(self.expr(p).0, v)], Some(Box::new(self.expr(b).0))),
                    k,
                );
            }
            Expr::Eq(a, b) => self.expr(a).0.eq(self.expr(b).0),
            Expr::Le(a, b) => self.expr(a).0.binary(Op::Le, self.expr(b).0),
            Expr::Both(a, b) => self.expr(a).0.and(self.expr(b).0),
            _ => unreachable!("validated expression"),
        };
        (value, Kind::Flag)
    }
    pub(super) fn project(&self, cols: &Columns<Expr<Path>>) -> (Vec<Sql>, Shape) {
        let (fields, shape) = cols
            .iter()
            .map(|(name, e)| {
                let (value, k) = self.expr(e);
                (value, (name.clone(), k))
            })
            .unzip();
        (fields, Shape(shape))
    }
}

// The physical column namespace is positional. It cannot collide with
// caller-supplied identifiers or output labels.
pub(super) fn project(query: Select, values: impl IntoIterator<Item = Sql>) -> Select {
    values
        .into_iter()
        .enumerate()
        .fold(query, |q, (i, value)| q.project(&format!("c{i}"), value))
}
fn record(shape: &Shape, values: Vec<Sql>) -> Sql {
    JsonObject(
        shape
            .0
            .iter()
            .zip(values)
            .map(|((name, k), value)| (name.clone(), json_value(value, k)))
            .collect(),
    )
}
pub(super) fn error(label: &str, value: Sql) -> Sql {
    JsonObject(vec![(
        "error".into(),
        JsonObject(vec![(label.into(), value)]),
    )])
}
fn numbered(partition: Option<Sql>, keys: Vec<Sql>) -> Sql {
    Sql::RowNumber(
        partition.map(Box::new),
        keys.into_iter().map(Order::Natural).collect(),
    )
}
fn joined(rows: &Rows, args: &Rows) -> Select {
    Select::from(Source::new(&rows.name).alias("x")).join(
        Source::new(&args.name).alias("a"),
        col("a", "ctx").eq(col("x", "ctx")),
    )
}

pub(super) struct Builder<'a> {
    pub dialect: Dialect,
    plan: &'a Plan<'a>,
    ctes: Vec<Cte>,
    probes: Vec<(String, String)>,
    correlated: bool,
    // Interpreter evaluation order. Every branch returns ctx, pos, err.
    pub errors: Vec<Select>,
}
impl Builder<'_> {
    pub fn cte(&mut self, query: Select) -> String {
        let name = format!("q{}", self.ctes.len());
        self.ctes.push(Cte::Query(name.clone(), query));
        name
    }
    // The probe and consumer must observe the same bounded bag.
    fn bounded(&mut self, path: &str, query: Select) -> String {
        let name = format!("q{}", self.ctes.len());
        self.ctes.push(Cte::Materialized(
            name.clone(),
            query.limit(Number(self.plan.limit as i64 + 1)),
        ));
        self.probes.push((path.into(), name.clone()));
        name
    }
    fn source(&self, path: &str) -> (Relation<'_>, Cells) {
        let scan = &self.plan.scans[path];
        let input = &scan.input;
        let (_, table) = input.binding.adapter.native().expect("qualified source");
        let relation = Relation {
            source: input,
            table,
            alias: "s",
        };
        let cells = input
            .shape
            .0
            .iter()
            .enumerate()
            .map(|(i, (_, k))| {
                let value = if scan.fields.contains(&i) {
                    relation.column(i)
                } else {
                    Sql::Null
                };
                (value, k.clone())
            })
            .collect();
        (relation, cells)
    }
    fn scan(&mut self, path: &str, pred: Option<&Expr<Path>>, args: &Rows) -> Rows {
        let (table, cells) = self.source(path);
        let mut on = table.partition();
        let env = Env {
            x: cells,
            y: args.cells("a"),
        };
        if let Some(p) = pred {
            on = on.and(env.expr(p).0);
        }
        let shape = table.source.shape.clone();
        let q = Select::from(Source::new(&args.name).alias("a"))
            .column(col("a", "ctx"))
            .project("pos", table.ordinal())
            .join(table.table(), on);
        let name = self.bounded(path, project(q, env.x.into_iter().map(|(value, _)| value)));
        Rows { name, shape }
    }
    fn query(&mut self, n: &Prepared, path: &str, args: &Rows) -> Admission<Rows> {
        use Node::*;
        let input = format!("{path}.input");
        match n {
            Join(..) | SumOver(..) => Err(reject(
                RejectionCode::AggregateExpression,
                path,
                "requires a window-capable relational binding",
            )),
            Page(..) => Err(placement::unsupported_page(path)),
            Scan(_) => Ok(self.scan(path, None, args)),
            Filter(x, p) if matches!(**x, Scan(_)) => Ok(self.scan(&input, Some(p), args)),
            Filter(x, p) => {
                let rows = self.query(x, &input, args)?;
                let pred = Env::new(&rows, args).expr(p).0;
                let name = self.cte(
                    joined(&rows, args)
                        .column(Sql::All("x".into()))
                        .filter(pred),
                );
                Ok(Rows {
                    name,
                    shape: rows.shape,
                })
            }
            Project(x, cols) => {
                let rows = self.query(x, &input, args)?;
                let (values, shape) = Env::new(&rows, args).project(cols);
                let q = joined(&rows, args)
                    .column(col("x", "ctx"))
                    .column(col("x", "pos"));
                Ok(Rows {
                    name: self.cte(project(q, values)),
                    shape,
                })
            }
            Group(x, keys, measures) => {
                let rows = self.query(x, &input, args)?;
                Ok(self.group(&rows, args, keys, measures))
            }
            LeftJoin(..) => self.join(n, path, args),
            Bind(..) => self.bind(n, path, args),
        }
    }

    fn join(&mut self, n: &Prepared, path: &str, args: &Rows) -> Admission<Rows> {
        let Node::LeftJoin(label, l, r, p, required, matched) = n else {
            unreachable!()
        };
        let left = self.query(l, &format!("{path}.left"), args)?;
        let at = format!("{path}.right");
        // A direct right scan can seek the scoped index. A derived input has
        // its own context and failures which must be evaluated first.
        let (table, scope, pos, y) = if matches!(**r, Node::Scan(_)) {
            let (s, y) = self.source(&at);
            (s.table(), s.partition(), s.ordinal(), y)
        } else {
            let right = self.query(r, &at, args)?;
            (
                Source::new(&right.name).alias("y"),
                col("x", "ctx").eq(col("y", "ctx")),
                col("y", "pos"),
                right.cells("y"),
            )
        };
        let env = Env {
            x: left.cells("x"),
            y,
        };
        let (mut values, mut shape) = env.project(required);
        let (cols, item) = env.project(matched);
        values.insert(
            0,
            Sql::When(
                Box::new(pos.clone().present()),
                Box::new(record(&item, cols)),
            ),
        );
        shape
            .0
            .insert(0, (label.clone(), Kind::Optional(Box::new(item))));
        let q = Select::from(Source::new(left.name).alias("x"))
            .column(col("x", "ctx"))
            .project("lp", col("x", "pos"))
            .project("rp", pos)
            .left_join(table, scope.and(env.expr(p).0));
        let pairs = self.bounded(path, project(q, values));
        let name = self.cte(Select::from(Source::new(pairs)).column(Sql::Star).project(
            "pos",
            numbered(Some(field("ctx")), vec![field("lp"), field("rp")]),
        ));
        Ok(Rows { name, shape })
    }

    fn bind(&mut self, n: &Prepared, path: &str, args: &Rows) -> Admission<Rows> {
        let Node::Bind(label, outer, child, inputs, params, mode) = n else {
            unreachable!()
        };
        self.correlated = true;
        let parent = self.query(outer, &format!("{path}.outer"), args)?;
        let (values, _) = Env::new(&parent, args).project(params);
        let ctx = col("x", "ctx");
        let pos = col("x", "pos");
        let ids = self.cte(project(
            joined(&parent, args)
                .project("ctx", numbered(None, vec![ctx.clone(), pos.clone()]))
                .project("owner", ctx.clone())
                .project("ord", pos.clone()),
            values,
        ));
        let child_args = Rows {
            name: ids.clone(),
            shape: inputs.clone(),
        };
        let start = self.errors.len();
        let rows = self.query(child, &format!("{path}.child"), &child_args)?;
        let result = self.pack(&rows, mode);
        let count = col("b", "n").coalesce(Number(0));
        let matches = col("a", "ctx").eq(col("b", "ctx"));
        let (value, kind) = match mode {
            Mode::Exists => (count.binary(Op::Gt, Number(0)), Kind::Flag),
            Mode::Collect => (
                col("b", "items").coalesce(Sql::JsonArray(vec![])),
                Kind::Collection(Box::new(rows.shape)),
            ),
            Mode::Scalar => {
                let pair = Sql::JsonArray(vec![Sql::Text(label.clone()), count.clone()]);
                self.errors.push(
                    Select::from(Source::new(&ids).alias("a"))
                        .column(col("a", "ctx"))
                        .project("pos", Number(0))
                        .project("err", error("cardinality", pair))
                        .left_join(Source::new(&result).alias("b"), matches.clone())
                        .filter(count.binary(Op::Ne, Number(1))),
                );
                (col("b", "item"), Kind::Object(Box::new(rows.shape)))
            }
        };
        // Finish each child before checking cardinality. An earlier parent's
        // cardinality error beats a later child's evaluation error.
        if self.errors.len() > start {
            let errors = self.errors.split_off(start);
            let first = self.first(errors);
            self.errors.push(
                Select::from(Source::new(&ids).alias("a"))
                    .project("ctx", col("a", "owner"))
                    .project("pos", col("a", "ord"))
                    .column(col("e", "err"))
                    .join(
                        Source::new(first).alias("e"),
                        col("a", "ctx").eq(col("e", "ctx")),
                    ),
            );
        }
        let query = Select::from(Source::new(parent.name).alias("x"))
            .column(ctx.clone())
            .column(pos.clone())
            .join(
                Source::new(ids).alias("a"),
                ctx.eq(col("a", "owner")).and(pos.eq(col("a", "ord"))),
            )
            .left_join(Source::new(result).alias("b"), matches);
        let mut shape = parent.shape;
        let values =
            std::iter::once(value).chain((0..shape.0.len()).map(|i| col("x", &format!("c{i}"))));
        let name = self.cte(project(query, values));
        shape.0.insert(0, (label.clone(), kind));
        Ok(Rows { name, shape })
    }

    fn first(&mut self, errors: Vec<Select>) -> String {
        let branches = errors
            .into_iter()
            .enumerate()
            .map(|(i, q)| {
                Select::derived(vec![q], "f")
                    .project("phase", Number(i as i64))
                    .column(Sql::All("f".into()))
            })
            .collect();
        let ranked = Select::derived(branches, "u")
            .column(field("ctx"))
            .column(field("err"))
            .project(
                "priority",
                numbered(Some(field("ctx")), vec![field("phase"), field("pos")]),
            );
        self.cte(
            Select::derived(vec![ranked], "ranked")
                .column(field("ctx"))
                .column(field("err"))
                .filter(field("priority").eq(Number(1))),
        )
    }

    fn pack(&mut self, rows: &Rows, mode: &Mode) -> String {
        let source = Source::new(&rows.name);
        if matches!(mode, Mode::Exists) {
            return self.cte(
                Select::from(source)
                    .column(field("ctx"))
                    .project("n", Count)
                    .group_by(field("ctx")),
            );
        }
        let row = record(
            &rows.shape,
            (0..rows.shape.0.len())
                .map(|i| field(&format!("c{i}")))
                .collect(),
        );
        if matches!(mode, Mode::Scalar) {
            // Count the full result but only construct the single payload on success.
            let ranked = Select::from(source)
                .column(Sql::Star)
                .project("n", Sql::PartitionCount(Box::new(field("ctx"))))
                .project("rn", numbered(Some(field("ctx")), vec![field("pos")]));
            return self.cte(
                Select::derived(vec![ranked], "s")
                    .column(field("ctx"))
                    .column(field("n"))
                    .project(
                        "item",
                        Sql::When(Box::new(field("n").eq(Number(1))), Box::new(row)),
                    )
                    .filter(field("rn").eq(Number(1))),
            );
        }
        // SQLite needs an ordered subquery across the supported versions.
        let (query, items) = match self.dialect {
            Dialect::Postgres => (
                Select::from(source),
                Sql::JsonGroup(Box::new(row), Some(Box::new(field("pos")))),
            ),
            Dialect::Sqlite => {
                let sorted = Select::from(source)
                    .column(field("ctx"))
                    .project("item", row)
                    .order_by(field("ctx"))
                    .order_by(field("pos"));
                (
                    Select::derived(vec![sorted], "items"),
                    Sql::JsonGroup(Box::new(field("item")), None),
                )
            }
        };
        self.cte(
            query
                .column(field("ctx"))
                .project("n", Count)
                .project("items", items)
                .group_by(field("ctx")),
        )
    }
}

impl Dialect {
    pub(in crate::plan::query) fn aggregate(
        self,
        q: &QueryPlan,
        plan: &Plan<'_>,
        domain: &str,
    ) -> Admission<Stage> {
        let mut b = Builder {
            dialect: self,
            plan,
            ctes: vec![],
            probes: vec![],
            correlated: false,
            errors: vec![],
        };
        let params = q.params.0.iter().enumerate().map(|(i, (name, k))| {
            if !plan.params.contains(&i) {
                return Sql::Null;
            }
            let arg = argument(name);
            match self {
                Self::Postgres => arg.cast(scalar(k)),
                Self::Sqlite => arg,
            }
        });
        // Introduce the partition before all arguments in both dialects.
        let scope = param(PARTITION);
        let scope = if self == Self::Postgres {
            scope.cast(Scalar::Text)
        } else {
            scope
        };
        let seed = Select::values()
            .project("ctx", Number(0))
            .project("scope", scope);
        let args = Rows {
            name: b.cte(project(seed, params)),
            shape: q.params.clone(),
        };
        let rows = if let Node::Page(input, spec) = &q.plan {
            let mut rows = b.query(input, "root.input", &args)?;
            rows.name = b.cte(page::grouped::window(q, spec, &rows.name)?);
            rows
        } else {
            b.query(&q.plan, "root", &args)?
        };
        let result = b.pack(&rows, &Mode::Collect);
        let items = Select::from(Source::new(result))
            .column(field("items"))
            .scalar()
            .coalesce(Sql::JsonArray(vec![]));
        let mut answer = JsonObject(vec![("rows".into(), Sql::Json(Box::new(items)))]);
        if !b.errors.is_empty() {
            let errors = std::mem::take(&mut b.errors);
            let first = b.first(errors);
            answer = Select::from(Source::new(first))
                .column(field("err"))
                .scalar()
                .coalesce(answer);
        }
        let limit = Number(plan.limit as i64);
        let (bounded_inputs, probes): (Vec<_>, Vec<_>) = b
            .probes
            .into_iter()
            .map(|(path, name)| {
                let count = Select::from(Source::new(name)).column(Count).scalar();
                (path, count.binary(Op::Gt, limit.clone()))
            })
            .unzip();
        let exceeded = probes
            .into_iter()
            .reduce(|a, b| a.binary(Op::Or, b))
            .expect("at least one bounded input");
        let output = Sql::Case(
            vec![(exceeded, error("workLimit", limit))],
            Some(Box::new(answer)),
        );
        let contract = AggregateContract {
            max_input_rows: plan.limit,
            bounded_inputs,
            correlation: b.correlated.then_some(Correlation::ParentOccurrence),
            accumulator: match self {
                Self::Postgres => Accumulator::Numeric,
                Self::Sqlite => Accumulator::SignedLimbs32,
            },
            result: ResultEncoding::QueryResult,
        };
        let sql = statement(
            self,
            Select::values().column(output),
            &b.ctes,
            Some(contract),
        )?;
        Ok(Stage {
            node: "root".into(),
            location: domain.into(),
            action: Action::Statement(sql),
        })
    }
}
