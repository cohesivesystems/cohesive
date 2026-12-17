//! Set-based lowering. Every relation carries (ctx, pos): the invocation
//! whose arguments it uses, and a unique ordered occurrence in that invocation.
//! A binding gives each parent its own child context, even for repeated keys.
use super::*;
use crate::plan::codec::placement::{Accumulator, Correlation, ResultEncoding};
use crate::plan::query::{aggregate::Plan, placement::AggregateContract, wire::Mode};

pub(super) struct Rows {
    pub name: String,
    pub shape: Shape,
}

type Cells = Vec<(String, Kind)>;

impl Rows {
    pub fn cells(&self, alias: &str) -> Cells {
        self.shape
            .0
            .iter()
            .enumerate()
            .map(|(i, (_, k))| (format!("{alias}.c{i}"), k.clone()))
            .collect()
    }
}

/// All values are typed by the admitted IR. Keep required scalar records in
/// JSON until a path selects one field, then restore its exact SQL type.
pub(super) struct Env {
    pub dialect: Dialect,
    pub x: Cells,
    pub y: Cells,
}

fn pg_type(kind: &Kind) -> &'static str {
    match kind {
        Kind::Integer => "bigint",
        Kind::Flag => "boolean",
        Kind::Text | Kind::Enum(_) => "text",
        _ => "jsonb",
    }
}

impl Env {
    pub fn new(dialect: Dialect, input: &Rows, args: &Rows) -> Self {
        Self {
            dialect,
            x: input.cells("x"),
            y: args.cells("a"),
        }
    }

    fn field(&self, fields: &Cells, p: &Path) -> Admission<(String, Kind)> {
        let (mut sql, mut kind) = fields[p[0]].clone();
        for &slot in &p[1..] {
            let Kind::Object(shape) = kind else {
                unreachable!("admitted required path")
            };
            let (label, k) = &shape.0[slot];
            let key = self.dialect.label(label)?;
            sql = match self.dialect {
                Dialect::Postgres => format!("CAST(({sql} ->> {key}) AS {})", pg_type(k)),
                // json_each compares the label as data, including quotes and dots.
                Dialect::Sqlite => format!(
                    "(SELECT j.value FROM json_each({sql}) AS j WHERE j.key = {key} COLLATE BINARY)"
                ),
            };
            kind = k.clone();
        }
        if matches!(kind, Kind::Text | Kind::Enum(_)) {
            sql = self.dialect.binary(sql)
        }
        Ok((sql, kind))
    }

    pub fn expr(&self, e: &Expr<Path>) -> Admission<(String, Kind)> {
        let sql = match e {
            Expr::Entity(p) => return self.field(&self.x, p),
            Expr::Command(p) => return self.field(&self.y, p),
            Expr::Lit(Value::Flag(v)) => self.dialect.flag(*v).into(),
            Expr::Eq(a, b) | Expr::Le(a, b) | Expr::Both(a, b) => {
                let op = match e {
                    Expr::Eq(..) => "=",
                    Expr::Le(..) => "<=",
                    _ => "AND",
                };
                format!("({} {op} {})", self.expr(a)?.0, self.expr(b)?.0)
            }
            _ => unreachable!("validated expression"),
        };
        Ok((sql, Kind::Flag))
    }

    fn project(&self, cols: &Columns<Expr<Path>>) -> Admission<(Vec<String>, Shape)> {
        let mut fields = vec![];
        let mut shape = vec![];
        for (name, e) in cols {
            let (value, k) = self.expr(e)?;
            fields.push(value);
            shape.push((name.clone(), k));
        }
        Ok((fields, Shape(shape)))
    }
}

// Internal column names depend only on slot positions. They cannot collide
// with a physical name, a result label or an argument from the caller.
fn select(values: &[String]) -> String {
    values
        .iter()
        .enumerate()
        .map(|(i, v)| format!(", {v} AS c{i}"))
        .collect()
}

pub(super) struct Builder<'a> {
    pub dialect: Dialect,
    plan: &'a Plan<'a>,
    ctes: Vec<String>,
    probes: Vec<(String, String)>,
    partition: String,
    correlated: bool,
    // Ordered in interpreter evaluation order. Each query returns ctx, pos, err.
    pub errors: Vec<String>,
}

