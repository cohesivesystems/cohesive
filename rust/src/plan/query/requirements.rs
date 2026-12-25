//! Inspect the admitted tree, including expression and measure requirements.
//! Paths identify occurrences, even when a definition is reused. Never include
//! literal values, invocation arguments or partition tokens in an explanation.
use super::{
    wire::{Measure, Mode, Path},
    *,
};

use crate::plan::codec::placement::{Decision, Demand, Feature, Requirement};

type Features = BTreeSet<Feature>;

impl Expr<Path> {
    fn features(&self, out: &mut Features) {
        use Expr::*;
        let feature = match self {
            Lit(_) | Case(..) => Feature::Literal,
            Entity(p) | Command(p) if p.len() > 1 => Feature::NestedField,
            Entity(_) => Feature::FirstBinding,
            Command(_) => Feature::SecondBinding,
            ScaleBy(a, _) => {
                a.features(out);
                Feature::CheckedScale
            }
            Eq(a, b) | Le(a, b) | Both(a, b) | Add(a, b) | Sub(a, b) => {
                a.features(out);
                b.features(out);
                match self {
                    Eq(..) => Feature::ScalarEquality,
                    Le(..) => Feature::IntegerOrder,
                    Both(..) => Feature::ShortCircuitAnd,
                    Add(..) => Feature::CheckedAdd,
                    _ => Feature::CheckedSubtract,
                }
            }
            Choose(p, a, b) => {
                p.features(out);
                a.features(out);
                b.features(out);
                Feature::LazyChoice
            }
        };
        out.insert(feature);
    }
}

impl Measure<Path> {
    fn features(&self, out: &mut Features) {
        use Measure::*;
        let (name, arg) = match self {
            Key(_) => (Feature::GroupKey, None),
            Count => (Feature::Count, None),
            CountDistinct(e) => (Feature::CountDistinct, Some(e)),
            Sum(e) => (Feature::ExactSumI64, Some(e)),
            AvgFloor(e) => (Feature::ExactAvgFloorI64, Some(e)),
            Min(e) => (Feature::MinOrError, Some(e)),
            Max(e) => (Feature::MaxOrError, Some(e)),
            Any(e) => (Feature::Any, Some(e)),
            All(e) => (Feature::All, Some(e)),
            Filter(p, m) => {
                m.features(out);
                (Feature::FilteredMeasure, Some(p))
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

    pub(in crate::plan) fn demands(&self) -> Vec<Requirement> {
        let mut nodes = Vec::new();
        self.plan.describe("root", self, &mut nodes);
        nodes
    }
}

impl Prepared {
    fn describe(&self, path: &str, q: &QueryPlan, nodes: &mut Vec<Requirement>) {
        use Node::*;
        let mut demands = Features::new();
        let mut child =
            |label: &str, n: &Prepared| n.describe(&format!("{path}.{label}"), q, nodes);
        let features = |set: Features| set.into_iter().collect();
        let demand = match self {
            Scan(i) => {
                let e = &q.sources[*i].entity;
                Demand::Scan {
                    id: e.id.clone(),
                    revision: e.revision,
                    schema: q.schema(*i),
                    partition: e.fields.0[q.sources[*i].partition].0.clone(),
                }
            }
            SumOver(_, input, _, _, order) => {
                child("input", input);
                Demand::WindowSum {
                    ordered: !order.is_empty(),
                }
            }
            Join(left, right, p, cols, miss) => {
                child("left", left);
                child("right", right);
                p.features(&mut demands);
                for (_, e) in cols.iter().chain(miss.iter().flatten()) {
                    e.features(&mut demands);
                }
                Demand::ProjectedJoin {
                    fallback: miss.is_some(),
                    requires: features(demands),
                }
            }
            Page(input, p) => {
                child("input", input);
                Demand::OrderedPage {
                    limit: p.limit,
                    offset: p.offset,
                    keyset: p.order_by[0].boundary.is_some(),
                }
            }
            Filter(input, p) => {
                child("input", input);
                p.features(&mut demands);
                Demand::Filter {
                    requires: features(demands),
                }
            }
            Project(input, cols) => {
                child("input", input);
                for (_, e) in cols {
                    e.features(&mut demands);
                }
                Demand::Project {
                    requires: features(demands),
                }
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
                    Demand::GlobalAggregate {
                        requires: features(demands),
                    }
                } else {
                    Demand::GroupByFirstOccurrence {
                        requires: features(demands),
                    }
                }
            }
            LeftJoin(_, left, right, p, required, matched) => {
                child("left", left);
                child("right", right);
                p.features(&mut demands);
                for (_, e) in required.iter().chain(matched) {
                    e.features(&mut demands);
                }
                Demand::OrderedLeftJoin {
                    requires: features(demands),
                }
            }
            Bind(_, outer, inner, _, args, mode) => {
                child("outer", outer);
                child("child", inner);
                for (_, e) in args {
                    e.features(&mut demands);
                }
                match mode {
                    Mode::Scalar => Demand::ScalarOrCardinalityError {
                        requires: features(demands),
                    },
                    Mode::Collect => Demand::Collect {
                        requires: features(demands),
                    },
                    Mode::Exists => Demand::Exists {
                        requires: features(demands),
                    },
                }
            }
        };
        nodes.push(Requirement {
            node: path.into(),
            demand,
            decision: Decision::Unavailable,
            stage: None,
        });
    }
}
