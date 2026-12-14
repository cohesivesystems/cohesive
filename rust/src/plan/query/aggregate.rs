//! A closed aggregate over one indexed input. A direct projection changes
//! slot numbers, but neither duplicates nor drops occurrences. Keep all keys,
//! including keys absent from the output, and validate every filter dependency.
use super::{
    access::{Input, equality},
    adapter::Binding,
    placement::{Admission, reject},
    wire::{Columns, Measure, Path},
    *,
};

pub(super) struct Group<'a> {
    pub input: Input<'a>,
    pub params: &'a Shape,
    pub result: &'a Shape,
    pub predicate: &'a Expr<Path>,
    pub projected: Option<Vec<usize>>,
    pub fields: BTreeSet<usize>,
    pub keys: &'a Columns<Expr<Path>>,
    pub measures: &'a Columns<Measure<Path>>,
    pub having: Option<&'a Expr<Path>>,
}

// A lookup constraint must hold for every selected row. Only conjunction
// exposes its children as mandatory predicates.
fn candidates(expr: &Expr<Path>, out: &mut Vec<usize>) {
    if let Expr::Both(a, b) = expr {
        candidates(a, out);
        candidates(b, out)
    } else if let Ok((slot, _)) = equality(expr, "root") {
        out.push(slot)
    }
}

fn demand(expr: &Expr<Path>, node: &'static str, visit: &mut impl FnMut(usize)) -> Admission<()> {
    match expr {
        Expr::Entity(p) => visit(p[0]),
        Expr::Command(_) | Expr::Lit(Value::Flag(_)) => {}
        Expr::Both(a, b) | Expr::Eq(a, b) | Expr::Le(a, b) => {
            demand(a, node, visit)?;
            demand(b, node, visit)?;
        }
        _ => {
            return Err(reject(
                "aggregateExpression",
                node,
                "aggregate predicates require direct fields, parameters, flags, equality, integer order or conjunction",
            ));
        }
    }
    Ok(())
}

fn direct(expr: &Expr<Path>, node: &'static str) -> Admission<usize> {
    if let Expr::Entity(p) = expr {
        Ok(p[0])
    } else {
        Err(reject(
            "aggregateSelector",
            node,
            "expected a direct scalar field",
        ))
    }
}

impl<'a> Group<'a> {
    pub fn resolve(
        q: &'a QueryPlan,
        bindings: &BTreeMap<&str, &'a Binding>,
    ) -> Admission<Option<Self>> {
        use Node::{Filter, Group, Project};
        let (tree, having) = match &q.plan {
            Filter(n, p) if matches!(**n, Group(..)) => (&**n, Some(p)),
            n => (n, None),
        };
        let Group(input, keys, measures) = tree else {
            return Ok(None);
        };
        let node = if having.is_some() {
            "root.input"
        } else {
            "root"
        };
        let (driver, projected) = match &**input {
            Project(n, cols) => (
                &**n,
                Some(
                    cols.iter()
                        .map(|(_, e)| direct(e, node))
                        .collect::<Admission<Vec<_>>>()?,
                ),
            ),
            n => (n, None),
        };
        let (filter_node, scan_node) = match (having.is_some(), projected.is_some()) {
            (false, false) => ("root.input", "root.input.input"),
            (true, true) => ("root.input.input.input", "root.input.input.input.input"),
            _ => ("root.input.input", "root.input.input.input"),
        };
        let Filter(scan, predicate) = driver else {
            return Err(reject(
                "aggregateInput",
                filter_node,
                "aggregate pushdown requires a direct indexed filter on one scan",
            ));
        };
        let mut choices = vec![];
        candidates(predicate, &mut choices);
        let mut selected = Err(reject(
            "aggregateScope",
            filter_node,
            "requires a mandatory indexed text field = parameter",
        ));
        for key in choices {
            let candidate = Input::resolve(q, bindings, scan, key, scan_node);
            if let Ok(i) = &candidate
                && i.indexed()
            {
                selected = candidate;
                break;
            }
            if selected.is_err() {
                selected = candidate;
            }
        }
        let input = selected?;
        let mut fields = BTreeSet::new();
        demand(predicate, filter_node, &mut |i| {
            fields.insert(i);
        })?;
        let mut observe = |i: usize| {
            fields.insert(projected.as_ref().map_or(i, |p| p[i]));
        };
        for (_, e) in keys {
            observe(direct(e, node)?)
        }
        for (_, m) in measures {
            use Measure::*;
            let mut measure = m;
            while let Measure::Filter(p, inner) = measure {
                demand(p, node, &mut observe)?;
                measure = inner;
            }
            match measure {
                Key(_) | Count => (),
                CountDistinct(e) | Sum(e) | Min(e) | Max(e) | AvgFloor(e) => {
                    observe(direct(e, node)?)
                }
                Any(e) | All(e) => demand(e, node, &mut observe)?,
                Measure::Filter(..) => unreachable!("peeled measure filters"),
            }
        }
        if let Some(p) = having {
            demand(p, "root", &mut |_| {})?
        }
        input.validate(q, &fields)?;
        Ok(Some(Self {
            input,
            params: &q.params,
            result: &q.result,
            predicate,
            projected,
            fields,
            keys,
            measures,
            having,
        }))
    }
}
