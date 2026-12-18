//! Compile the acquisition order from the rooted mapping, independently
//! of PostgreSQL generation storage. Keep one query per collection to avoid
//! multiplying nested rows or cutting a root in the middle of a page.
use super::{Artifact, Check, Exact, Json, RootedPlan, json};
#[cfg(feature = "databases")]
use super::{Mapped, Object, Window};
use crate::plan::{
    codec::RootedBackfill,
    query::sql::rooted::{acquisition, aliases},
};
use crate::sql::{Dialect, Expr, Op, Select, col, param};

/// Physical acquisition of one distinct key set after its referring batch.
#[derive(serde::Serialize)]
pub(crate) struct DocumentLookup {
    /// None selects the page of roots. Some selects a child batch by slot.
    pub(crate) child: Option<usize>,
    pub(crate) foreign_key: String,
    pub(crate) domain: String,
    pub(crate) input: String,
    pub(crate) collection: String,
    pub(crate) fields: Vec<(String, String)>,
}

/// A checked rooted projection with bounded PostgreSQL acquisition.
pub struct BackfillPlan {
    mapping: RootedPlan,
    domain: String,
    pub(crate) table: String,
    pub(crate) key: String,
    pub(crate) by_keys: String,
    pub(crate) first: String,
    pub(crate) after: String,
    pub(crate) children: Vec<String>,
    pub(crate) documents: Vec<DocumentLookup>,
    pub(crate) max_roots: i64,
    pub(crate) source_rows: i64,
}

// Assert the binding contract at preparation, never per page.
fn bounded(query: Select, slots: &[&str]) -> Check<String> {
    let sql = query
        .limit(param("limit"))
        .compile(Dialect::Postgres)
        .map_err(|e| e.to_string())?;
    if sql.parameters() != slots {
        return Err("unexpected backfill parameter layout".into());
    }
    Ok(sql.into_parts().0)
}

// Both point refresh and child acquisition bind the whole page as one array.
fn keyed(query: Select, key: Expr) -> Check<String> {
    let predicate = Expr::EqualAny(Box::new(key), Box::new(param("owners")));
    bounded(query.filter(predicate), &["owners", "limit"])
}

