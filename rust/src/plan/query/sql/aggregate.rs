//! A global reduction must produce a row even for a missing input. Exclude
//! its NULL join witness from every measure, including COUNT(*).
use super::{
    compose::{Builder, Env, Rows, error},
    *,
};
use crate::plan::query::wire::Measure;
use Sql::{Count, Number};
use target::{Op, Scalar, Table as Source};

fn sum(value: Sql, filter: &Sql) -> Sql {
    Sql::Sum(Box::new(value))
        .filtered(filter.clone())
        .coalesce(Number(0))
}

impl Dialect {
    fn total(
        self,
        i: usize,
        value: Sql,
        filter: &Sql,
        average: bool,
        mut raw: Select,
    ) -> (Select, Sql) {
        let count = format!("n{i}");
        if average {
            raw = raw.project(&count, Count.filtered(filter.clone()));
        }
        let n = Sql::NullIf(Box::new(field(&count)), Box::new(Number(0)));
        let result = match self {
            Dialect::Postgres => {
                let name = format!("s{i}");
                raw = raw.project(&name, sum(value.cast(Scalar::Numeric), filter));
                let s = field(&name);
                if average {
                    // Ordinary NUMERIC division can round just before FLOOR.
                    // Correct the exact truncating quotient for negative remainders.
                    let div = Sql::NumericDiv(Box::new(s.clone()), Box::new(n.clone()));
                    let rem = Sql::NumericMod(Box::new(s), Box::new(n));
                    let correction = Sql::Case(
                        vec![(rem.binary(Op::Lt, Number(0)), Number(1))],
                        Some(Box::new(Number(0))),
                    );
                    div.binary(Op::Sub, correction).cast(Scalar::BigInt)
                } else {
                    let fits = Sql::Between(
                        Box::new(s.clone()),
                        Box::new(Number(i64::MIN)),
                        Box::new(Number(i64::MAX)),
                    );
                    Sql::When(Box::new(fits), Box::new(s.cast(Scalar::BigInt)))
                }
            }
            Dialect::Sqlite => {
                // With <= 2^30 inputs both limb sums fit i64. Check the high
                // limb before multiplication to avoid SQLite's REAL promotion.
                const BASE: i64 = 1 << 32;
                let high = format!("h{i}");
                let low = format!("l{i}");
                raw = raw
                    .project(
                        &high,
                        sum(value.clone().binary(Op::Div, Number(BASE)), filter),
                    )
                    .project(&low, sum(value.binary(Op::Rem, Number(BASE)), filter));
                let h = field(&high);
                let l = field(&low);
                if average {
                    let r = h
                        .clone()
                        .binary(Op::Rem, n.clone())
                        .binary(Op::Mul, Number(BASE))
                        .binary(Op::Add, l);
                    h.binary(Op::Div, n.clone())
                        .binary(Op::Mul, Number(BASE))
                        .binary(Op::Add, r.clone().binary(Op::Div, n.clone()))
                        .binary(Op::Sub, r.binary(Op::Rem, n).binary(Op::Lt, Number(0)))
                } else {
                    let rem = l.clone().binary(Op::Rem, Number(BASE));
                    let high = h
                        .binary(Op::Add, l.binary(Op::Div, Number(BASE)))
                        .binary(Op::Sub, rem.clone().binary(Op::Lt, Number(0)));
                    let low = rem
                        .binary(Op::Add, Number(BASE))
                        .binary(Op::Rem, Number(BASE));
                    let fits = Sql::Between(
                        Box::new(high.clone()),
                        Box::new(Number(i32::MIN.into())),
                        Box::new(Number(i32::MAX.into())),
                    );
                    Sql::When(
                        Box::new(fits),
                        Box::new(high.binary(Op::Mul, Number(BASE)).binary(Op::Add, low)),
                    )
                }
            }
        };
        (raw, result)
    }
}

impl Builder<'_> {
    pub(super) fn group(
        &mut self,
        rows: &Rows,
        args: &Rows,
        keys: &Columns<Expr<Path>>,
        measures: &Columns<Measure<Path>>,
    ) -> Rows {
        use Measure::*;
        let env = Env::new(rows, args);
        let keys = keys.iter().map(|(_, e)| env.expr(e)).collect::<Vec<_>>();
        let mut raw = Select::from(Source::new(&args.name).alias("a"))
            .column(col("a", "ctx"))
            .project(
                "pos",
                Sql::Min(Box::new(col("x", "pos"))).coalesce(Number(0)),
            )
            .group_by(col("a", "ctx"));
        let source = Source::new(&rows.name).alias("x");
        let on = col("a", "ctx").eq(col("x", "ctx"));
        raw = if keys.is_empty() {
            raw.left_join(source, on)
        } else {
            raw.join(source, on)
        };
        for (key, _) in &keys {
            raw = raw.group_by(key.clone());
        }
        let mut values = Vec::new();
        let mut errors = Vec::new();
        let mut shape = vec![];
        for (i, (name, m)) in measures.iter().enumerate() {
            let mut measure = m;
            let mut filter = col("x", "pos").present();
            while let Filter(p, inner) = measure {
                filter = filter.and(env.expr(p).0);
                measure = inner;
            }
            let expr = |e| env.expr(e).0;
            let value = match measure {
                Sum(e) | AvgFloor(e) => {
                    let (next, value) = self.dialect.total(
                        i,
                        expr(e),
                        &filter,
                        matches!(measure, AvgFloor(_)),
                        raw,
                    );
                    raw = next;
                    value
                }
                _ => {
                    let aggregate = match measure {
                        Key(p) => keys[p[0]].0.clone(),
                        Count => Sql::Count.filtered(filter),
                        CountDistinct(e) => Sql::CountDistinct(Box::new(expr(e))).filtered(filter),
                        Min(e) => Sql::Min(Box::new(expr(e))).filtered(filter),
                        Max(e) => Sql::Max(Box::new(expr(e))).filtered(filter),
                        Any(e) => Sql::BoolOr(Box::new(expr(e)))
                            .filtered(filter)
                            .coalesce(Sql::Flag(false)),
                        All(e) => Sql::BoolAnd(Box::new(expr(e)))
                            .filtered(filter)
                            .coalesce(Sql::Flag(true)),
                        _ => unreachable!("peeled filters and checked totals"),
                    };
                    let alias = format!("v{i}");
                    raw = raw.project(&alias, aggregate);
                    field(&alias)
                }
            };
            let label = format!("m{i}");
            values.push((label.clone(), value));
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
            errors.push((
                Sql::IsNull(Box::new(field(&label))),
                error(failure, Sql::Text(name.clone())),
            ));
        }
        let base = |source: &str| {
            Select::from(Source::new(source))
                .column(field("ctx"))
                .column(field("pos"))
        };
        let raw = self.cte(raw);
        let mut measured = base(&raw);
        for (label, value) in values {
            measured = measured.project(&label, value);
        }
        let measured = self.cte(measured);
        // Check NULL before an outer filter can hide a failed measure.
        if !errors.is_empty() {
            let check = base(&measured).project("err", Sql::Case(errors, None));
            self.errors.push(
                Select::derived(vec![check], "e")
                    .column(field("ctx"))
                    .column(field("pos"))
                    .column(field("err"))
                    .filter(field("err").present()),
            );
        }
        let mut query = base(&measured);
        for i in 0..shape.len() {
            query = query.project(&format!("c{i}"), field(&format!("m{i}")));
        }
        Rows {
            name: self.cte(query),
            shape: Shape(shape),
        }
    }
}
