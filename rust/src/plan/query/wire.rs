//! Check a logical tree once. The generic parameters change from path segments
//! and source targets on the wire to dense row paths and table indices.
use super::super::expressions::Field;
use super::*;
pub(super) use crate::plan::codec::{Measure, Mode, Node};

pub(super) use super::super::navigation::Path;
pub(super) type Columns<T> = Vec<(String, T)>;

/// Evaluation, placement and SQL generation consume the same bound tree.
pub(super) type Prepared = Node<Path, usize>;
type Names = Vec<String>;

fn columns<A, B>(
    items: Columns<A>,
    mut bind: impl FnMut(A) -> Check<(B, Kind)>,
) -> Check<(Columns<B>, Shape)> {
    let mut layout = Shape(Vec::with_capacity(items.len()));
    let mut ready = Vec::with_capacity(items.len());
    for (name, item) in items {
        if name.is_empty() || layout.0.iter().any(|(n, _)| *n == name) {
            return Err(format!("empty or duplicate column '{name}'"));
        }
        let (v, k) = bind(item).map_err(|e| format!("{name}: {e}"))?;
        layout.0.push((name.clone(), k));
        ready.push((name, v));
    }
    Ok((ready, layout))
}

fn prepend(name: &str, kind: Kind, mut tail: Shape) -> Check<Shape> {
    if name.is_empty() || tail.0.iter().any(|(n, _)| n == name) {
        return Err(format!("invalid or shadowed binding '{name}'"));
    }
    tail.0.insert(0, (name.into(), kind));
    Ok(tail)
}

impl Measure<Names> {
    fn prepare(self, b: &Bindings<'_>, keys: &Shape) -> Check<(Measure<Path>, Kind)> {
        use Kind::{Flag, Integer};
        use Measure::*;
        Ok(match self {
            Key(path) => {
                let (p, k) = path.resolve(keys)?;
                (Key(p), k)
            }
            Count => (Count, Integer),
            CountDistinct(e) => {
                let (v, k) = b.bind(e)?;
                k.scalar()?;
                (CountDistinct(v), Integer)
            }
            Sum(e) => (Sum(b.checked(e, Integer)?), Integer),
            Min(e) => (Min(b.checked(e, Integer)?), Integer),
            Max(e) => (Max(b.checked(e, Integer)?), Integer),
            AvgFloor(e) => (AvgFloor(b.checked(e, Integer)?), Integer),
            Any(e) => (Any(b.checked(e, Flag)?), Flag),
            All(e) => (All(b.checked(e, Flag)?), Flag),
            Filter(p, m) => {
                let (inner, k) = m.prepare(b, keys)?;
                (Filter(b.checked(p, Flag)?, Box::new(inner)), k)
            }
        })
    }
}

