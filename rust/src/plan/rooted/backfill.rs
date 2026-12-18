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
pub(crate) struct Lookup {
    /// None selects the page of roots. Some selects a child batch by slot.
    pub(crate) child: Option<usize>,
    pub(crate) foreign_key: String,
    pub(crate) owner: String,
    pub(crate) input: String,
}

#[derive(serde::Serialize)]
pub(crate) struct TableLookup {
    #[serde(flatten)]
    pub(crate) request: Lookup,
    pub(crate) sql: String,
}

#[derive(serde::Serialize)]
pub(crate) struct DocumentLookup {
    #[serde(flatten)]
    pub(crate) request: Lookup,
    pub(crate) domain: String,
    pub(crate) collection: String,
    pub(crate) fields: Vec<(String, String)>,
}

#[cfg(feature = "databases")]
impl Lookup {
    // Retain every distinct owner before reducing to one probe per key.
    pub(crate) fn collect_keys<'a, 'b>(
        &'b self,
        roots: &'a [Json],
        children: &'a [Vec<Json>],
        dependencies: &mut Vec<(&'b str, String, String)>,
    ) -> Check<std::collections::BTreeSet<&'a str>> {
        let requests = self.requests(roots, children)?;
        let keys = requests.iter().map(|&(key, _)| key).collect();
        dependencies.extend(
            requests
                .into_iter()
                .map(|(key, owner)| (self.input.as_str(), key.to_owned(), owner.to_owned())),
        );
        Ok(keys)
    }

    /// Collect requests before consulting the directory. Each request
    /// survives even if the target is absent or selected by many rows.
    pub(crate) fn requests<'a>(
        &self,
        roots: &'a [Json],
        children: &'a [Vec<Json>],
    ) -> Check<std::collections::BTreeSet<(&'a str, &'a str)>> {
        let referring = self.child.map_or(roots, |slot| children[slot].as_slice());
        referring
            .iter()
            // A null reference makes no request. Projection still validates
            // required fields before any documents or dependencies commit.
            .filter(|row| row.get(&self.foreign_key) != Some(&Json::Null))
            .map(|row| {
                let key = |field: &str| {
                    row[field]
                        .as_str()
                        .filter(|v| !v.is_empty())
                        .ok_or_else(|| format!("{}: invalid lookup key {field}", self.input))
                };
                Ok((key(&self.foreign_key)?, key(&self.owner)?))
            })
            .collect()
    }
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
    pub(crate) lookups: Vec<TableLookup>,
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
    /// Rejects required root lookups, competing placements, ambiguous bindings and unsafe bounds.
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
        if tables.is_empty() || tables.iter().any(|t| t.domain != tables[0].domain) {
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
        let mut lookups = Vec::new();
        let sources = std::iter::once((None, &spec.optional)).chain(
            spec.children
                .iter()
                .enumerate()
                .map(|(i, c)| (Some(i), &c.optional)),
        );
        for (slot, optional) in sources {
            for edge in optional.iter().flatten() {
                let input = &edge.input;
                let request = Lookup {
                    child: slot,
                    owner: slot
                        .map_or(&spec.root.key, |i| &spec.children[i].owner)
                        .clone(),
                    foreign_key: edge.foreign_key.clone(),
                    input: input.name.clone(),
                };
                if let Ok(table) = binding(&input.name) {
                    let (key, query) = acquisition(table, input, None)?;
                    lookups.push(TableLookup {
                        request,
                        sql: keyed(query, col("t", &key).binary_text())?,
                    });
                    continue;
                }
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
                    request,
                    domain: source.domain.clone(),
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
        // Every distinct logical input was resolved above. Counts now
        // exclude duplicates, unknown bindings and cross-provider overlap.
        if tables.len() != 1 + children.len() + lookups.len() {
            return Err("unexpected PostgreSQL bindings".into());
        }
        if mongo.as_ref().map(Vec::len) != (!documents.is_empty()).then_some(documents.len()) {
            return Err("unexpected MongoDB bindings".into());
        }
        Ok(Self {
            documents,
            lookups,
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
        let impact = self.impact(bytes)?;
        if let Some(name) = impact.lookup {
            return Err(format!("{name}: reverse lookup requires publication"));
        }
        Ok(impact.keys)
    }

    /// Explain whether a change names roots or lookup keys, without connecting.
    /// # Errors
    /// Rejects invalid logical images and unknown inputs.
    #[cfg(feature = "host")]
    pub fn explain_change(&self, bytes: &[u8]) -> Check<Json> {
        Ok(json!(self.impact(bytes)?))
    }

    #[cfg(feature = "host")]
    pub(crate) fn impact(&self, bytes: &[u8]) -> Check<super::RootedImpact> {
        let change: crate::plan::codec::runtime::RootedChange =
            super::strict::request_object(bytes).map_err(|e| format!("rooted change: {e}"))?;
        let spec = &self.mapping.spec;
        let (source, owner, lookup) = if change.input == spec.root.name {
            (&spec.root, &spec.root.key, None)
        } else if let Some(child) = spec.children.iter().find(|c| c.input.name == change.input) {
            (&child.input, &child.owner, None)
        } else {
            let input = spec
                .optional
                .iter()
                .flatten()
                .chain(
                    spec.children
                        .iter()
                        .flat_map(|c| c.optional.iter().flatten()),
                )
                .map(|edge| &edge.input)
                .find(|input| input.name == change.input)
                .ok_or_else(|| format!("{}: unknown change input", change.input))?;
            (input, &input.key, Some(change.input))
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
        Ok(super::RootedImpact { keys, lookup })
    }

    #[cfg(feature = "databases")]
    pub(crate) fn tracks_dependencies(&self) -> bool {
        !self.lookups.is_empty() || !self.documents.is_empty()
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
            "byKeys":self.by_keys,"postgresLookups":self.lookups,"mongodb":self.documents,"first":self.first,"after":self.after,"children":self.children})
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

#[cfg(all(test, feature = "databases"))]
mod tests {
    use super::*;

    #[test]
    fn requests_keep_shared_and_missing_owners_without_directory_rows() {
        let edge = Lookup {
            child: Some(0),
            owner: "load".into(),
            foreign_key: "facility".into(),
            input: "directory".into(),
        };
        let children = [vec![
            json!({"load":"A","facility":"missing"}),
            json!({"load":"A","facility":"missing"}),
            json!({"load":"B","facility":"shared"}),
            json!({"load":"A","facility":"shared"}),
        ]];
        let pairs = edge.requests(&[], &children).unwrap();
        assert_eq!(
            pairs.into_iter().collect::<Vec<_>>(),
            [("missing", "A"), ("shared", "A"), ("shared", "B")]
        );
        let root = Lookup {
            child: None,
            ..edge
        };
        assert!(
            root.requests(&[json!({"load":"A","facility":null})], &[])
                .unwrap()
                .is_empty()
        );
        assert!(root.requests(&[json!({"load":"A"})], &[]).is_err());
        assert_eq!(root.requests(&children[0], &[]).unwrap().len(), 3);
        assert!(
            root.requests(&[json!({"load":"A","facility":""})], &[])
                .is_err()
        );
    }
}
