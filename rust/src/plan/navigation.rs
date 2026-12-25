//! A required record path is shared by relational expressions and projections.
//! Only a read selector can cross optional records or map a collection.
#[cfg(feature = "databases")]
use super::codec::{Selector, Traversal};
use super::{
    Check, Kind, Shape, Value,
    expressions::{Field, Read},
};

pub(super) type Path = Vec<usize>;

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

#[cfg(feature = "databases")]
#[derive(PartialEq)]
pub(super) struct Bound {
    pub(super) steps: Vec<(Traversal, Path)>,
    pub(super) kind: Kind,
    leaf: Path,
}

#[cfg(feature = "databases")]
impl Selector {
    /// Each step consumes exactly one container. Resolve the next path
    /// against its child schema, never against the original row.
    pub(super) fn bind(self, root: &Shape) -> Check<Bound> {
        let mut scope = None;
        let mut steps = Vec::with_capacity(self.steps.len());
        for (action, names) in self.steps {
            let (path, kind) = names.resolve(scope.as_deref().unwrap_or(root))?;
            scope = Some(match (&action, kind) {
                (Traversal::Each, Kind::Collection(child))
                | (Traversal::Optional | Traversal::Require, Kind::Optional(child)) => child,
                (Traversal::Each, _) => return Err("expected a collection for [*]".into()),
                _ => return Err("expected an optional record for ?. or !.".into()),
            });
            steps.push((action, path));
        }
        let (leaf, kind) = self.leaf.resolve(scope.as_deref().unwrap_or(root))?;
        kind.scalar()?;
        Ok(Bound { steps, leaf, kind })
    }
}

/// Separate the projection's output budget from invalid input data.
#[cfg(feature = "databases")]
pub(super) enum ReadError {
    TooLarge,
    Invalid(String),
}

#[cfg(feature = "databases")]
impl Bound {
    /// Short circuit on absence. Every mapped element consumes one unit
    /// before allocation, even when it later projects to null.
    pub(super) fn project(
        &self,
        row: &[Value],
        remaining: &mut u64,
        scalar: fn(&Value) -> Check<serde_json::Value>,
    ) -> Result<serde_json::Value, ReadError> {
        self.follow(0, row, remaining, scalar)
    }

    fn follow(
        &self,
        index: usize,
        row: &[Value],
        remaining: &mut u64,
        scalar: fn(&Value) -> Check<serde_json::Value>,
    ) -> Result<serde_json::Value, ReadError> {
        use serde_json::Value as Json;
        let Some((step, path)) = self.steps.get(index) else {
            return scalar(self.leaf.read(row)).map_err(ReadError::Invalid);
        };
        match (step, path.read(row)) {
            (Traversal::Optional, Value::Absent) => Ok(Json::Null),
            (Traversal::Require, Value::Absent) => {
                Err(ReadError::Invalid("missing required record".into()))
            }
            (Traversal::Require | Traversal::Optional, Value::Object(child)) => {
                self.follow(index + 1, child, remaining, scalar)
            }
            (Traversal::Each, Value::Records(items)) => {
                *remaining = remaining
                    .checked_sub(items.len() as u64)
                    .ok_or(ReadError::TooLarge)?;
                items
                    .iter()
                    .map(|item| self.follow(index + 1, item, remaining, scalar))
                    .collect::<Result<_, _>>()
                    .map(Json::Array)
            }
            _ => Err(ReadError::Invalid("invalid navigation value".into())),
        }
    }
}