impl BackfillPlan {
    /// Admit an exact Lean artifact and prepare all SQL before connecting.
    /// # Errors
    /// Rejects root lookups, competing placements, ambiguous bindings and unsafe bounds.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let frame = Artifact::decode(bytes)?;
        let Exact(raw) =
            serde_json::from_str(frame.model.get()).map_err(|e| format!("backfill: {e}"))?;
        let RootedBackfill {
            mapping,
            tables,
            max_roots,
            source_rows,
            mongo,
        } = serde_json::from_value(raw).map_err(|e| format!("backfill: {e}"))?;
        let mapping = RootedPlan::prepare(mapping, frame.sha256)?;
        let spec = &mapping.spec;
        if spec.sqlite.is_some() || spec.page.is_some() || !spec.lookups.is_empty() {
            return Err("backfill requires unplaced roots and direct collections".into());
        }
        if !(1..=i32::MAX as u64).contains(&max_roots)
            || !(1..i32::MAX as u64).contains(&source_rows)
        {
            return Err("invalid backfill bounds".into());
        }
        if tables.len() != 1 + spec.children.len()
            || tables.iter().any(|t| t.domain != tables[0].domain)
        {
            return Err("expected one table per input in one PostgreSQL resource".into());
        }
        let binding = |name: &str| {
            tables
                .iter()
                .find(|t| t.input == name)
                .ok_or_else(|| format!("unbound input {name}"))
        };
        let root = binding(&spec.root.name)?;
        let (key, scan) = acquisition(root, &spec.root, None)?;
        let id = col("t", &key).binary_text();
        let scan = scan.order_by(id.clone());
        let by_keys = keyed(scan.clone(), id.clone())?;
        let first = bounded(scan.clone(), &["limit"])?;
        let after = bounded(
            scan.filter(id.binary(Op::Gt, param("after"))),
            &["after", "limit"],
        )?;
        let mut children = Vec::new();
        let mut documents = Vec::new();
        let sources = std::iter::once((None, &spec.optional)).chain(
            spec.children
                .iter()
                .enumerate()
                .map(|(i, c)| (Some(i), &c.optional)),
        );
        for (slot, optional) in sources {
            for edge in optional.iter().flatten() {
                let input = &edge.input;
                let source = mongo
                    .iter()
                    .flatten()
                    .find(|t| t.input == input.name)
                    .ok_or_else(|| format!("unbound lookup {}", input.name))?;
                if source.ordinal.is_some()
                    || source.domain == root.domain
                    || source.table.trim().is_empty()
                    || source.table.contains(['$', '\0'])
                    || source.table.starts_with("system.")
                {
                    return Err(format!("invalid document source {}", input.name));
                }
                let fields: Vec<_> = input
                    .fields
                    .0
                    .iter()
                    .map(|(name, _)| name.as_str())
                    .collect();
                let names = aliases(source, &fields, |n| {
                    if n.trim().is_empty() || n.starts_with('$') || n.contains(['.', '\0']) {
                        return Err("expected direct BSON field".into());
                    }
                    Ok(())
                })?;
                let fields: Vec<_> = fields.into_iter().map(str::to_owned).zip(names).collect();
                if !fields
                    .iter()
                    .any(|(field, name)| field == &input.key && name == "_id")
                {
                    return Err(format!("{}: lookup key must map to _id", input.name));
                }
                documents.push(DocumentLookup {
                    child: slot,
                    foreign_key: edge.foreign_key.clone(),
                    domain: source.domain.clone(),
                    input: input.name.clone(),
                    collection: source.table.clone(),
                    fields,
                });
            }
        }
        for child in &spec.children {
            let (owner, query) = acquisition(
                binding(&child.input.name)?,
                &child.input,
                Some(&child.owner),
            )?;
            children.push(keyed(query, col("t", &owner).binary_text())?);
        }
        if mongo.as_ref().map(Vec::len) != (!documents.is_empty()).then_some(documents.len()) {
            return Err("unexpected MongoDB bindings".into());
        }
        Ok(Self {
            documents,
            mapping,
            domain: root.domain.clone(),
            table: root.table.clone(),
            key,
            by_keys,
            first,
            after,
            children,
            max_roots: max_roots as i64,
            source_rows: source_rows as i64,
        })
    }

    /// Compute the ordered, distinct roots named by complete logical images.
    /// This is also the offline explanation of a delivery. No image supplies output data.
    /// # Errors
    /// Rejects malformed images, missing identities and sources without a direct route.
    #[cfg(feature = "host")]
    pub fn affected(&self, bytes: &[u8]) -> Check<Vec<String>> {
        let change: crate::plan::codec::runtime::RootedChange =
            super::strict::request_object(bytes).map_err(|e| format!("rooted change: {e}"))?;
        let spec = &self.mapping.spec;
        let (source, owner) = if change.input == spec.root.name {
            (&spec.root, &spec.root.key)
        } else {
            let child = spec
                .children
                .iter()
                .find(|c| c.input.name == change.input)
                .ok_or_else(|| format!("{}: expected root or direct child input", change.input))?;
            (&child.input, &child.owner)
        };
        let mut keys = Vec::with_capacity(2);
        for (index, image) in [change.before, change.after].into_iter().enumerate() {
            let Some(image) = image else { continue };
            let row = image.as_object().ok_or("expected a logical row")?;
            source.check_row(row, index, &Default::default())?;
            if row.len() != source.fields.0.len() {
                return Err(format!("{}: unexpected image fields", source.name));
            }
            let text = |field: &str| {
                image[field]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .ok_or_else(|| format!("{}: invalid identity or owner {field}", source.name))
            };
            text(&source.key)?;
            let key = text(owner)?;
            if keys.first().is_none_or(|first| first != key) {
                keys.push(key.to_owned());
            }
        }
        if keys.is_empty() {
            return Err("expected before or after image".into());
        }
        Ok(keys)
    }

    /// Additional named resources for rebuilds and incremental refresh.
    pub fn lookup_domains(&self) -> impl Iterator<Item = &str> {
        self.documents.iter().map(|t| t.domain.as_str())
    }

    /// Resource required for both acquisition and publication.
    pub fn domain(&self) -> &str {
        &self.domain
    }

    /// Exact artifact digest used to isolate generations of this view.
    pub fn revision(&self) -> &str {
        &self.mapping.revision
    }

    /// Inspect physical SQL, page budgets and the mapping without connecting.
    pub fn explain(&self) -> Json {
        json!({"mapping":self.mapping.spec,"revision":self.revision(),"domain":self.domain,
            "table":self.table,"key":self.key,"maxRoots":self.max_roots,"sourceRows":self.source_rows,
            "byKeys":self.by_keys,"mongodb":self.documents,"first":self.first,"after":self.after,"children":self.children})
    }

    #[cfg(feature = "databases")]
    pub(crate) fn keys(&self, roots: &[Json]) -> Check<Vec<String>> {
        let key = &self.mapping.spec.root.key;
        roots
            .iter()
            .map(|r| {
                r[key]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .map(str::to_owned)
                    .ok_or_else(|| format!("invalid root identity {key}"))
            })
            .collect()
    }

    #[cfg(feature = "databases")]
    pub(crate) fn project(
        &self,
        roots: Vec<Json>,
        children: Vec<Vec<Json>>,
        mut snapshot: Object,
    ) -> Check<Vec<Json>> {
        let spec = &self.mapping.spec;
        let count = roots.len();
        if children.len() != spec.children.len() {
            return Err("incomplete child acquisition".into());
        }
        snapshot.insert(spec.root.name.clone(), Json::Array(roots));
        for (child, rows) in spec.children.iter().zip(children) {
            snapshot.insert(child.input.name.clone(), Json::Array(rows));
        }
        match self.mapping.evaluate(&snapshot, &[], Window::all(), &[])? {
            Mapped::Rows { rows, .. } if rows.len() == count => Ok(rows),
            _ => Err("expected one document per root".into()),
        }
    }
}
