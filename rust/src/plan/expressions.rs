//! Resolve field references once and evaluate expressions against two immutable rows.
use super::{Catalog, Check, Kind, Shape, Value, expect};
use serde::Deserialize;

/// A field operand starts as a wire name and becomes a slot after type checking.
/// The two bindings keep independent layouts, even when field names coincide.
#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
pub(super) enum Expr<F> {
    Lit(Value),
    Case(String, String),
    Entity(F),
    Command(F),
    Eq(Box<Self>, Box<Self>),
    Le(Box<Self>, Box<Self>),
    Add(Box<Self>, Box<Self>),
    Sub(Box<Self>, Box<Self>),
    Both(Box<Self>, Box<Self>),
    Choose(Box<Self>, Box<Self>, Box<Self>),
}
pub(super) struct Bindings<'a> {
    // Only v7 transition expressions carry overflow verification.
    pub(super) arithmetic: bool,
    pub(super) state: &'a Shape,
    pub(super) command: &'a Shape,
    pub(super) enums: &'a Catalog,
}
// Transition operands resolve directly. Queries can also follow required
// record fields. Optional records and collections may only be copied whole.
pub(super) trait Field {
    type Slot: Read;
    fn resolve(self, shape: &Shape) -> Check<(Self::Slot, Kind)>;
}
pub(super) trait Read {
    fn read<'a>(&self, row: &'a [Value]) -> &'a Value;
}
impl Field for String {
    type Slot = usize;
    fn resolve(self, shape: &Shape) -> Check<(usize, Kind)> {
        let (slot, kind) = shape.resolve(&self)?;
        if matches!(kind, Kind::Collection(_)) {
            return Err(format!("{self}: collection expressions unsupported"));
        }
        Ok((slot, kind))
    }
}
impl Read for usize {
    fn read<'a>(&self, row: &'a [Value]) -> &'a Value {
        &row[*self]
    }
}

impl Bindings<'_> {
    pub(super) fn checked<F: Field>(&self, e: Expr<F>, kind: Kind) -> Check<Expr<F::Slot>> {
        let (v, k) = self.bind(e)?;
        expect(k, kind)?;
        Ok(v)
    }
    pub(super) fn bind<F: Field>(&self, e: Expr<F>) -> Check<(Expr<F::Slot>, Kind)> {
        use Expr::*;
        use Kind::*;
        let integer = |x: Box<_>| self.checked(*x, Integer).map(Box::new);
        let predicate = |x: Box<_>| self.checked(*x, Flag).map(Box::new);
        Ok(match e {
            Lit(v) => {
                let k = v.kind()?;
                (Lit(v), k)
            }
            Case(id, key) => {
                let schema = self
                    .enums
                    .get(&id)
                    .ok_or_else(|| format!("unknown enum '{id}'"))?;
                let wire = schema.wire(&key)?;
                // Resolve the stable ID once. The bijective JSON code is the prepared scalar.
                (Lit(Value::Text(wire.to_owned())), Kind::Enum(id))
            }
            Entity(n) => {
                let (slot, k) = n.resolve(self.state)?;
                (Entity(slot), k)
            }
            Command(n) => {
                let (slot, k) = n.resolve(self.command)?;
                (Command(slot), k)
            }
            Eq(a, b) => {
                let (v, k) = self.bind(*a)?;
                k.scalar()?;
                (Eq(Box::new(v), Box::new(self.checked(*b, k)?)), Flag)
            }
            Le(a, b) => (Le(integer(a)?, integer(b)?), Flag),
            Add(a, b) if self.arithmetic => (Add(integer(a)?, integer(b)?), Integer),
            Sub(a, b) if self.arithmetic => (Sub(integer(a)?, integer(b)?), Integer),
            Add(..) | Sub(..) => return Err("arithmetic requires a v7 transition".into()),
            Both(a, b) => (Both(predicate(a)?, predicate(b)?), Flag),
            Choose(p, a, b) => (Choose(predicate(p)?, predicate(a)?, predicate(b)?), Flag),
        })
    }
}

impl<S: Read> Expr<S> {
    pub(super) fn test(&self, x: &[Value], y: &[Value]) -> Check<bool> {
        Ok(self.eval(x, y)? == Value::Flag(true))
    }

    pub(super) fn integer(&self, x: &[Value], y: &[Value]) -> Check<i64> {
        let Value::Integer(n) = self.eval(x, y)? else {
            unreachable!("typed integer operand")
        };
        Ok(n)
    }

    /// Mirror Lean's evaluation order. Only selected branches may overflow.
    /// Check each intermediate even if a later operation would cancel it.
    pub(super) fn eval(&self, x: &[Value], y: &[Value]) -> Check<Value> {
        use Expr::*;
        Ok(match self {
            Lit(v) => v.clone(),
            Case(..) => unreachable!("enum literals resolved by bind"),
            Entity(i) => i.read(x).clone(),
            Command(i) => i.read(y).clone(),
            Eq(a, b) => Value::Flag(a.eval(x, y)? == b.eval(x, y)?),
            Le(a, b) => Value::Flag(a.integer(x, y)? <= b.integer(x, y)?),
            Add(a, b) => Value::Integer(
                a.integer(x, y)?
                    .checked_add(b.integer(x, y)?)
                    .ok_or("signed 64-bit addition overflow")?,
            ),
            Sub(a, b) => Value::Integer(
                a.integer(x, y)?
                    .checked_sub(b.integer(x, y)?)
                    .ok_or("signed 64-bit subtraction overflow")?,
            ),
            Both(a, b) => Value::Flag(a.test(x, y)? && b.test(x, y)?),
            Choose(p, a, b) => {
                return if p.test(x, y)? {
                    a.eval(x, y)
                } else {
                    b.eval(x, y)
                };
            }
        })
    }
}
