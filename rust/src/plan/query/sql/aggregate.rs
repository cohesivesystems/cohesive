//! Reduce each invocation independently. A left join from the argument
//! relation supplies exactly one empty global group per missing context.
//! Exclude that placeholder from every measure, including COUNT(*).
use super::{
    compose::{Builder, Env, Rows},
    *,
};
use crate::plan::query::wire::Measure;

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
}

// A NULL after narrowing marks a failed measure. Check it before HAVING
// or any enclosing projection can hide the failure.
#[derive(Default)]
struct Reductions {
    raw: Vec<String>,
    values: Vec<String>,
    errors: Vec<String>,
}

impl Builder<'_> {
    pub(super) fn group(
        &mut self,
        rows: &Rows,
        args: &Rows,
        keys: &Columns<Expr<Path>>,
        measures: &Columns<Measure<Path>>,
    ) -> Admission<Rows> {
        use Measure::*;
        let dialect = self.dialect;
        let env = Env::new(dialect, rows, args);
        let keys = keys
            .iter()
            .map(|(_, e)| env.expr(e))
            .collect::<Admission<Vec<_>>>()?;
        let mut out = Reductions::default();
        let mut shape = vec![];
        out.raw.push("a.ctx".into());
        out.raw.push("COALESCE(MIN(x.pos),0) AS pos".into());
        out.values.push("ctx".into());
        out.values.push("pos".into());
        for (i, (name, m)) in measures.iter().enumerate() {
            let mut measure = m;
            let mut conditions = vec!["x.pos IS NOT NULL".to_string()];
            while let Filter(pred, inner) = measure {
                conditions.push(env.expr(pred)?.0);
                measure = inner;
            }
            let filter = format!(" FILTER (WHERE {})", conditions.join(" AND "));
            let expr = |e| env.expr(e).map(|v| v.0);
            let sql = match measure {
                Key(p) => keys[p[0]].0.clone(),
                Count => format!("COUNT(*){filter}"),
                CountDistinct(e) => format!("COUNT(DISTINCT {}){filter}", expr(e)?),
                Min(e) | Max(e) => {
                    let op = if matches!(measure, Min(_)) {
                        "MIN"
                    } else {
                        "MAX"
                    };
                    format!("{op}({}){filter}", expr(e)?)
                }
                Any(e) | All(e) => {
                    let any = matches!(measure, Any(_));
                    let op = match (dialect, any) {
                        (Dialect::Postgres, true) => "BOOL_OR",
                        (Dialect::Postgres, false) => "BOOL_AND",
                        (Dialect::Sqlite, true) => "MAX",
                        (Dialect::Sqlite, false) => "MIN",
                    };
                    let empty = if any { "FALSE" } else { "TRUE" };
                    format!("COALESCE({op}({}){filter},{empty})", expr(e)?)
                }
                Sum(e) | AvgFloor(e) => dialect.total(i, &expr(e)?, &filter, measure, &mut out.raw),
                Filter(..) => unreachable!("peeled filters"),
            };
            let value = if matches!(measure, Sum(_) | AvgFloor(_)) {
                sql
            } else {
                out.raw.push(format!("{sql} AS v{i}"));
                format!("v{i}")
            };
            out.values.push(format!("{value} AS m{i}"));
            let kind = match measure {
                Key(p) => keys[p[0]].1.clone(),
                Any(_) | All(_) => Kind::Flag,
                _ => Kind::Integer,
            };
            shape.push((name.clone(), kind));
            let failure = match measure {
                Min(_) | Max(_) | AvgFloor(_) => "empty",
                Sum(_) => "overflow",
                _ => continue,
            };
            let detail = dialect.object(vec![format!("'{failure}', {}", dialect.label(name)?)])?;
            let error = dialect.object(vec![format!("'error', {detail}")])?;
            out.errors.push(format!("WHEN m{i} IS NULL THEN {error}"));
        }

        let join = if keys.is_empty() { "LEFT JOIN" } else { "JOIN" };
        let by = keys
            .iter()
            .map(|(sql, _)| format!(", {sql}"))
            .collect::<String>();
        let raw = self.cte(format!(
            "SELECT {} FROM {} a {join} {} x ON a.ctx=x.ctx GROUP BY a.ctx{by}",
            out.raw.join(", "),
            args.name,
            rows.name
        ));
        let measured = self.cte(format!("SELECT {} FROM {raw}", out.values.join(", ")));
        if !out.errors.is_empty() {
            self.errors.push(format!(
                "SELECT ctx,pos,err FROM (SELECT ctx,pos,CASE {} END AS err \
                FROM {measured}) e WHERE err IS NOT NULL",
                out.errors.join(" ")
            ));
        }
        let cols = (0..shape.len())
            .map(|i| format!(", m{i} AS c{i}"))
            .collect::<String>();
        let name = self.cte(format!("SELECT ctx,pos{cols} FROM {measured}"));
        Ok(Rows {
            name,
            shape: Shape(shape),
        })
    }
}
