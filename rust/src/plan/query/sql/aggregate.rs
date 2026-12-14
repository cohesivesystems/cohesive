//! Compile a complete group operation in one statement. The source probe
//! bounds accumulation. First-occurrence order, failure order and HAVING are
//! visible to the caller, so each gets a distinct step in the SQL.
use super::*;
use crate::plan::query::{aggregate::Group, placement::AggregateContract, wire::Measure};

#[derive(Clone, Copy)]
enum Phase {
    Scan,
    Group,
    Result,
}

struct Render<'a> {
    plan: &'a Group<'a>,
    source: Relation<'a>,
    dialect: Dialect,
    slots: Slots,
}

impl Render<'_> {
    fn expression(&mut self, e: &Expr<Path>, phase: Phase) -> String {
        let (sql, kind) = match e {
            Expr::Entity(p) => {
                let i = p[0];
                match phase {
                    Phase::Scan => (self.source.column(i), &self.plan.input.shape.0[i].1),
                    Phase::Group => {
                        let slot = self.plan.projected.as_ref().map_or(i, |p| p[i]);
                        (format!("c{slot}"), &self.plan.input.shape.0[slot].1)
                    }
                    Phase::Result => (format!("m{i}"), &self.plan.result.0[i].1),
                }
            }
            Expr::Command(p) => {
                let (name, k) = &self.plan.params.0[p[0]];
                let marker = self.slots.bind(Parameter::Argument(name.clone()));
                let value = match self.dialect {
                    Dialect::Sqlite => marker,
                    Dialect::Postgres => {
                        let ty = match k {
                            Kind::Integer => "bigint",
                            Kind::Flag => "boolean",
                            _ => "text",
                        };
                        format!("CAST({marker} AS {ty})")
                    }
                };
                (value, k)
            }
            // SQLite resolves TRUE and FALSE as column names when present.
            Expr::Lit(Value::Flag(v)) => {
                return match self.dialect {
                    Dialect::Sqlite => u8::from(*v).to_string(),
                    Dialect::Postgres => v.to_string(),
                };
            }
            Expr::Eq(a, b) | Expr::Le(a, b) | Expr::Both(a, b) => {
                let op = match e {
                    Expr::Eq(..) => "=",
                    Expr::Le(..) => "<=",
                    _ => "AND",
                };
                return format!(
                    "({} {op} {})",
                    self.expression(a, phase),
                    self.expression(b, phase)
                );
            }
            _ => unreachable!("admitted aggregate expressions"),
        };
        if matches!(kind, Kind::Text | Kind::Enum(_)) {
            self.dialect.binary(sql)
        } else {
            sql
        }
    }
}

// Keep reduction separate from narrowing. A NULL here is an internal
// marker for a failed measure. Admitted source cells cannot contain NULL.
#[derive(Default)]
struct Reductions {
    raw: Vec<String>,
    values: Vec<String>,
    errors: Vec<String>,
}