impl Node<Names, Target> {
    pub(super) fn prepare(
        self,
        sources: &[Source],
        enums: &Catalog,
        params: &Shape,
    ) -> Check<(Prepared, Shape)> {
        use Node::*;
        let prepare = |input: Box<Self>| input.prepare(sources, enums, params);
        let bind = |state, command| Bindings {
            state,
            command,
            enums,
            arithmetic: true,
        };
        Ok(match self {
            Scan(t) => {
                let slot = sources
                    .iter()
                    .position(|s| s.entity.id == t.id && s.entity.revision == t.revision)
                    .ok_or_else(|| format!("unresolved source '{}@{}'", t.id, t.revision))?;
                (Scan(slot), sources[slot].entity.fields.clone())
            }
            Join(left, right, test, matched, fallback) => {
                let (left, l) = prepare(left)?;
                let (right, r) = prepare(right)?;
                let both = bind(&l, &r);
                let test = both.checked(test, Kind::Flag)?;
                let (cols, out) = columns(matched, |e| both.bind(e))?;
                let fallback = if let Some(fields) = fallback {
                    let empty = Shape(vec![]);
                    let (cols, s) = columns(fields, |e| bind(&l, &empty).bind(e))?;
                    if s != out {
                        return Err("join fallback must match the projection".into());
                    }
                    Some(cols)
                } else {
                    None
                };
                (
                    Join(Box::new(left), Box::new(right), test, cols, fallback),
                    out,
                )
            }
            SumOver(name, input, field, parts, order) => {
                use crate::plan::codec::{Direction, PageColumn};
                let (x, s) = prepare(input)?;
                let (field, Kind::Integer) = field.resolve(&s)? else {
                    return Err("expected integer window operand".into());
                };
                let mut seen = BTreeSet::new();
                let mut key = |k: PageColumn<Names>| {
                    let (field, kind) = k.field.resolve(&s)?;
                    if k.boundary.is_some()
                        || !matches!(kind, Kind::Integer | Kind::Text)
                        || !seen.insert(field.clone())
                    {
                        return Err("invalid or repeated window key".to_string());
                    }
                    Ok(PageColumn {
                        field,
                        direction: k.direction,
                        boundary: None,
                    })
                };
                if parts.iter().any(|k| k.direction != Direction::Asc) {
                    return Err("unexpected partition direction".into());
                }
                let parts = parts.into_iter().map(&mut key).collect::<Check<_>>()?;
                let order = order.into_iter().map(key).collect::<Check<_>>()?;
                let out = prepend(&name, Kind::Integer, s)?;
                (SumOver(name, Box::new(x), field, parts, order), out)
            }
            Page(input, spec) => {
                let (x, s) = prepare(input)?;
                (Page(Box::new(x), spec.prepare(&s, params)?), s)
            }
            Filter(input, p) => {
                let (x, s) = prepare(input)?;
                let test = bind(&s, params).checked(p, Kind::Flag)?;
                (Filter(Box::new(x), test), s)
            }
            Project(input, cols) => {
                let (x, s) = prepare(input)?;
                let (cols, out) = columns(cols, |e| bind(&s, params).bind(e))?;
                (Project(Box::new(x), cols), out)
            }
            LeftJoin(name, left, right, p, required, matched) => {
                let (x, l) = prepare(left)?;
                let (y, r) = prepare(right)?;
                let both = bind(&l, &r);
                let test = both.checked(p, Kind::Flag)?;
                let empty = Shape(vec![]);
                let (required, fields) = columns(required, |e| bind(&l, &empty).bind(e))?;
                let (matched, item) = columns(matched, |e| both.bind(e))?;
                let out = prepend(&name, Kind::Optional(Box::new(item)), fields)?;
                (
                    LeftJoin(name, Box::new(x), Box::new(y), test, required, matched),
                    out,
                )
            }
            Group(input, keys, measures) => {
                let (x, s) = prepare(input)?;
                let b = bind(&s, params);
                let (keys, layout) = columns(keys, |e| {
                    let (v, k) = b.bind(e)?;
                    k.scalar()?;
                    Ok((v, k))
                })?;
                let (measures, out) = columns(measures, |m| m.prepare(&b, &layout))?;
                (Group(Box::new(x), keys, measures), out)
            }
            Bind(name, outer, child, inputs, args, mode) => {
                let (x, s) = prepare(outer)?;
                inputs.validate(enums, false)?;
                let (args, layout) = columns(args, |e| bind(&s, params).bind(e))?;
                if inputs != layout {
                    return Err(format!("{name}: argument contract mismatch"));
                }
                let (child, result) = child.prepare(sources, enums, &inputs)?;
                let kind = match mode {
                    Mode::Scalar => Kind::Object(Box::new(result)),
                    Mode::Exists => Kind::Flag,
                    Mode::Collect => Kind::Collection(Box::new(result)),
                };
                let out = prepend(&name, kind, s)?;
                (
                    Bind(name, Box::new(x), Box::new(child), inputs, args, mode),
                    out,
                )
            }
        })
    }
}