impl Builder<'_> {
    pub fn cte(&mut self, sql: String) -> String {
        let name = format!("q{}", self.ctes.len());
        self.ctes.push(format!("{name} AS ({sql})"));
        name
    }

    // A probe and its consumer must see the exact same bounded bag.
    fn bounded(&mut self, path: &str, sql: String) -> String {
        let name = format!("q{}", self.ctes.len());
        self.ctes.push(format!(
            "{name} AS MATERIALIZED ({sql} LIMIT {})",
            self.plan.limit + 1
        ));
        self.probes.push((path.to_owned(), name.clone()));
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
        // Keep stable logical slot positions without reading unused columns.
        let cells = input
            .shape
            .0
            .iter()
            .enumerate()
            .map(|(i, (_, k))| {
                let value = if scan.fields.contains(&i) {
                    relation.column(i)
                } else {
                    "NULL".into()
                };
                (value, k.clone())
            })
            .collect();
        (relation, cells)
    }

    fn scope(&self, table: &Relation<'_>) -> String {
        self.dialect
            .equality(table.column(table.source.partition), self.partition.clone())
    }

    fn scan(&mut self, path: &str, pred: Option<&Expr<Path>>, args: &Rows) -> Admission<Rows> {
        let (table, cells) = self.source(path);
        let values = cells.iter().map(|(sql, _)| sql.clone()).collect::<Vec<_>>();
        let mut on = self.scope(&table);
        if let Some(p) = pred {
            let env = Env {
                dialect: self.dialect,
                x: cells,
                y: args.cells("a"),
            };
            on += &format!(" AND {}", env.expr(p)?.0);
        }
        let shape = table.source.shape.clone();
        let name = self.bounded(
            path,
            format!(
                "SELECT a.ctx, {} AS pos{} FROM {} a JOIN {} ON {on}",
                table.ordinal(),
                select(&values),
                args.name,
                table.table_name()
            ),
        );
        Ok(Rows { name, shape })
    }

    fn query(&mut self, n: &Prepared, path: &str, args: &Rows) -> Admission<Rows> {
        use Node::*;
        let input = format!("{path}.input");
        match n {
            Page(..) => Err(placement::unsupported_page(path)),
            Scan(_) => self.scan(path, None, args),
            Filter(x, p) if matches!(**x, Scan(_)) => self.scan(&input, Some(p), args),
            Filter(x, p) => {
                let rows = self.query(x, &input, args)?;
                let pred = Env::new(self.dialect, &rows, args).expr(p)?.0;
                let name = self.cte(format!(
                    "SELECT x.* FROM {} x JOIN {} a ON a.ctx = x.ctx WHERE {pred}",
                    rows.name, args.name
                ));
                Ok(Rows {
                    name,
                    shape: rows.shape,
                })
            }
            Project(x, cols) => {
                let rows = self.query(x, &input, args)?;
                let (values, shape) = Env::new(self.dialect, &rows, args).project(cols)?;
                let name = self.cte(format!(
                    "SELECT x.ctx, x.pos{} FROM {} x JOIN {} a ON a.ctx = x.ctx",
                    select(&values),
                    rows.name,
                    args.name
                ));
                Ok(Rows { name, shape })
            }
            Group(x, keys, measures) => {
                let rows = self.query(x, &input, args)?;
                self.group(&rows, args, keys, measures)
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
        // A physical right input can use its scoped index in the ON clause.
        // A derived input has its own context and its own observable failures.
        let (table, scope, pos, y) = if matches!(**r, Node::Scan(_)) {
            let (s, y) = self.source(&at);
            (s.table_name(), self.scope(&s), s.ordinal(), y)
        } else {
            let right = self.query(r, &at, args)?;
            (
                format!("{} y", right.name),
                "x.ctx = y.ctx".into(),
                "y.pos".into(),
                right.cells("y"),
            )
        };
        let env = Env {
            dialect: self.dialect,
            x: left.cells("x"),
            y,
        };
        let (mut values, mut shape) = env.project(required)?;
        let (cols, item) = env.project(matched)?;
        let body = self.dialect.record(&item, cols)?;
        values.insert(0, format!("CASE WHEN {pos} IS NOT NULL THEN {body} END"));
        shape
            .0
            .insert(0, (label.clone(), Kind::Optional(Box::new(item))));
        let pairs = self.bounded(
            path,
            format!(
                "SELECT x.ctx, x.pos AS lp, {pos} AS rp{} \
            FROM {} x LEFT JOIN {table} ON {scope} AND {}",
                select(&values),
                left.name,
                env.expr(p)?.0
            ),
        );
        let name = self.cte(format!(
            "SELECT *, ROW_NUMBER() OVER (PARTITION BY ctx ORDER BY lp,rp) AS pos FROM {pairs}"
        ));
        Ok(Rows { name, shape })
    }

    fn bind(&mut self, n: &Prepared, path: &str, args: &Rows) -> Admission<Rows> {
        let Node::Bind(label, outer, child, inputs, params, mode) = n else {
            unreachable!()
        };
        self.correlated = true;
        let parent = self.query(outer, &format!("{path}.outer"), args)?;
        let (values, _) = Env::new(self.dialect, &parent, args).project(params)?;
        let ids = self.cte(format!(
            "SELECT ROW_NUMBER() OVER (ORDER BY x.ctx,x.pos) AS ctx, \
            x.ctx AS owner, x.pos AS ord{} FROM {} x JOIN {} a ON a.ctx = x.ctx",
            select(&values),
            parent.name,
            args.name
        ));
        let child_args = Rows {
            name: ids.clone(),
            shape: inputs.clone(),
        };
        let start = self.errors.len();
        let rows = self.query(child, &format!("{path}.child"), &child_args)?;
        let result = self.pack(&rows, mode)?;
        let count = "COALESCE(b.n,0)";
        let (value, kind) = match mode {
            Mode::Exists => (format!("({count} > 0)"), Kind::Flag),
            Mode::Collect => (
                format!("COALESCE(b.items,{})", self.dialect.empty()),
                Kind::Collection(Box::new(rows.shape)),
            ),
            Mode::Scalar => {
                let key = self.dialect.label(label)?;
                let pair = match self.dialect {
                    Dialect::Postgres => format!("jsonb_build_array({key},{count})"),
                    Dialect::Sqlite => format!("json_array({key},{count})"),
                };
                let detail = self.dialect.object(vec![format!("'cardinality',{pair}")])?;
                let err = self.dialect.object(vec![format!("'error',{detail}")])?;
                self.errors.push(format!(
                    "SELECT a.ctx, 0 AS pos, {err} AS err \
                    FROM {ids} a LEFT JOIN {result} b ON a.ctx = b.ctx WHERE {count} <> 1"
                ));
                ("b.item".into(), Kind::Object(Box::new(rows.shape)))
            }
        };
        // For each parent the child runs to completion before cardinality is
        // checked. An earlier parent's cardinality beats a later child's error.
        if self.errors.len() > start {
            let errors = self.errors.split_off(start);
            let first = self.first(errors);
            self.errors.push(format!(
                "SELECT a.owner AS ctx,a.ord AS pos,e.err \
                FROM {ids} a JOIN {first} e ON a.ctx=e.ctx"
            ));
        }
        let mut shape = parent.shape;
        let mut fields = vec![value];
        fields.extend((0..shape.0.len()).map(|i| format!("x.c{i}")));
        shape.0.insert(0, (label.clone(), kind));
        let name = self.cte(format!(
            "SELECT x.ctx,x.pos{} FROM {} x \
            JOIN {ids} a ON x.ctx=a.owner AND x.pos=a.ord LEFT JOIN {result} b ON b.ctx=a.ctx",
            select(&fields),
            parent.name
        ));
        Ok(Rows { name, shape })
    }

    fn first(&mut self, errors: Vec<String>) -> String {
        let union = errors
            .into_iter()
            .enumerate()
            .map(|(i, s)| format!("SELECT {i} AS phase, f.* FROM ({s}) f"))
            .collect::<Vec<_>>()
            .join(" UNION ALL ");
        self.cte(format!(
            "SELECT ctx,err FROM (SELECT ctx,err, \
            ROW_NUMBER() OVER (PARTITION BY ctx ORDER BY phase,pos) AS priority \
            FROM ({union}) u) ranked WHERE priority=1"
        ))
    }

    fn pack(&mut self, rows: &Rows, mode: &Mode) -> Admission<String> {
        if matches!(mode, Mode::Exists) {
            return Ok(self.cte(format!(
                "SELECT ctx, COUNT(*) AS n FROM {} GROUP BY ctx",
                rows.name
            )));
        }
        let row = self.dialect.record(
            &rows.shape,
            (0..rows.shape.0.len()).map(|i| format!("c{i}")).collect(),
        )?;
        // Scalar cardinality needs the full count but only one payload.
        // Avoid constructing an array of every row on the error path.
        if matches!(mode, Mode::Scalar) {
            return Ok(self.cte(format!(
                "SELECT ctx,n,CASE WHEN n=1 THEN {row} END AS item FROM \
                (SELECT *,COUNT(*) OVER (PARTITION BY ctx) AS n, \
                ROW_NUMBER() OVER (PARTITION BY ctx ORDER BY pos) AS rn FROM {}) s WHERE rn=1",
                rows.name
            )));
        }
        let sql = match self.dialect {
            Dialect::Postgres => format!(
                "SELECT ctx,COUNT(*) AS n,jsonb_agg({row} ORDER BY pos) AS items FROM {} GROUP BY ctx",
                rows.name
            ),
            Dialect::Sqlite => format!(
                "SELECT ctx,COUNT(*) AS n,json_group_array(json(item)) AS items \
                FROM (SELECT ctx,{row} AS item FROM {} ORDER BY ctx,pos) GROUP BY ctx",
                rows.name
            ),
        };
        Ok(self.cte(sql))
    }
}

impl Dialect {
    fn record(self, shape: &Shape, values: Vec<String>) -> Admission<String> {
        self.object(
            shape
                .0
                .iter()
                .zip(values)
                .map(|((name, k), sql)| {
                    Ok(format!(
                        "{}, {}",
                        self.label(name)?,
                        self.json_value(sql, k)
                    ))
                })
                .collect::<Admission<_>>()?,
        )
    }

    fn empty(self) -> &'static str {
        match self {
            Self::Postgres => "'[]'::jsonb",
            Self::Sqlite => "json('[]')",
        }
    }

    pub(in crate::plan::query) fn aggregate(
        self,
        q: &QueryPlan,
        plan: &Plan<'_>,
        domain: &str,
    ) -> Admission<Stage> {
        let mut slots = Slots::default();
        let scope = slots.bind(Parameter::Partition);
        let mut b = Builder {
            dialect: self,
            plan,
            ctes: vec![],
            probes: vec![],
            partition: scope.clone(),
            correlated: false,
            errors: vec![],
        };
        let mut params = vec![];
        for (i, (name, k)) in q.params.0.iter().enumerate() {
            if !plan.params.contains(&i) {
                params.push("NULL".into());
                continue;
            }
            let arg = slots.bind(Parameter::Argument(name.clone()));
            params.push(match self {
                Self::Postgres => format!("CAST({arg} AS {})", pg_type(k)),
                Self::Sqlite => arg,
            });
        }
        // SQLite assigns $N markers by first occurrence. Introduce the
        // partition first, even when argument columns appear before a scan.
        let args = Rows {
            name: b.cte(format!(
                "SELECT 0 AS ctx, CAST({scope} AS text) AS scope{}",
                select(&params)
            )),
            shape: q.params.clone(),
        };
        let rows = if let Node::Page(input, spec) = &q.plan {
            let mut rows = b.query(input, "root.input", &args)?;
            rows.name = b.cte(page::grouped::window(
                q, spec, self, &rows.name, &mut slots,
            )?);
            rows
        } else {
            b.query(&q.plan, "root", &args)?
        };
        let result = b.pack(&rows, &Mode::Collect)?;
        let items = format!("COALESCE((SELECT items FROM {result}),{})", self.empty());
        let array = if self == Self::Sqlite {
            format!("json({items})")
        } else {
            items
        };
        let mut answer = self.object(vec![format!("'rows',{array}")])?;
        if !b.errors.is_empty() {
            let errors = std::mem::take(&mut b.errors);
            let first = b.first(errors);
            answer = format!("COALESCE((SELECT err FROM {first}),{answer})");
        }
        let detail = self.object(vec![format!("'workLimit',{}", plan.limit)])?;
        let failure = self.object(vec![format!("'error',{detail}")])?;
        let (bounded_inputs, probes): (Vec<_>, Vec<_>) = b
            .probes
            .into_iter()
            .map(|(path, name)| {
                (
                    path,
                    format!("(SELECT COUNT(*) FROM {name}) > {}", plan.limit),
                )
            })
            .unzip();
        let statement = format!(
            "WITH {} SELECT CASE WHEN {} THEN {failure} ELSE {answer} END",
            b.ctes.join(", "),
            probes.join(" OR ")
        );
        Ok(Stage {
            node: "root".into(),
            location: domain.to_owned(),
            action: Action::Statement(Statement {
                statement,
                parameters: slots.0,
                aggregate: Some(AggregateContract {
                    max_input_rows: plan.limit,
                    bounded_inputs,
                    correlation: b.correlated.then_some(Correlation::ParentOccurrence),
                    accumulator: match self {
                        Self::Postgres => Accumulator::Numeric,
                        Self::Sqlite => Accumulator::SignedLimbs32,
                    },
                    result: ResultEncoding::QueryResult,
                }),
            }),
        })
    }
}