impl Dialect {
    fn total(
        self,
        i: usize,
        value: &str,
        filter: &str,
        measure: &Measure<Path>,
        raw: &mut Vec<String>,
    ) -> String {
        let average = matches!(measure, Measure::AvgFloor(_));
        if average {
            raw.push(format!("COUNT(*){filter} AS n{i}"));
        }
        let n = format!("NULLIF(n{i},0)");
        match self {
            Self::Postgres => {
                raw.push(format!(
                    "COALESCE(SUM(CAST({value} AS numeric)){filter},0) AS s{i}"
                ));
                if average {
                    // Ordinary numeric division may round a value near an
                    // integer before FLOOR. div and mod are exact here.
                    format!(
                        "CAST(div(s{i},{n}) - CASE WHEN mod(s{i},{n}) < 0 THEN 1 ELSE 0 END AS bigint)"
                    )
                } else {
                    format!(
                        "CASE WHEN s{i} BETWEEN -9223372036854775808 AND 9223372036854775807 THEN CAST(s{i} AS bigint) END"
                    )
                }
            }
            Self::Sqlite => {
                // For B = 2^32, x = trunc(x/B)*B + x%B even for MIN_INT.
                // With <= 2^30 inputs, both signed sums and the combined
                // average remainder stay in i64. Never form a wide product
                // before checking the normalized high part.
                const B: u64 = 1 << 32;
                raw.push(format!("COALESCE(SUM({value} / {B}){filter},0) AS h{i}"));
                raw.push(format!("COALESCE(SUM({value} % {B}){filter},0) AS l{i}"));
                if average {
                    let r = format!("((h{i} % {n}) * {B} + l{i})");
                    format!("(h{i} / {n}) * {B} + ({r} / {n}) - ({r} % {n} < 0)")
                } else {
                    let high = format!("(h{i} + l{i} / {B} - (l{i} % {B} < 0))");
                    let low = format!("((l{i} % {B} + {B}) % {B})");
                    format!(
                        "CASE WHEN {high} BETWEEN -2147483648 AND 2147483647 THEN {high} * {B} + {low} END"
                    )
                }
            }
        }
    }

    fn reduce(self, r: &mut Render<'_>, keys: &[String]) -> Admission<Reductions> {
        use Measure::*;
        let mut out = Reductions::default();
        out.raw.push("MIN(pos) AS seq".into());
        out.values.push("seq".into());
        for (i, (name, m)) in r.plan.measures.iter().enumerate() {
            let mut measure = m;
            let mut conditions = vec![];
            while let Filter(pred, inner) = measure {
                conditions.push(r.expression(pred, Phase::Group));
                measure = inner;
            }
            let filter = if conditions.is_empty() {
                String::new()
            } else {
                format!(" FILTER (WHERE {})", conditions.join(" AND "))
            };
            let mut expr = |e| r.expression(e, Phase::Group);
            let sql = match measure {
                Key(p) => keys[p[0]].clone(),
                Count => format!("COUNT(*){filter}"),
                CountDistinct(e) => format!("COUNT(DISTINCT {}){filter}", expr(e)),
                Min(e) | Max(e) => {
                    let op = if matches!(measure, Min(_)) {
                        "MIN"
                    } else {
                        "MAX"
                    };
                    format!("{op}({}){filter}", expr(e))
                }
                Any(e) | All(e) => {
                    let any = matches!(measure, Any(_));
                    let op = match (self, any) {
                        (Self::Postgres, true) => "BOOL_OR",
                        (Self::Postgres, false) => "BOOL_AND",
                        (Self::Sqlite, true) => "MAX",
                        (Self::Sqlite, false) => "MIN",
                    };
                    let empty = if any { "FALSE" } else { "TRUE" };
                    format!("COALESCE({op}({}){filter},{empty})", expr(e))
                }
                Sum(e) | AvgFloor(e) => self.total(i, &expr(e), &filter, measure, &mut out.raw),
                Filter(..) => unreachable!("peeled filters"),
            };
            let value = if matches!(measure, Sum(_) | AvgFloor(_)) {
                sql
            } else {
                out.raw.push(format!("{sql} AS v{i}"));
                format!("v{i}")
            };
            out.values.push(format!("{value} AS m{i}"));
            let failure = match measure {
                Min(_) | Max(_) | AvgFloor(_) => "empty",
                Sum(_) => "overflow",
                _ => continue,
            };
            let detail = self.object(vec![format!("'{failure}', {}", self.label(name)?)])?;
            let error = self.object(vec![format!("'error', {detail}")])?;
            out.errors.push(format!("WHEN m{i} IS NULL THEN {error}"));
        }
        Ok(out)
    }

