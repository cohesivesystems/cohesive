//! Check a logical tree once. The generic parameters change from path segments
//! and source targets on the wire to dense row paths and table indices.
use super::super::expressions::{Field, Read};
use super::*;

pub(super) type Path = Vec<usize>;
pub(super) type Columns<T> = Vec<(String, T)>;

impl Field for Vec<String> {
    type Slot = Path;
    fn resolve(self, shape: &Shape) -> Check<(Path, Kind)> {
        let mut path = Vec::with_capacity(self.len());
        let mut names = self.into_iter();
        let first = names.next().ok_or("empty path")?;
        let (slot, mut kind) = shape.resolve(&first)?;
        path.push(slot);
        for name in names {
            let Kind::Object(child) = kind else {
                return Err(format!(
                    "cannot select '{name}' through a non-required record"
                ));
            };
            let (slot, next) = child.resolve(&name)?;
            path.push(slot);
            kind = next;
        }
        Ok((path, kind))
    }
}
impl Read for Path {
    fn read<'a>(&self, row: &'a [Value]) -> &'a Value {
        let mut value = &row[self[0]];
        for slot in &self[1..] {
            let Value::Object(child) = value else {
                unreachable!("admitted required object")
            };
            value = &child[*slot];
        }
        value
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
pub(super) enum Mode {
    Scalar,
    Collect,
    Exists,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum Measure<F> {
    Key(F),
    Count,
    CountDistinct(Expr<F>),
    Sum(Expr<F>),
    Min(Expr<F>),
    Max(Expr<F>),
    AvgFloor(Expr<F>),
    Any(Expr<F>),
    All(Expr<F>),
    Filter(Expr<F>, Box<Self>),
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum Node<F, S> {
    Scan(S),
    Filter(Box<Self>, Expr<F>),
    Project(Box<Self>, Columns<Expr<F>>),
    LeftJoin(
        String,
        Box<Self>,
        Box<Self>,
        Expr<F>,
        Columns<Expr<F>>,
        Columns<Expr<F>>,
    ),
    Group(Box<Self>, Columns<Expr<F>>, Columns<Measure<F>>),
    Bind(String, Box<Self>, Box<Self>, Shape, Columns<Expr<F>>, Mode),
}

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
