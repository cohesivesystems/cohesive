//! Compile the acquisition order from the rooted mapping, independently
//! of PostgreSQL generation storage. Keep one query per collection to avoid
//! multiplying nested rows or cutting a root in the middle of a page.
mod sources;
use super::{Artifact, Check, Exact, Json, RootedPlan, json};
#[cfg(feature = "databases")]
use super::{Mapped, Object, Window};
use crate::plan::codec::placement::Dependencies;
#[cfg(feature = "databases")]
use crate::plan::codec::placement::ReverseStorage;
use crate::plan::{
    codec::RootedBackfill,
    query::sql::rooted::{acquisition, aliases},
};
use crate::sql::{Dialect, Expr, Op, Select, col, param};

/// A collection uses the whole page. A lookup supplies its own distinct keys.
#[derive(serde::Serialize)]
pub(crate) enum TableRead {
    Children(String),
    Lookup(Lookup),
}

/// Only ready inputs share a round. The tagged PostgreSQL stream counts
/// as one provider, independent of the number of branches it contains.
#[derive(serde::Serialize)]
pub(crate) struct Round {
    pub(crate) tables: Vec<TableRead>,
    pub(crate) postgres: Option<String>,
    pub(crate) documents: Vec<usize>,
}

#[derive(Default)]
struct Pending {
    tables: Vec<TableRead>,
    queries: Vec<Select>,
    documents: Vec<usize>,
}

impl Pending {
    // Place each LIMIT *inside* its branch. A single global limit could
    // hide an overflowing collection or silently truncate a sibling.
    fn table(&mut self, read: TableRead, (key, query): (String, Select)) {
        let slot = self.tables.len();
        let keys = param(&format!("keys{slot}"));
        let limit = param(&format!("take{slot}"));
        let input = query
            .filter(Expr::EqualAny(
                Box::new(col("t", &key).binary_text()),
                Box::new(keys),
            ))
            .limit(limit);
        self.queries.push(
            Select::derived(vec![input], "batch")
                .column(Expr::Number(slot as i64))
                .column(col("batch", "payload")),
        );
        self.tables.push(read);
    }

    fn compile(self) -> Check<Round> {
        let postgres = if self.queries.is_empty() {
            None
        } else {
            let sql =
                Select::union_all(Dialect::Postgres, &self.queries).map_err(|e| e.to_string())?;
            let slots =
                (0..self.tables.len()).flat_map(|i| [format!("keys{i}"), format!("take{i}")]);
            if !slots.eq(sql.parameters().iter().cloned()) {
                return Err("unexpected PostgreSQL batch parameters".into());
            }
            Some(sql.into_parts().0)
        };
        Ok(Round {
            tables: self.tables,
            postgres,
            documents: self.documents,
        })
    }
}

/// Physical acquisition of one distinct key set after its referring batch.
#[derive(serde::Serialize)]
pub(crate) struct Lookup {
    /// An intermediate must propagate its owners even with an indexed inverse.
    #[cfg(feature = "databases")]
    #[serde(skip)]
    downstream: bool,
    /// When present, the matched intermediate supplies both fields.
    pub(crate) parent: Option<String>,
    /// None selects the page of roots. Some selects a child batch by slot.
    pub(crate) child: Option<usize>,
    pub(crate) foreign_key: String,
    pub(crate) owner: String,
    pub(crate) input: String,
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
    // Preserve each owner needed by downstream lookups or durable storage.
    pub(crate) fn collect_keys<'a, 'b>(
        &'b self,
        roots: &'a [Json],
        children: &'a [Vec<Json>],
        snapshot: &'a Object,
        sources: &[String],
        dependencies: &mut Vec<(&'b str, String, String)>,
    ) -> Check<std::collections::BTreeSet<&'a str>> {
        // A source-routed leaf only needs distinct probe keys. Do not
        // allocate (key, root) pairs merely to throw them away after hydration.
        let retain = self.downstream || !sources.contains(&self.input);
        let pairs: std::collections::BTreeSet<_> = if let Some(parent) = &self.parent {
            let rows = snapshot
                .get(parent)
                .and_then(Json::as_array)
                .ok_or_else(|| format!("missing lookup batch {parent}"))?;
            // Resolve only through matched intermediates. Distinct paths
            // can converge on the same (key, root) in a child collection.
            let mut links = std::collections::HashMap::with_capacity(rows.len());
            for link in self.links(rows) {
                let (key, id) = link?;
                if links.insert(id, key).is_some() {
                    return Err(format!("{parent}: duplicate lookup key"));
                }
            }
            let matches = dependencies
                .iter()
                .filter(|(name, _, _)| *name == parent)
                .filter_map(|(_, id, root)| links.get(id.as_str()).map(|&key| (key, root)));
            if !retain {
                return Ok(matches.map(|(key, _)| key).collect());
            }
            matches.map(|(key, root)| (key, root.clone())).collect()
        } else if retain {
            self.requests(roots, children)?
        } else {
            let referring = self.child.map_or(roots, |slot| children[slot].as_slice());
            return self
                .links(referring)
                .map(|pair| pair.map(|(key, _)| key))
                .collect();
        };
        let keys = pairs.iter().map(|&(key, _)| key).collect();
        dependencies.extend(
            pairs
                .into_iter()
                .map(|(key, root)| (self.input.as_str(), key.to_owned(), root)),
        );
        Ok(keys)
    }