    pub(in crate::plan::query) fn aggregate(
        self,
        table: &Table,
        plan: &Group<'_>,
    ) -> Admission<Stage> {
        // Include the overflow probe itself in the bound for SQLite limbs.
        const _: () = assert!(QueryPlan::WORK_LIMIT < 1 << 30);
        let limit = table.max_aggregate_rows.unwrap_or(QueryPlan::WORK_LIMIT);
        if !(1..=QueryPlan::WORK_LIMIT).contains(&limit) {
            return Err(reject(
                "aggregateLimit",
                plan.input.node,
                "aggregate limit must be positive and within the runtime work limit",
            ));
        }
        let mut r = Render {
            plan,
            source: Relation {
                source: &plan.input,
                table,
                alias: "s",
            },
            slots: Slots::default(),
            dialect: self,
        };
        let scope = self.equality(
            r.source.column(plan.input.partition),
            r.slots.bind(Parameter::Partition),
        );
        let predicate = r.expression(plan.predicate, Phase::Scan);
        let mut columns = vec![format!("{} AS pos", r.source.ordinal())];
        for &i in &plan.fields {
            columns.push(format!("{} AS c{i}", r.source.column(i)))
        }
        let source = format!(
            "SELECT {} FROM {} WHERE {scope} AND {predicate} LIMIT {}",
            columns.join(", "),
            r.source.table_name(),
            limit + 1
        );
        let keys = plan
            .keys
            .iter()
            .map(|(_, e)| r.expression(e, Phase::Group))
            .collect::<Vec<_>>();
        let group = if keys.is_empty() {
            String::new()
        } else {
            format!(" GROUP BY {}", keys.join(", "))
        };
        let reductions = self.reduce(&mut r, &keys)?;
        let having = plan
            .having
            .map(|e| r.expression(e, Phase::Result))
            .unwrap_or_else(|| "TRUE".into());
        let fields = plan
            .result
            .0
            .iter()
            .enumerate()
            .map(|(i, (name, k))| {
                Ok(format!(
                    "{}, {}",
                    self.label(name)?,
                    self.json_value(format!("m{i}"), k)
                ))
            })
            .collect::<Admission<Vec<_>>>()?;
        let row = self.object(fields)?;
        let (accumulator, rows) = match self {
            Self::Postgres => (
                "numeric",
                format!(
                    "SELECT jsonb_build_object('rows', COALESCE(jsonb_agg({row} ORDER BY seq),'[]'::jsonb)) FROM measured WHERE {having}"
                ),
            ),
            Self::Sqlite => (
                "signedLimbs32",
                format!(
                    "SELECT json_object('rows',json_group_array(json(item))) FROM (SELECT {row} AS item FROM measured WHERE {having} ORDER BY seq)"
                ),
            ),
        };
        let result = if reductions.errors.is_empty() {
            format!("({rows})")
        } else {
            format!(
                "COALESCE((SELECT err FROM (SELECT seq, CASE {} END AS err FROM measured) AS checked WHERE err IS NOT NULL ORDER BY seq LIMIT 1), ({rows}))",
                reductions.errors.join(" ")
            )
        };
        let exhausted = self.object(vec![format!(
            "'error', {}",
            self.object(vec![format!("'workLimit', {limit}")])?
        )])?;
        let statement = format!(
            "WITH scoped AS MATERIALIZED ({source}), \
            reduced AS (SELECT {} FROM scoped{group}), \
            measured AS MATERIALIZED (SELECT {} FROM reduced) \
            SELECT CASE WHEN (SELECT COUNT(*) FROM scoped) > {limit} THEN {exhausted} \
            ELSE {result} END",
            reductions.raw.join(", "),
            reductions.values.join(", ")
        );
        Ok(Stage {
            node: "root",
            location: plan.input.binding.domain.clone(),
            action: Action::Statement {
                statement,
                parameters: r.slots.0,
                aggregate: Some(AggregateContract {
                    max_input_rows: limit,
                    accumulator,
                    result: "queryResult",
                }),
            },
        })
    }
}
