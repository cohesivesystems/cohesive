//! Inspect the admitted tree, including expression and measure requirements.
//! Paths identify occurrences, even when a definition is reused. Never include
//! literal values, invocation arguments or partition tokens in an explanation.
use super::{
    wire::{Measure, Mode, Path},
    *,
};

type Features = BTreeSet<&'static str>;

impl Expr<Path> {
    fn features(&self, out: &mut Features) {
        use Expr::*;
        let feature = match self {
            Lit(_) | Case(..) => "literal",
            Entity(p) | Command(p) if p.len() > 1 => "nestedField",
            Entity(_) => "firstBinding",
            Command(_) => "secondBinding",
            Eq(a, b) | Le(a, b) | Both(a, b) | Add(a, b) | Sub(a, b) => {
                a.features(out);
                b.features(out);
                match self {
                    Eq(..) => "scalarEquality",
                    Le(..) => "integerOrder",
                    Both(..) => "shortCircuitAnd",
                    Add(..) => "checkedAdd",
                    _ => "checkedSubtract",
                }
            }
            Choose(p, a, b) => {
                p.features(out);
                a.features(out);
                b.features(out);
                "lazyChoice"
            }
        };
        out.insert(feature);
    }
}

impl Measure<Path> {
    fn features(&self, out: &mut Features) {
        use Measure::*;
        let (name, arg) = match self {
            Key(_) => ("groupKey", None),
            Count => ("count", None),
            CountDistinct(e) => ("countDistinct", Some(e)),
            Sum(e) => ("exactSumI64", Some(e)),
            AvgFloor(e) => ("exactAvgFloorI64", Some(e)),
            Min(e) => ("minOrError", Some(e)),
            Max(e) => ("maxOrError", Some(e)),
            Any(e) => ("any", Some(e)),
            All(e) => ("all", Some(e)),
            Filter(p, m) => {
                m.features(out);
                ("filteredMeasure", Some(p))
            }
        };
        out.insert(name);
        if let Some(e) = arg {
            e.features(out);
        }
    }
}

impl QueryPlan {
    pub(super) fn schema(&self, index: usize) -> String {
        let entity = &self.sources[index].entity;
        let enums: BTreeMap<_, _> = entity
            .fields
            .0
            .iter()
            .filter_map(|(_, k)| match k {
                Kind::Enum(id) => Some((id, &self.enums[id])),
                _ => None,
            })
            .collect();
        super::super::fingerprint(&json!([entity, enums]).to_string())
    }

    pub(super) fn demands(&self) -> Vec<Json> {
        let mut nodes = Vec::new();
        self.plan.describe("root", self, &mut nodes);
        nodes
    }
}

impl Prepared {
    fn describe(&self, path: &str, q: &QueryPlan, nodes: &mut Vec<Json>) {
        use Node::*;
        let mut demands = Features::new();
        let mut child =
            |label: &str, n: &Prepared| n.describe(&format!("{path}.{label}"), q, nodes);
        let op = match self {
            Scan(i) => {
                let e = &q.sources[*i].entity;
                nodes.push(
                    json!({"node":path,"op":"scan","id":e.id,"revision":e.revision,
                    "schema":q.schema(*i),"partition":e.fields.0[q.sources[*i].partition].0}),
                );
                return;
            }
            Filter(input, p) => {
                child("input", input);
                p.features(&mut demands);
                "filter"
            }
            Project(input, cols) => {
                child("input", input);
                for (_, e) in cols {
                    e.features(&mut demands);
                }
                "project"
            }
            Group(input, keys, measures) => {
                child("input", input);
                for (_, e) in keys {
                    e.features(&mut demands);
                }
                for (_, m) in measures {
                    m.features(&mut demands);
                }
                if keys.is_empty() {
                    "globalAggregate"
                } else {
                    "groupByFirstOccurrence"
                }
            }
            LeftJoin(_, left, right, p, required, matched) => {
                child("left", left);
                child("right", right);
                p.features(&mut demands);
                for (_, e) in required.iter().chain(matched) {
                    e.features(&mut demands);
                }
                "orderedLeftJoin"
            }
            Bind(_, outer, inner, _, args, mode) => {
                child("outer", outer);
                child("child", inner);
                for (_, e) in args {
                    e.features(&mut demands);
                }
                match mode {
                    Mode::Scalar => "scalarOrCardinalityError",
                    Mode::Collect => "collect",
                    Mode::Exists => "exists",
                }
            }
        };
        nodes.push(json!({"node":path,"op":op,"requires":demands}));
    }
}