    /// Collect requests before consulting the directory. Each request
    /// survives even if the target is absent or selected by many rows.
    fn requests<'a>(
        &self,
        roots: &'a [Json],
        children: &'a [Vec<Json>],
    ) -> Check<std::collections::BTreeSet<(&'a str, String)>> {
        let referring = self.child.map_or(roots, |slot| children[slot].as_slice());
        self.links(referring)
            .map(|link| link.map(|(key, owner)| (key, owner.to_owned())))
            .collect()
    }

    fn links<'a>(&self, referring: &'a [Json]) -> impl Iterator<Item = Check<(&'a str, &'a str)>> {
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
    }
}

/// A checked rooted projection with bounded PostgreSQL acquisition.
pub struct BackfillPlan {
    policy: Option<Dependencies>,
    pub(crate) candidates: std::collections::BTreeMap<String, sources::SourceRoute>,
    mapping: RootedPlan,
    domain: String,
    pub(crate) table: String,
    pub(crate) key: String,
    pub(crate) by_keys: String,
    pub(crate) first: String,
    pub(crate) after: String,
    pub(crate) rounds: Vec<Round>,
    pub(crate) concurrent_reads: usize,
    #[cfg(feature = "databases")]
    pub(crate) lookup_count: usize,
    pub(crate) documents: Vec<DocumentLookup>,
    pub(crate) max_roots: i64,
    pub(crate) source_rows: i64,
}

// Assert the binding contract at preparation, never per page.
pub(super) fn bounded(query: Select, slots: &[&str]) -> Check<String> {
    let sql = query
        .limit(param("limit"))
        .compile(Dialect::Postgres)
        .map_err(|e| e.to_string())?;
    if sql.parameters() != slots {
        return Err("unexpected backfill parameter layout".into());
    }
    Ok(sql.into_parts().0)
}

