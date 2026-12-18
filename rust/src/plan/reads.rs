//! Link a point query to an exact root and compile its disclosure list once.
pub(super) use super::codec::Read as Query;
use super::{Bindings, Catalog, Check, Expr, Shape, entities};

/// Output field names and types in projection order. Direct selectors
/// remain slot reads. Computed fields use the shared typed evaluator.
#[derive(PartialEq, Eq)]
pub(crate) struct Prepared {
    pub(super) result: Shape,
    #[cfg(feature = "databases")]
    pub(super) id: String,
    #[cfg(feature = "host")]
    pub(super) fields: Vec<Expr<usize>>,
}

impl Query {
    pub(super) fn prepare(
        self,
        root: &str,
        domain: Option<&entities::Prepared>,
        state: &Shape,
        enums: &Catalog,
    ) -> Check<Prepared> {
        let q = self;
        if q.id.is_empty() || !(1..=(1 << 53) - 1).contains(&q.revision) {
            return Err("point read requires an identity, revision and columns".into());
        }
        if q.target != root || domain.is_none_or(|d| !d.domain.contains(root, q.target_revision)) {
            return Err(format!(
                "{}: unresolved root '{}@{}'",
                q.id, q.target, q.target_revision
            ));
        }
        // The compact selector encoding preserves older artifact fingerprints.
        // Both encodings have one binder and one executable representation.
        let columns = match q.computed {
            None if !q.columns.is_empty() => q
                .columns
                .into_iter()
                .map(|(label, name)| (label, Expr::Entity(name)))
                .collect(),
            Some(xs) if q.columns.is_empty() && !xs.is_empty() => xs,
            _ => return Err("expected exactly one nonempty point projection".into()),
        };
        let env = Bindings {
            state,
            enums,
            command: &Shape(vec![]),
            arithmetic: false,
        };
        let mut result = Shape(Vec::with_capacity(columns.len()));
        #[cfg(feature = "host")]
        let mut fields = Vec::with_capacity(columns.len());
        for (name, expression) in columns {
            let (_value, kind) = env
                .bind(expression)
                .map_err(|e| format!("{}.{}: {e}", q.id, name))?;
            kind.scalar()?;
            result.0.push((name, kind));
            #[cfg(feature = "host")]
            fields.push(_value);
        }
        result.validate(enums, false)?;
        Ok(Prepared {
            result,
            #[cfg(feature = "databases")]
            id: q.id,
            #[cfg(feature = "host")]
            fields,
        })
    }
}

#[cfg(feature = "host")]
impl Prepared {
    /// Borrow direct selections from the snapshot, allocating only computed values.
    pub(crate) fn project<'a>(
        &'a self,
        row: &'a super::Row,
    ) -> Check<std::collections::BTreeMap<&'a str, std::borrow::Cow<'a, super::Value>>> {
        use std::borrow::Cow;
        self.result
            .0
            .iter()
            .zip(&self.fields)
            .map(|((name, _), e)| {
                let v = match e {
                    Expr::Entity(i) => Cow::Borrowed(&row[*i]),
                    _ => Cow::Owned(e.eval(row, &[])?),
                };
                Ok((name.as_str(), v))
            })
            .collect()
    }
}
