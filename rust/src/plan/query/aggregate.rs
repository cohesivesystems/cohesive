//! Validate the whole aggregate tree before selecting a dialect. Every scan
//! is scoped independently, including repeated occurrences of one entity.
//! One unavailable input rejects the statement. Mixed joins use a separate
//! transfer contract and cannot supply partial aggregate results.
use super::{
    access::{Input, equality},
    adapter::Binding,
    placement::{Admission, RejectionCode, Stage, reject},
    wire::{Measure, Path},
    *,
};

type Fields = BTreeSet<usize>;

pub(super) struct Scan<'a> {
    pub input: Input<'a>,
    pub fields: Fields,
}

pub(super) struct Plan<'a> {
    pub scans: BTreeMap<String, Scan<'a>>,
    pub limit: usize,
    pub params: Fields,
}

fn grouped(n: &Prepared) -> bool {
    match n {
        Node::Join(..) | Node::SumOver(..) | Node::Group(..) => true,
        Node::Page(x, _) | Node::Filter(x, _) | Node::Project(x, _) => grouped(x),
        Node::LeftJoin(_, x, y, ..) | Node::Bind(_, x, y, ..) => grouped(x) || grouped(y),
        Node::Scan(_) => false,
    }
}

// A lookup constraint must hold for every selected row.
fn candidates(expr: &Expr<Path>, out: &mut Vec<usize>) {
    if let Expr::Both(a, b) = expr {
        candidates(a, out);
        candidates(b, out)
    } else if let Ok((slot, _)) = equality(expr, "root") {
        out.push(slot)
    }
}

fn demand(expr: &Expr<Path>, node: &str, x: &mut Fields, y: &mut Fields) -> Admission<()> {
    match expr {
        Expr::Entity(p) => {
            x.insert(p[0]);
        }
        Expr::Command(p) => {
            y.insert(p[0]);
        }
        Expr::Lit(Value::Flag(_)) => {}
        Expr::Both(a, b) | Expr::Eq(a, b) | Expr::Le(a, b) => {
            demand(a, node, x, y)?;
            demand(b, node, x, y)?;
        }
        _ => {
            return Err(reject(
                RejectionCode::AggregateExpression,
                node,
                "expected fields, parameters, flags, equality, integer order or conjunction",
            ));
        }
    }
    Ok(())
}

struct Resolve<'a> {
    q: &'a QueryPlan,
    bindings: &'a BTreeMap<String, Binding>,
    plan: Plan<'a>,
}

impl<'a> Plan<'a> {
    pub fn resolve(
        q: &'a QueryPlan,
        bindings: &'a BTreeMap<String, Binding>,
    ) -> Admission<Option<Self>> {
        if !grouped(&q.plan) {
            return Ok(None);
        }
        // Include the one excess probe row in the SQLite arithmetic proof.
        const _: () = assert!(QueryPlan::WORK_LIMIT < 1 << 30);
        let mut check = Resolve {
            q,
            bindings,
            plan: Self {
                scans: BTreeMap::new(),
                limit: QueryPlan::WORK_LIMIT,
                params: Fields::new(),
            },
        };
        let mut params = Fields::new();
        check.visit(
            &q.plan,
            "root",
            (0..q.result.0.len()).collect(),
            &mut params,
        )?;
        check.plan.params = params;
        Ok(Some(check.plan))
    }

    pub fn compile(&self, q: &QueryPlan) -> Admission<(sql::Dialect, Stage)> {
        let first = self.scans.values().next().expect("a query has a scan");
        let binding = first.input.binding;
        let (dialect, _) = binding.adapter.native().expect("validated SQL profile");
        Ok((dialect, dialect.aggregate(q, self, &binding.domain)?))
    }
}