// Point refresh binds the whole page as one array.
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
            dependencies,
            concurrent_reads,
        } = serde_json::from_value(raw).map_err(|e| format!("backfill: {e}"))?;
        let concurrent_reads = concurrent_reads.unwrap_or(1);
        if !(1..=u32::MAX as u64).contains(&concurrent_reads) {
            return Err("invalid concurrent provider limit".into());
        }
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
        let mut pending = vec![Pending::default()];
        for child in &spec.children {
            let table = binding(&child.input.name)?;
            pending[0].table(
                TableRead::Children(child.input.name.clone()),
                acquisition(table, &child.input, Some(&child.owner))?,
            );
        }
        let mut documents = Vec::new();
        let mut levels = std::collections::BTreeMap::new();
        let sources = std::iter::once((None, &spec.optional)).chain(
            spec.children
                .iter()
                .enumerate()
                .map(|(i, c)| (Some(i), &c.optional)),
        );
        for (slot, optional) in sources {
            for edge in optional.iter().flatten() {
                let input = &edge.input;
                // The mapping has already admitted a topological traversal.
                // Child rows and matched optional parents each add a barrier.
                let level: usize = match &edge.parent {
                    Some(parent) => *levels.get(parent).ok_or("missing lookup parent")? + 1,
                    None => usize::from(slot.is_some()),
                };
                levels.insert(input.name.clone(), level);
                if level == pending.len() {
                    pending.push(Pending::default());
                }
                let round = &mut pending[level];
                let owner = match &edge.parent {
                    Some(parent) => {
                        &optional
                            .iter()
                            .flatten()
                            .find(|e| e.input.name == *parent)
                            .ok_or("missing lookup parent")?
                            .input
                            .key
                    }
                    None => slot.map_or(&spec.root.key, |i| &spec.children[i].owner),
                };
                let request = Lookup {
                    #[cfg(feature = "databases")]
                    downstream: optional
                        .iter()
                        .flatten()
                        .any(|next| next.parent.as_ref() == Some(&input.name)),
                    parent: edge.parent.clone(),
                    child: slot.filter(|_| edge.parent.is_none()),
                    owner: owner.clone(),
                    foreign_key: edge.foreign_key.clone(),
                    input: input.name.clone(),
                };
                if let Ok(table) = binding(&input.name) {
                    round.table(TableRead::Lookup(request), acquisition(table, input, None)?);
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
                round.documents.push(documents.len());
                documents.push(DocumentLookup {
                    request,
                    domain: source.domain.clone(),
                    collection: source.table.clone(),
                    fields,
                });
            }
        }
        // Every distinct logical input was resolved above. Counts now
        // exclude duplicates, unknown bindings and cross-provider overlap.
        if tables.len() + documents.len() != 1 + spec.children.len() + levels.len() {
            return Err("unexpected PostgreSQL bindings".into());
        }
        if mongo.as_ref().map(Vec::len) != (!documents.is_empty()).then_some(documents.len()) {
            return Err("unexpected MongoDB bindings".into());
        }
        if dependencies.is_some() && levels.is_empty() {
            return Err("dependency strategy requires optional lookups".into());
        }
        let candidates = if dependencies.as_ref().is_some_and(|p| p.delivery.is_some()) {
            sources::candidates(spec, root, &tables)?
        } else {
            Default::default()
        };
        Ok(Self {
            policy: dependencies,
            candidates,
            concurrent_reads: concurrent_reads as usize,
            #[cfg(feature = "databases")]
            lookup_count: levels.len(),
            rounds: pending
                .into_iter()
                .filter(|r| !r.tables.is_empty() || !r.documents.is_empty())
                .map(Pending::compile)
                .collect::<Check<_>>()?,
            documents,
            mapping,
            domain: root.domain.clone(),
            table: root.table.clone(),
            key,
            by_keys,
            first,
            after,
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
        self.lookup_count != 0
    }

    #[cfg(feature = "databases")]
    pub(crate) fn grouped(&self) -> bool {
        self.policy
            .as_ref()
            .is_some_and(|p| p.storage == ReverseStorage::Grouped)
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
            "dependencies":self.policy,"sourceCandidates":self.candidates,
            "concurrentReads":self.concurrent_reads,"rounds":self.rounds,"byKeys":self.by_keys,"mongodb":self.documents,"first":self.first,"after":self.after})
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
    fn propagate_only_matched_owners_and_deduplicate_converging_paths() {
        let edge = Lookup {
            downstream: false,
            child: None,
            parent: Some("units".into()),
            owner: "id".into(),
            foreign_key: "kind".into(),
            input: "kinds".into(),
        };
        let mut dependencies = vec![
            ("units", "one".into(), "A".into()),
            ("units", "two".into(), "A".into()),
            ("units", "one".into(), "B".into()),
            ("units", "absent".into(), "C".into()),
            ("other", "one".into(), "D".into()),
        ];
        let snapshot = json!({"units":[{"id":"one","kind":"x"},{"id":"two","kind":"x"}]});
        let indexed = edge
            .collect_keys(
                &[],
                &[],
                snapshot.as_object().unwrap(),
                &["kinds".into()],
                &mut dependencies,
            )
            .unwrap();
        assert_eq!(indexed.into_iter().collect::<Vec<_>>(), ["x"]);
        assert_eq!(dependencies.len(), 5);
        let keys = edge
            .collect_keys(
                &[],
                &[],
                snapshot.as_object().unwrap(),
                &[],
                &mut dependencies,
            )
            .unwrap();
        assert_eq!(keys.into_iter().collect::<Vec<_>>(), ["x"]);
        assert_eq!(
            &dependencies[5..],
            [
                ("kinds", "x".into(), "A".into()),
                ("kinds", "x".into(), "B".into()),
            ]
        );
    }

    #[test]
    fn requests_keep_shared_and_missing_owners_without_directory_rows() {
        let edge = Lookup {
            downstream: false,
            parent: None,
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
        let mut dependencies = Vec::new();
        let sources = vec![edge.input.clone()];
        let snapshot = Object::new();
        let keys = edge
            .collect_keys(&[], &children, &snapshot, &sources, &mut dependencies)
            .unwrap();
        assert_eq!(keys.into_iter().collect::<Vec<_>>(), ["missing", "shared"]);
        assert!(dependencies.is_empty());
        let mut dependencies = Vec::new();
        let edge = Lookup {
            downstream: true,
            ..edge
        };
        edge.collect_keys(&[], &children, &snapshot, &sources, &mut dependencies)
            .unwrap();
        assert_eq!(dependencies.len(), 3);
        let pairs = edge.requests(&[], &children).unwrap();
        assert_eq!(
            pairs.into_iter().collect::<Vec<_>>(),
            [
                ("missing", "A".into()),
                ("shared", "A".into()),
                ("shared", "B".into())
            ]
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
