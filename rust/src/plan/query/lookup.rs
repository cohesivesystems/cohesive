//! Necessary equalities for acquiring an ordered subset of each source.
//! Keep every logical operator in the evaluator. In particular, do not move
//! a predicate across arithmetic that could fail on a discarded row.
use super::{Expr, Kind, Node, Prepared, QueryPlan, Row, Value, access::equality};

/// A source can only contribute rows matching this top-level text argument.
pub(crate) struct TextLookup {
    /// None denotes the source's identity, available as a physical key.
    pub field: Option<String>,
    parameter: usize,
}

impl TextLookup {
    pub(crate) fn page_key(args: &Row) -> Option<&str> {
        Self {
            field: None,
            parameter: 0,
        }
        .argument(args)
    }

    pub fn argument<'a>(&self, args: &'a Row) -> Option<&'a str> {
        match args.get(self.parameter)? {
            Value::Text(text) => Some(text),
            _ => None,
        }
    }
}

impl QueryPlan {
    /// Recover the exact entity and declaration behind a prepared predicate.
    pub(crate) fn secondary_lookup(
        &self,
        slot: usize,
        field: &str,
    ) -> Option<(super::Target, crate::plan::infra::IndexUse)> {
        let entity = &self.sources.get(slot)?.entity;
        entity.supports_secondary_index(field).then(|| {
            (
                super::Target {
                    id: entity.id.clone(),
                    revision: entity.revision,
                },
                crate::plan::infra::IndexUse {
                    query: self.target.clone(),
                    source: self.source.clone(),
                },
            )
        })
    }

    /// Require exactly one independently constrained scan per source. A shared
    /// source could otherwise be narrowed for one use and lose rows for another.
    pub(crate) fn text_lookups(&self) -> Option<Vec<TextLookup>> {
        let mut slots = (0..self.sources.len()).map(|_| None).collect::<Vec<_>>();
        let parameters = (0..self.params.0.len()).collect::<Vec<_>>();
        collect(&self.plan, &parameters, &mut slots)?;
        self.sources
            .iter()
            .zip(slots)
            .map(|(source, slot)| {
                let (column, parameter) = slot?;
                let entity = &source.entity;
                let (name, kind) = &entity.fields.0[column];
                (*kind == Kind::Text).then(|| TextLookup {
                    field: (*name != entity.identity).then(|| name.clone()),
                    parameter,
                })
            })
            .collect()
    }
}

// The equality must be the first operation on a scan. Higher filters run
// unchanged, even if they look more selective.
fn scan(
    node: &Prepared,
    parameters: &[usize],
    slots: &mut [Option<(usize, usize)>],
) -> Option<(usize, usize)> {
    let Node::Filter(input, predicate) = node else {
        return None;
    };
    let Node::Scan(source) = **input else {
        return None;
    };
    let (column, parameter) = equality(predicate, "scan").ok()?;
    let constraint = (column, parameters[parameter]);
    if slots[source].replace(constraint).is_some() {
        return None;
    }
    Some(constraint)
}

fn collect(
    node: &Prepared,
    parameters: &[usize],
    slots: &mut [Option<(usize, usize)>],
) -> Option<()> {
    match node {
        Node::Bind(_, outer, inner, _, bindings, _) => {
            let (column, parameter) = scan(outer, parameters, slots)?;
            // Each surviving outer row agrees with the original argument
            // on precisely this field. Child slots are local to its binding.
            let child = bindings
                .iter()
                .map(|(_, expr)| match expr {
                    Expr::Entity(path) if path.as_slice() == [column] => Some(parameter),
                    Expr::Command(path) if path.len() == 1 => Some(parameters[path[0]]),
                    _ => None,
                })
                .collect::<Option<Vec<_>>>()?;
            collect(inner, &child, slots)
        }
        Node::Filter(input, _) if matches!(**input, Node::Scan(_)) => {
            scan(node, parameters, slots).map(|_| ())
        }
        Node::Page(input, _)
        | Node::Project(input, _)
        | Node::Group(input, ..)
        | Node::Filter(input, _) => collect(input, parameters, slots),
        Node::Scan(_) | Node::LeftJoin(..) => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::Shape;
    use crate::plan::query::wire::Mode;
    use serde_json::json;

    #[test]
    fn filtered_inputs_preserve_lean_aggregate() {
        let mut fixture: serde_json::Value =
            serde_json::from_str(include_str!("../query_vectors.json")).unwrap();
        let case = &mut fixture["queries"]["stats"];
        // The Lean fixture shares a larger catalog with the join examples.
        // Only this one source is scanned by stats.
        case["model"]["entities"]
            .as_array_mut()
            .unwrap()
            .retain(|e| e["id"] == "example/reservation");
        let query = QueryPlan::prepare(
            serde_json::from_value(case["model"].clone()).unwrap(),
            "test".into(),
        )
        .unwrap();
        let [lookup] = &query.text_lookups().unwrap()[..] else {
            panic!("expected one lookup")
        };
        assert_eq!(lookup.field.as_deref(), Some("orderId"));
        let expected = case["rows"].clone();
        let request = &mut fixture["request"];
        request["rows"]
            .as_object_mut()
            .unwrap()
            .retain(|k, _| k == "example/reservation");
        let (args, mut tables) = query
            .snapshot("west", &serde_json::to_vec(request).unwrap())
            .unwrap();
        let arg = lookup.argument(&args).unwrap();
        let before = tables[0].len();
        tables[0].retain(|row| row[2] == Value::Text(arg.into()));
        assert!(tables[0].len() < before);
        let actual = query.normalized_rows(query.evaluate_rows(&args, &tables).unwrap());
        assert_eq!(json!(actual), expected);
    }

    fn filtered(source: usize, parameter: usize) -> Box<Prepared> {
        Box::new(Node::Filter(
            Box::new(Node::Scan(source)),
            Expr::Eq(
                Box::new(Expr::Command(vec![parameter])),
                Box::new(Expr::Entity(vec![2])),
            ),
        ))
    }

    #[test]
    fn correlation_follows_the_proven_field_and_parameter_slot() {
        let bind = |source, field| {
            Node::Bind(
                "rows".into(),
                filtered(1, 1),
                filtered(source, 0),
                Shape(vec![("key".into(), Kind::Text)]),
                vec![("key".into(), Expr::Entity(vec![field]))],
                Mode::Collect,
            )
        };
        let mut slots = [None; 2];
        collect(&bind(0, 2), &[0, 1], &mut slots).unwrap();
        assert_eq!(slots, [Some((2, 1)), Some((2, 1))]);
        // Same field type but a different value, or reuse of a table.
        assert!(collect(&bind(0, 1), &[0, 1], &mut [None; 2]).is_none());
        assert!(collect(&bind(1, 2), &[0, 1], &mut [None; 2]).is_none());
    }

    #[test]
    fn never_skip_a_fallible_projection_before_the_filter() {
        let mut plan = filtered(0, 0);
        let Node::Filter(input, _) = &mut *plan else {
            unreachable!()
        };
        **input = Node::Project(Box::new(Node::Scan(0)), vec![]);
        assert!(collect(&plan, &[0], &mut [None]).is_none());
    }
}
