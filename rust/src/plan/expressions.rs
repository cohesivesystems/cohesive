//! Resolve field references once and evaluate expressions against two immutable rows.
use super::{Catalog, Check, Kind, Shape, Value, expect};

// The field operand starts as a name or query path. Binding resolves it to
// a slot relative to the selected row, even when both rows share names.
pub(super) use super::codec::Expr;

pub(super) struct Bindings<'a> {
    // Imports and queries check overflow at evaluation. Transition arithmetic also requires v7 verification.
    pub(super) arithmetic: bool,
    pub(super) state: &'a Shape,
    pub(super) command: &'a Shape,
    pub(super) enums: &'a Catalog,
}
// Transition operands resolve directly. Queries can also follow required
// record fields. Optional records and collections may only be copied whole.
pub(super) trait Field {
    type Slot: Evaluate;
    fn resolve(self, shape: &Shape) -> Check<(Self::Slot, Kind)>;
}
pub(crate) trait Read {
    fn read<'a>(&self, row: &'a [Value]) -> &'a Value;
}
// Ordinary slots borrow a field. A computed selector can instead return a
// scalar or fail, and is evaluated only when its branch is selected.
pub(crate) trait Evaluate {
    fn evaluate(&self, row: &[Value]) -> Check<Value>;
}
impl<T: Read> Evaluate for T {
    fn evaluate(&self, row: &[Value]) -> Check<Value> {
        Ok(self.read(row).clone())
    }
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

impl Shape {
    /// Bind named expressions in contract order. Each projection supplies
    /// its lexical environment and field-specific cardinality rules.
    pub(super) fn bind_fields<A, B>(
        &self,
        role: &str,
        fields: Vec<(String, A)>,
        bind: impl Fn(A, Kind) -> Check<B>,
    ) -> Check<Vec<(String, B)>> {
        if fields.len() != self.0.len() {
            return Err(format!("{role} field count does not match contract"));
        }
        let mut bound = Vec::with_capacity(fields.len());
        for ((name, expr), (expected, kind)) in fields.into_iter().zip(&self.0) {
            if &name != expected {
                return Err(format!("{role}: expected field '{expected}', got '{name}'"));
            }
            let expr = bind(expr, kind.clone()).map_err(|e| format!("{role}.{name}: {e}"))?;
            bound.push((name, expr));
        }
        Ok(bound)
    }
}

impl Bindings<'_> {
    /// Resolve all output slots once for events and interaction records.
    pub(super) fn projection(
        &self,
        role: &str,
        fields: Vec<(String, Expr<String>)>,
        shape: &Shape,
    ) -> Check<Vec<(String, Expr<usize>)>> {
        shape.bind_fields(role, fields, |expr, kind| self.checked(expr, kind))
    }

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
            ScaleBy(a, n) if self.arithmetic => {
                if n == 0 || i64::try_from(n).is_err() {
                    return Err("invalid scale factor".into());
                }
                (ScaleBy(integer(a)?, n), Integer)
            }
            Add(a, b) if self.arithmetic => (Add(integer(a)?, integer(b)?), Integer),
            Sub(a, b) if self.arithmetic => (Sub(integer(a)?, integer(b)?), Integer),
            ScaleBy(..) | Add(..) | Sub(..) => {
                return Err("arithmetic requires a v7 transition".into());
            }
            Both(a, b) => (Both(predicate(a)?, predicate(b)?), Flag),
            Choose(p, a, b) => {
                let p = predicate(p)?;
                let (yes, kind) = self.bind(*a)?;
                kind.scalar()?;
                let no = self.checked(*b, kind.clone())?;
                (Choose(p, Box::new(yes), Box::new(no)), kind)
            }
        })
    }
}

impl<S: Evaluate> Expr<S> {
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
            Entity(i) => i.evaluate(x)?,
            Command(i) => i.evaluate(y)?,
            Eq(a, b) => Value::Flag(a.eval(x, y)? == b.eval(x, y)?),
            Le(a, b) => Value::Flag(a.integer(x, y)? <= b.integer(x, y)?),
            ScaleBy(a, n) => Value::Integer(
                a.integer(x, y)?
                    .checked_mul(i64::try_from(*n).map_err(|_| "invalid scale factor")?)
                    .ok_or("signed 64-bit scaling overflow")?,
            ),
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

#[test]
fn scaling_checks_the_intermediate_and_respects_choice() {
    let scale = |n| Expr::<usize>::ScaleBy(Box::new(Expr::Lit(Value::Integer(n))), 1000);
    assert_eq!(scale(-123).integer(&[], &[]), Ok(-123000));
    assert!(
        scale(i64::MIN)
            .integer(&[], &[])
            .unwrap_err()
            .contains("overflow")
    );
    let choice = Expr::Choose(
        Box::new(Expr::Lit(Value::Flag(false))),
        Box::new(scale(i64::MAX)),
        Box::new(scale(0)),
    );
    assert_eq!(choice.integer(&[], &[]), Ok(0));
}