impl Resolve<'_> {
    fn scan(
        &mut self,
        n: &Prepared,
        path: &str,
        mut fields: Fields,
        keys: Vec<usize>,
    ) -> Admission<()> {
        let mut selected = Err(reject(
            RejectionCode::AggregateScope,
            path,
            "requires a mandatory indexed text field = parameter",
        ));
        for key in keys {
            let candidate = Input::resolve(self.q, self.bindings, n, key, path);
            if let Ok(i) = &candidate
                && i.indexed()
                && i.key != i.partition
            {
                selected = candidate;
                break;
            }
            if selected.is_err() {
                selected = candidate;
            }
        }
        let input = selected?;
        fields.insert(input.key);
        // A terminal page also reports missing scoped indexes. Defer that
        // check until all source mappings and the grouped order are known.
        if matches!(self.q.plan, Node::Page(..)) {
            input.validate_mapping(self.q, &fields)?;
        } else {
            input.validate(self.q, &fields)?;
        }
        let binding = input.binding;
        let (_, table) = binding.adapter.native().ok_or_else(|| {
            reject(
                RejectionCode::AggregateUnavailable,
                path,
                "a key reader cannot aggregate a complete scoped input",
            )
        })?;
        if let Some(first) = self.plan.scans.values().next() {
            let other = first.input.binding;
            if binding.domain != other.domain || !binding.adapter.can_join(&other.adapter) {
                return Err(reject(
                    RejectionCode::AggregateAffinity,
                    path,
                    "aggregate requires one execution domain and native adapter profile",
                ));
            }
        }
        let limit = table.max_aggregate_rows.unwrap_or(QueryPlan::WORK_LIMIT);
        if !(1..=QueryPlan::WORK_LIMIT).contains(&limit) {
            return Err(reject(
                RejectionCode::AggregateLimit,
                path,
                "aggregate limit must be positive and within the runtime work limit",
            ));
        }
        self.plan.limit = self.plan.limit.min(limit);
        self.plan
            .scans
            .insert(path.to_owned(), Scan { input, fields });
        Ok(())
    }

    fn visit(
        &mut self,
        n: &Prepared,
        path: &str,
        mut fields: Fields,
        params: &mut Fields,
    ) -> Admission<()> {
        use Node::*;
        let mut read = |e, slots: &mut Fields| demand(e, path, slots, params);
        let input = format!("{path}.input");
        match n {
            Page(x, _) if path == "root" => self.visit(x, &input, fields, params),
            Join(..) | SumOver(..) => Err(reject(
                RejectionCode::AggregateExpression,
                path,
                "requires a window-capable relational binding",
            )),
            Page(..) => Err(placement::unsupported_page(path)),
            Scan(_) => Err(reject(
                RejectionCode::AggregateScope,
                path,
                "aggregate requires an indexed, scoped input",
            )),
            Filter(x, p) => {
                read(p, &mut fields)?;
                if matches!(**x, Scan(_)) {
                    let mut keys = vec![];
                    candidates(p, &mut keys);
                    self.scan(x, &input, fields, keys)
                } else {
                    self.visit(x, &input, fields, params)
                }
            }
            Project(x, cols) => {
                let mut slots = Fields::new();
                for (_, e) in cols {
                    read(e, &mut slots)?;
                }
                self.visit(x, &input, slots, params)
            }
            Group(x, keys, measures) => {
                let mut slots = Fields::new();
                for (_, e) in keys {
                    if !matches!(e, Expr::Entity(_)) {
                        return Err(reject(
                            RejectionCode::AggregateSelector,
                            path,
                            "grouping requires direct fields",
                        ));
                    }
                    read(e, &mut slots)?;
                }
                for (_, m) in measures {
                    use Measure::*;
                    let mut measure = m;
                    while let Measure::Filter(p, inner) = measure {
                        read(p, &mut slots)?;
                        measure = inner;
                    }
                    match measure {
                        Key(_) | Count => (),
                        CountDistinct(e) | Sum(e) | Min(e) | Max(e) | AvgFloor(e) | Any(e)
                        | All(e) => read(e, &mut slots)?,
                        Measure::Filter(..) => unreachable!(),
                    }
                }
                self.visit(x, &input, slots, params)
            }
            LeftJoin(_, left, right, p, required, matched) => {
                let (_, key) = equality(p, path)?;
                let (mut l, mut r) = (Fields::new(), Fields::new());
                demand(p, path, &mut l, &mut r)?;
                for (_, e) in required.iter().chain(matched) {
                    demand(e, path, &mut l, &mut r)?;
                }
                self.visit(left, &format!("{path}.left"), l, params)?;
                let at = format!("{path}.right");
                if matches!(**right, Scan(_)) {
                    self.scan(right, &at, r, vec![key])
                } else {
                    self.visit(right, &at, r, params)
                }
            }
            Bind(_, outer, child, _, args, _) => {
                // The new child occupies slot zero. Keep inherited slots at
                // their original positions when asking the parent for fields.
                let mut slots = fields
                    .into_iter()
                    .filter_map(|i| i.checked_sub(1))
                    .collect();
                for (_, e) in args {
                    read(e, &mut slots)?;
                }
                let at = format!("{path}.outer");
                if let Scan(i) = **outer {
                    self.scan(outer, &at, slots, vec![self.q.sources[i].partition])?;
                } else {
                    self.visit(outer, &at, slots, params)?;
                }
                if !grouped(child) {
                    return Err(reject(
                        RejectionCode::Correlation,
                        path,
                        "correlated child requires an aggregate",
                    ));
                }
                // A raw binding carries every parent field. Require an explicit
                // projection before returning it as a nested child record.
                let mut output = child.as_ref();
                while let Filter(inner, _) = output {
                    output = inner;
                }
                if matches!(output, Bind(..)) {
                    return Err(reject(
                        RejectionCode::ChildProjection,
                        path,
                        "project nested binding fields before returning them",
                    ));
                }
                self.visit(
                    child,
                    &format!("{path}.child"),
                    Fields::new(),
                    &mut Fields::new(),
                )
            }
        }
    }
}
