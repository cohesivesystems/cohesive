//! Link a point query to an exact root and compile its disclosure list once.
use super::{Catalog, Check, Shape, entities, valid_id, validate_path};
use serde::Deserialize;

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub(super) struct Query {
    pub(super) id: String,
    pub(super) revision: u64,
    target: String,
    target_revision: u64,
    columns: Vec<(String, String)>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Get {
    query: Query,
    partition: String,
    path: String,
}

/// Output field names and types in projection order. Each native slot indexes
/// the source row at the matching output position, including renamed fields.
pub(crate) struct Prepared {
    pub(crate) partition: String,
    pub(crate) path: String,
    pub(super) result: Shape,
    #[cfg(feature = "host")]
    slots: Vec<usize>,
}

impl Get {
    /// Link the query to the exact root. A referenced entity in the same
    /// catalog cannot supply rows for this endpoint.
    pub(super) fn prepare(
        self,
        root: &str,
        domain: Option<&entities::Prepared>,
        state: &Shape,
        enums: &Catalog,
    ) -> Check<Prepared> {
        if !valid_id(&self.partition) {
            return Err(format!("{}: invalid GET partition", self.query.id));
        }
        validate_path("GET", &self.path, false)?;
        self.query
            .prepare(root, domain, state, enums, self.partition, self.path)
    }
}

impl Query {
    pub(super) fn prepare(
        self,
        root: &str,
        domain: Option<&entities::Prepared>,
        state: &Shape,
        enums: &Catalog,
        partition: String,
        path: String,
    ) -> Check<Prepared> {
        let q = self;
        if q.id.is_empty() || !(1..=(1 << 53) - 1).contains(&q.revision) || q.columns.is_empty() {
            return Err("point read requires an identity, revision and columns".into());
        }
        if q.target != root || domain.is_none_or(|d| !d.domain.contains(root, q.target_revision)) {
            return Err(format!(
                "{}: unresolved root '{}@{}'",
                q.id, q.target, q.target_revision
            ));
        }
        let mut result = Shape(Vec::with_capacity(q.columns.len()));
        let mut slots = Vec::with_capacity(q.columns.len());
        for (name, source) in q.columns {
            let (index, kind) = state
                .resolve(&source)
                .map_err(|e| format!("{}: {e}", q.id))?;
            result.0.push((name, kind));
            slots.push(index);
        }
        result.validate(enums, false)?;
        Ok(Prepared {
            partition,
            path,
            result,
            #[cfg(feature = "host")]
            slots,
        })
    }
}

#[cfg(feature = "host")]
impl Prepared {
    /// Borrow only the selected fields. The host keeps the read guard alive
    /// until serialization finishes, so every field comes from one snapshot.
    pub(crate) fn project<'a>(
        &'a self,
        row: &'a super::Row,
    ) -> std::collections::BTreeMap<&'a str, &'a super::Value> {
        self.result
            .0
            .iter()
            .zip(&self.slots)
            .map(|((name, _), slot)| (name.as_str(), &row[*slot]))
            .collect()
    }
}
