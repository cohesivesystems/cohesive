//! Finite DTO mapping. Build each related index once per input snapshot.
//! Iterate only the driver's rows for output and failure precedence.
mod backfill;
#[cfg(feature = "databases")]
pub(crate) mod cdc;
mod migration;
#[cfg(feature = "host")]
mod sync;
pub use migration::MigrationPlan;
#[cfg(feature = "mongodb")]
pub(crate) use migration::{Cut, ROW_BYTES, ROWS, SNAPSHOT_BYTES};
#[cfg(feature = "databases")]
pub(crate) use sync::MaintenancePlan;
#[cfg(feature = "host")]
mod live;
mod update;
#[cfg(feature = "host")]
pub(crate) use super::codec::runtime::RootedImpact;
pub use backfill::BackfillPlan;
#[cfg(feature = "mongodb")]
pub(crate) use backfill::DocumentLookup;
#[cfg(feature = "databases")]
pub(crate) use backfill::TableRead;
pub use update::UpdatePlan;
#[cfg(feature = "databases")]
pub use update::Writer as MappingWriter;

pub(crate) use super::codec::PagePosition;
#[cfg(feature = "databases")]
pub(crate) use super::codec::{HttpPage, PageError};
use super::window::Window;
use super::{
    Artifact, Check, Kind, Object,
    codec::{MappingLookup, MappingSource, RootedSpec},
    model::check_target,
    strict::{self, Exact},
    valid_id, validate_path,
};
use serde_json::{Value as Json, json};
use std::collections::{HashMap, HashSet};

/// Rooted snapshot mapping admitted independently of the input data.
pub struct RootedPlan {
    spec: RootedSpec,
    pub(crate) revision: String,
    scans: Vec<super::query::sql::rooted::Scan>,
}

/// A broken relationship invalidates the whole result, including already selected rows.
pub(crate) enum Mapped {
    Rows {
        rows: Vec<Json>,
        first: Option<i64>,
        last: Option<i64>,
        more: bool,
    },
    Missing {
        relationship: String,
        reference_id: Json,
    },
}

impl Mapped {
    fn into_json(self) -> Json {
        match self {
            Self::Rows {
                rows,
                first,
                last,
                more,
            } => {
                // The snapshot and line protocols always return a complete bag.
                debug_assert!(!more && first.is_none() && last.is_none());
                Json::Object(Object::from_iter([("rows".into(), Json::Array(rows))]))
            }
            Self::Missing {
                relationship,
                reference_id,
            } => json!({"missing":{"relationship":relationship,"referenceId":reference_id}}),
        }
    }
}

impl RootedSpec {
    fn parameters(&self) -> impl Iterator<Item = &str> {
        self.lookups
            .iter()
            .filter_map(|l| l.where_eq.as_ref().map(|(arg, _)| arg.as_str()))
    }

    fn check_page(&self) -> Check<()> {
        let Some(p) = &self.page else { return Ok(()) };
        if self.sqlite.is_none() {
            return Err("HTTP pages require a live placement".into());
        }
        if p.path.is_empty()
            || p.path.ends_with('/')
            || p.path.contains("//")
            || validate_path("GET", &format!("{}/{{id}}", p.path), false).is_err()
        {
            return Err("invalid collection path".into());
        }
        let mut names = HashSet::new();
        if p.position.is_some() {
            names.insert("offset".to_owned());
        }
        let cursor = matches!(p.position, Some(PagePosition::Cursor(_)));
        if (p.position.is_some() && p.offset != "offset")
            || (cursor && p.max_offset != i32::MAX as u64)
            || (!cursor && p.invalid_cursor.is_some())
        {
            return Err("unused page settings".into());
        }
        let position = match &p.position {
            None => &p.offset,
            Some(PagePosition::Skip(n) | PagePosition::PageNumber(n) | PagePosition::Cursor(n)) => {
                n
            }
        };
        for name in [position.as_str(), &p.page_size]
            .into_iter()
            .chain(self.parameters())
        {
            if !valid_id(name) || !names.insert(name.to_ascii_lowercase()) {
                return Err("invalid or duplicate query parameter".into());
            }
        }
        if !(1..=p.max_size).contains(&p.default_size)
            || p.max_size > i32::MAX as u64
            || p.max_offset > i32::MAX as u64
        {
            return Err("invalid page bounds".into());
        }
        for error in [&p.invalid_query, &p.missing_relation]
            .into_iter()
            .chain(&p.invalid_page_size)
            .chain(&p.invalid_cursor)
        {
            if !(400..500).contains(&error.status) || !valid_id(&error.code) {
                return Err("invalid page error".into());
            }
        }
        Ok(())
    }

    pub(in crate::plan) fn inputs(&self) -> impl Iterator<Item = &MappingSource> {
        self.scoped_inputs().map(|(input, _)| input)
    }

    // A child key is local to one owner. Lookup keys remain global even
    // when the referring row is a child. Preserve the existing scan order.
    fn scoped_inputs(&self) -> impl Iterator<Item = (&MappingSource, Option<&str>)> {
        std::iter::once((&self.root, None))
            .chain(self.lookups.iter().map(|l| (&l.input, None)))
            .chain(self.optional.iter().flatten().map(|l| (&l.input, None)))
            .chain(
                self.children
                    .iter()
                    .map(|c| (&c.input, Some(c.owner.as_str()))),
            )
            .chain(
                self.children
                    .iter()
                    .flat_map(|c| c.optional.iter().flatten())
                    .map(|l| (&l.input, None)),
            )
    }
}

fn unique<'a>(names: &mut HashSet<&'a str>, name: &'a str) -> Check<()> {
    if name.is_empty() || !names.insert(name) {
        return Err(format!("empty or duplicate mapping name '{name}'"));
    }
    Ok(())
}

impl MappingSource {
    fn required(&self, name: &str, kind: Kind) -> Check<()> {
        if self.fields.resolve(name)?.1 != kind || self.nullable.iter().any(|n| n == name) {
            return Err(format!("{}: incompatible key {name}", self.name));
        }
        Ok(())
    }

    fn validate<'a>(
        &'a self,
        inputs: &mut HashSet<&'a str>,
        labels: &mut HashSet<&'a str>,
    ) -> Check<()> {
        unique(inputs, &self.name)?;
        self.fields.validate(&Default::default(), false)?;
        self.required(&self.key, Kind::Text)?;
        let mut nullable = HashSet::new();
        for field in &self.nullable {
            unique(&mut nullable, field)?;
            if self.fields.resolve(field)?.1 != Kind::Text {
                return Err("expected nullable text".into());
            }
        }
        for (name, column) in &self.columns {
            unique(labels, name)?;
            self.fields.resolve(column)?;
        }
        Ok(())
    }

    fn validate_optional<'a>(
        &self,
        edges: &'a Option<Vec<MappingLookup>>,
        placed: bool,
        inputs: &mut HashSet<&'a str>,
        fields: &mut HashSet<&'a str>,
        relationships: &mut HashSet<&'a str>,
    ) -> Check<()> {
        if let Some(edges) = edges {
            if edges.is_empty() || placed {
                return Err("unsupported optional lookup placement".into());
            }

            // A parent must be a preceding sibling in this projection. This
            // excludes cycles and prevents crossing collection boundaries.
            for (slot, edge) in edges.iter().enumerate() {
                unique(relationships, &edge.relationship)?;
                let source = match &edge.parent {
                    None => self,
                    Some(name) => {
                        &edges[..slot]
                            .iter()
                            .find(|e| e.input.name == *name)
                            .ok_or_else(|| format!("unknown or forward lookup parent {name}"))?
                            .input
                    }
                };
                if edge.where_eq.is_some()
                    || (edge.input.columns.is_empty()
                        && !edges[slot + 1..]
                            .iter()
                            .any(|e| e.parent.as_ref() == Some(&edge.input.name)))
                    || !edge.input.nullable.is_empty()
                {
                    return Err("expected unfiltered scalar lookup".into());
                }
                if source.fields.resolve(&edge.foreign_key)?.1 != Kind::Text {
                    return Err(format!(
                        "{}: incompatible key {}",
                        source.name, edge.foreign_key
                    ));
                }
                edge.input.validate(inputs, fields)?;
            }
        }
        Ok(())
    }

    fn index<'a>(&self, snapshot: &'a Object) -> Check<HashMap<&'a str, &'a Object>> {
        let mut index = HashMap::new();
        for item in self.rows(snapshot, &HashSet::new())? {
            let id = text(item, &self.key);
            if id.is_empty() || index.insert(id, item).is_some() {
                return Err(format!("{}: empty or duplicate key", self.name));
            }
        }
        Ok(index)
    }

    fn project(&self, row: Option<&Object>, out: &mut Object) {
        for (name, field) in &self.columns {
            out.insert(name.clone(), row.map_or(Json::Null, |r| r[field].clone()));
        }
    }

    fn check_row(&self, row: &Object, index: usize, references: &HashSet<&str>) -> Check<()> {
        for (field, kind) in &self.fields.0 {
            let valid = row.get(field).is_some_and(|v| match kind {
                Kind::Text => {
                    v.is_string()
                        || (v.is_null()
                            && (self.nullable.contains(field)
                                || references.contains(field.as_str())))
                }
                Kind::Integer => v.is_i64(),
                Kind::Flag => v.is_boolean(),
                _ => false,
            });
            if !valid {
                return Err(format!("{}[{index}]: invalid or absent {field}", self.name));
            }
        }
        Ok(())
    }

    // This is an input projection. A consumer may require just a subset of
    // the producer's fields. Missing and explicitly null remain distinct.
    fn rows<'a>(&self, snapshot: &'a Object, references: &HashSet<&str>) -> Check<Vec<&'a Object>> {
        let input = snapshot
            .get(&self.name)
            .and_then(Json::as_array)
            .ok_or_else(|| format!("expected array '{}'", self.name))?;
        input
            .iter()
            .enumerate()
            .map(|(i, value)| {
                let row = value
                    .as_object()
                    .ok_or_else(|| format!("{}[{i}]: expected object", self.name))?;
                self.check_row(row, i, references)?;
                Ok(row)
            })
            .collect()
    }
}

fn text<'a>(row: &'a Object, column: &str) -> &'a str {
    row[column].as_str().expect("validated required text")
}

// One index per optional edge, independent of whether its owner is a
// driver or a child. Missing rows yield null only after input validation.
struct OptionalIndex<'a> {
    edge: &'a MappingLookup,
    parent: Option<usize>,
    rows: HashMap<&'a str, &'a Object>,
}

fn index_optional<'a>(
    edges: &'a Option<Vec<MappingLookup>>,
    snapshot: &'a Object,
) -> Check<Vec<OptionalIndex<'a>>> {
    let mut slots = HashMap::new();
    let mut result = Vec::new();
    for edge in edges.iter().flatten() {
        let parent = edge
            .parent
            .as_ref()
            .map(|name| {
                slots
                    .get(name)
                    .copied()
                    .ok_or_else(|| format!("missing lookup parent {name}"))
            })
            .transpose()?;
        slots.insert(&edge.input.name, result.len());
        result.push(OptionalIndex {
            edge,
            parent,
            rows: edge.input.index(snapshot)?,
        });
    }
    Ok(result)
}

// Resolve each shared prefix once per row. A missing intermediate supplies
// null to all its descendants, even when a leaf with that ID exists.
fn project_optional<'a>(
    indexes: &[OptionalIndex<'a>],
    item: &'a Object,
    out: &mut Object,
    matches: &mut Vec<Option<&'a Object>>,
    required_for: Option<&str>,
    mut dependencies: Option<&mut Dependencies>,
) -> Check<()> {
    matches.clear();
    for OptionalIndex { edge, parent, rows } in indexes {
        let source = parent.map_or(Some(item), |slot| matches[slot]);
        let id = source.and_then(|row| row[&edge.foreign_key].as_str());
        // A future insert can resolve a previously missing optional lookup.
        if let (Some(deps), Some(key)) = (dependencies.as_deref_mut(), id) {
            deps.insert((edge.input.name.clone(), key.to_owned()));
        }
        let target = id.and_then(|key| rows.get(key).copied());
        if let Some(root) = required_for
            && target.is_none()
        {
            return Err(format!(
                "root {root}: unresolved required relationship '{}' at {:?}",
                edge.relationship, id
            ));
        }
        if id == Some("") {
            return Err(format!("{}: empty lookup key", edge.relationship));
        }
        edge.input.project(target, out);
        matches.push(target);
    }
    Ok(())
}

type Dependencies = std::collections::BTreeSet<(String, String)>;

// Preserve the hidden driver key even if it is absent from the public projection.
#[derive(Default)]
struct Trace<'a> {
    selected: Option<&'a std::collections::BTreeSet<String>>,
    roots: Vec<(String, Dependencies)>,
}

// Ordinary reads can omit unowned children and return null for missing joins.
// An offline migration must account for all children and resolve every path.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Coverage {
    Read,
    Total,
}

impl RootedPlan {
    /// Verify the artifact, exact operation identity, typed lookup keys,
    /// and uniqueness of the declared input bags and public labels.
    /// # Errors
    /// Returns a diagnostic on malformed models or unsupported layouts.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let frame = Artifact::decode(bytes)?;
        let Exact(raw) =
            serde_json::from_str(frame.model.get()).map_err(|e| format!("mapping: {e}"))?;
        let spec: RootedSpec = serde_json::from_value(raw).map_err(|e| format!("mapping: {e}"))?;
        Self::prepare(spec, frame.sha256)
    }

    fn prepare(spec: RootedSpec, revision: String) -> Check<Self> {
        check_target(&spec.target)?;
        if spec.source.is_empty() {
            return Err("missing mapping source".into());
        }
        let mut inputs = HashSet::new();
        let mut labels = HashSet::new();
        let mut names = HashSet::new();
        spec.root.validate(&mut inputs, &mut labels)?;
        for link in &spec.lookups {
            unique(&mut names, &link.relationship)?;
            if link.parent.is_some()
                || spec.root.fields.resolve(&link.foreign_key)?.1 != Kind::Text
                || link.foreign_key == spec.root.key
            {
                return Err("expected a distinct text reference".into());
            }
            link.input.validate(&mut inputs, &mut labels)?;
            if let Some((name, field)) = &link.where_eq {
                unique(&mut inputs, name)?;
                if link.input.fields.resolve(field)?.1 != Kind::Text {
                    return Err(format!("expected text comparison on {field}"));
                }
            }
        }
        let placed = spec.sqlite.is_some() || spec.page.is_some();
        spec.root.validate_optional(
            &spec.optional,
            placed,
            &mut inputs,
            &mut labels,
            &mut names,
        )?;
        for child in &spec.children {
            unique(&mut labels, &child.label)?;
            let mut fields = HashSet::new();
            child.input.validate(&mut inputs, &mut fields)?;
            child.input.validate_optional(
                &child.optional,
                placed,
                &mut inputs,
                &mut fields,
                &mut HashSet::new(),
            )?;
            child.input.required(&child.owner, Kind::Text)?;
            if let Some(sequence) = &child.sequence {
                child.input.required(sequence, Kind::Integer)?;
            }
        }
        spec.check_page()?;
        let scans = super::query::sql::rooted::prepare(&spec)?;
        Ok(Self {
            spec,
            scans,
            revision,
        })
    }

    /// Inspect the physical read boundaries without opening a database.
    /// Each statement is one snapshot. Filters and projections execute locally.
    pub fn explain(&self) -> Json {
        let inputs: Vec<_> = self.spec.inputs().collect();
        let statements: Vec<_> = self
            .scans
            .iter()
            .map(|s| {
                json!({
                    "domain": s.domain, "sql": s.sql,
                    "inputs": s.slots.iter().map(|&i| &inputs[i].name).collect::<Vec<_>>()
                })
            })
            .collect();
        json!({"target":self.spec.target,"source":self.spec.source,"sqlite":self.spec.sqlite,
            "statements":statements,"evaluation":"local", "revision": self.revision,
            "page": self.spec.page, "textParameters": self.spec.parameters().collect::<Vec<_>>()})
    }

    fn is_argument(&self, key: &str) -> bool {
        self.spec.parameters().any(|name| name == key)
    }

    #[cfg(feature = "databases")]
    pub(crate) fn page(&self) -> Option<&HttpPage> {
        self.spec.page.as_ref()
    }

    #[cfg(feature = "databases")]
    pub(crate) fn parameters(&self) -> impl Iterator<Item = &str> {
        self.spec.parameters()
    }

    fn arguments<'a>(&self, values: &'a Object) -> Check<Vec<Option<&'a str>>> {
        self.spec
            .lookups
            .iter()
            .map(|link| {
                let Some((arg, _)) = &link.where_eq else {
                    return Ok(None);
                };
                match values.get(arg) {
                    None | Some(Json::Null) => Ok(None),
                    Some(Json::String(s)) => Ok(Some(s.as_str())),
                    _ => Err(format!("expected nullable text for {arg}")),
                }
            })
            .collect()
    }

    /// Map one independent JSON snapshot, preserving root order and all
    /// child occurrences. Named filter arguments sit alongside the input
    /// arrays. Missing or null disables a filter. Empty text is a value.
    /// A failed relation returns no partial result.
    /// # Errors
    /// Invalid JSON, duplicate identities and malformed rows fail the request.
    pub fn execute(&self, bytes: &[u8]) -> Check<Json> {
        let snapshot: Object =
            strict::request_object(bytes).map_err(|e| format!("mapping input: {e}"))?;
        let args = self.arguments(&snapshot)?;
        if snapshot
            .keys()
            .any(|k| !self.spec.inputs().any(|i| &i.name == k) && !self.is_argument(k))
        {
            return Err("unexpected mapping inputs".into());
        }
        self.evaluate(&snapshot, &args, Window::all(), &[])
            .map(Mapped::into_json)
    }

    fn evaluate(
        &self,
        snapshot: &Object,
        args: &[Option<&str>],
        window: Window<i64>,
        ordinals: &[i64],
    ) -> Check<Mapped> {
        self.project(snapshot, args, window, ordinals, Coverage::Read, None)
    }

    fn project(
        &self,
        snapshot: &Object,
        args: &[Option<&str>],
        mut window: Window<i64>,
        ordinals: &[i64],
        coverage: Coverage,
        mut trace: Option<&mut Trace<'_>>,
    ) -> Check<Mapped> {
        let spec = &self.spec;
        let refs = spec
            .lookups
            .iter()
            .map(|l| l.foreign_key.as_str())
            .collect();
        let roots = spec.root.rows(snapshot, &refs)?;
        let mut seen = HashSet::new();
        for row in &roots {
            unique(&mut seen, text(row, &spec.root.key))?;
        }
        let mut indexes = Vec::new();
        for link in &spec.lookups {
            indexes.push(link.input.index(snapshot)?);
        }
        let root_optional = index_optional(&spec.optional, snapshot)?;
        let mut groups = Vec::new();
        for child in &spec.children {
            let mut owners: HashMap<_, Vec<_>> = HashMap::new();
            let mut ids = HashSet::new();
            for item in child.input.rows(snapshot, &HashSet::new())? {
                let owner = text(item, &child.owner);
                let key = text(item, &child.input.key);
                if key.is_empty() || !ids.insert((owner, key)) {
                    return Err(format!("{}: empty or duplicate child key", child.label));
                }
                if seen.contains(owner) {
                    owners.entry(owner).or_default().push(item);
                } else if coverage == Coverage::Total {
                    return Err(format!("{}: unknown owner {owner} for {key}", child.label));
                }
            }
            for items in owners.values_mut() {
                items.sort_by(|a, b| {
                    let sequence =
                        |row: &Object| child.sequence.as_ref().and_then(|s| row[s].as_i64());
                    sequence(a).cmp(&sequence(b)).then_with(|| {
                        super::ordinal(text(a, &child.input.key), text(b, &child.input.key))
                    })
                });
            }
            let optional = index_optional(&child.optional, snapshot)?;
            groups.push((owners, optional));
        }
        let mut results = Vec::with_capacity(roots.len().min(window.limit));
        let (mut first, mut last, mut more) = (None, None, false);
        let mut matches = Vec::with_capacity(indexes.len());
        for (index, root) in roots.into_iter().enumerate() {
            let root_key = text(root, &spec.root.key);
            if trace
                .as_ref()
                .and_then(|t| t.selected)
                .is_some_and(|keys| !keys.contains(root_key))
            {
                continue;
            }
            matches.clear();
            // An excluded root still owes every required reference. Resolve
            // even the lookups following the one that supplies the filter.
            for (link, index) in spec.lookups.iter().zip(&indexes) {
                let reference = &root[&link.foreign_key];
                let item = reference
                    .as_str()
                    .filter(|k| !k.trim().is_empty())
                    .and_then(|k| index.get(k))
                    .copied();
                if item.is_none()
                    && !(reference.is_null() && spec.root.nullable.contains(&link.foreign_key))
                {
                    return Ok(Mapped::Missing {
                        relationship: link.relationship.clone(),
                        reference_id: reference.clone(),
                    });
                }
                matches.push(item);
            }
            if spec
                .lookups
                .iter()
                .zip(&matches)
                .zip(args)
                .any(|((link, item), arg)| match (&link.where_eq, arg) {
                    (Some((_, field)), Some(wanted)) => {
                        item.and_then(|r| r[field].as_str()) != Some(*wanted)
                    }
                    _ => false,
                })
            {
                continue;
            }
            // Count only matches. Keep checking references after the last page row.
            let ordinal = ordinals.get(index).copied();
            if window.skip(|key| ordinal.expect("live keyset ordinal").cmp(key)) {
                continue;
            }
            if results.len() == window.limit {
                more = true;
                continue;
            }
            if results.is_empty() {
                first = ordinal;
            }
            last = ordinal;
            let mut row = Object::new();
            spec.root.project(Some(root), &mut row);
            for (link, item) in spec.lookups.iter().zip(&matches) {
                link.input.project(*item, &mut row);
            }
            // Reuse the scratch slots across every root and child in this snapshot.
            let required = (coverage == Coverage::Total).then_some(root_key);
            let mut dependencies = trace.as_ref().map(|_| Dependencies::new());
            project_optional(
                &root_optional,
                root,
                &mut row,
                &mut matches,
                required,
                dependencies.as_mut(),
            )?;
            for (child, (owners, optional)) in spec.children.iter().zip(&groups) {
                let items = owners
                    .get(text(root, &spec.root.key))
                    .into_iter()
                    .flatten()
                    .map(|item| {
                        let mut out = Object::new();
                        child.input.project(Some(item), &mut out);
                        project_optional(
                            optional,
                            item,
                            &mut out,
                            &mut matches,
                            required,
                            dependencies.as_mut(),
                        )?;
                        Ok(Json::Object(out))
                    })
                    .collect::<Check<Vec<_>>>()?;
                row.insert(child.label.clone(), Json::Array(items));
            }
            if let (Some(trace), Some(deps)) = (trace.as_deref_mut(), dependencies) {
                trace.roots.push((root_key.to_owned(), deps));
            }
            results.push(Json::Object(row));
        }
        Ok(Mapped::Rows {
            rows: results,
            first,
            last,
            more,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn model() -> Json {
        serde_json::from_str(include_str!("rooted_vector.json")).unwrap()
    }

    fn load(spec: Json) -> Check<RootedPlan> {
        let artifact = crate::package(&spec.to_string())?;
        RootedPlan::load(artifact.as_bytes())
    }

    #[test]
    fn backfill_keeps_independent_collections_and_rejects_unbound_inputs() {
        let mut build = json!({"mapping":model(),"maxRoots":1,"sourceRows":2,
            "tables":[{"input":"roots","domain":"db","table":"roots","rename":[]},
                      {"input":"children","domain":"db","table":"items","rename":[]}]});
        let load = |model: &Json| {
            BackfillPlan::load(crate::package(&model.to_string()).unwrap().as_bytes())
        };
        assert!(load(&build).is_err());
        build["mapping"]["lookups"] = json!([]);
        let mut second = build["mapping"]["children"][0].clone();
        second["label"] = json!("extras");
        second["input"]["name"] = json!("extras");
        build["mapping"]["children"]
            .as_array_mut()
            .unwrap()
            .push(second);
        assert!(load(&build).is_err());
        build["tables"].as_array_mut().unwrap().push(
            json!({"input":"extras","domain":"db","table":"extras","rename":[["fk","owner"]]}),
        );
        let plan = load(&build).unwrap();
        assert_eq!(plan.rounds.len(), 1);
        assert_eq!(plan.rounds[0].tables.len(), 2);
        let sql = plan.rounds[0].postgres.as_ref().unwrap();
        let (first, second) = sql.split_once(" UNION ALL ").unwrap();
        assert!(first.contains("ANY($1) LIMIT $2"));
        assert!(second.contains("owner") && second.contains("ANY($3) LIMIT $4"));
        for invalid in [0, 1u64 << 32] {
            build["concurrentReads"] = json!(invalid);
            assert!(load(&build).is_err());
        }
        #[cfg(feature = "host")]
        {
            // The second collection still routes via its logical owner field.
            let change = br#"{"input":"extras","before":{"id":"a","fk":"Z","n":1},
                              "after":{"id":"a","fk":"A","n":2}}"#;
            assert_eq!(plan.affected(change).unwrap(), ["Z", "A"]);
            assert!(
                plan.affected(br#"{"input":"extras","after":{"id":"a","owner":"A","n":2}}"#)
                    .is_err()
            );
            assert!(plan.by_keys.contains("= ANY($1)"));
        }
    }

    #[test]
    fn validate_keys_labels_types_and_input_ownership_at_admission() {
        for (pointer, value) in [
            ("/root/nullable", json!(["id"])),
            ("/lookups/0/foreignKey", json!("id")),
            ("/children/0/label", json!("key")),
            ("/children/0/input/name", json!("links")),
            ("/children/0/input/nullable", json!(["fk"])),
            ("/children/0/sequence", json!("fk")),
        ] {
            let mut spec = model();
            *spec.pointer_mut(pointer).unwrap() = value;
            assert!(load(spec).is_err(), "{pointer}");
        }
    }

    #[test]
    fn a_non_matching_root_still_owes_its_later_references() {
        let mut spec = model();
        spec["root"]["fields"]
            .as_array_mut()
            .unwrap()
            .push(json!(["other", "text"]));
        spec["lookups"][0]["whereEq"] = json!(["wanted", "value"]);
        spec["lookups"].as_array_mut().unwrap().push(json!({
            "relationship":"second","foreignKey":"other",
            "input":{"name":"seconds","key":"id","fields":[["id","text"]],
              "nullable":[],"columns":[["secondKey","id"]]}
        }));
        let plan = load(spec).unwrap();
        let request = json!({"roots":[{"id":"A","ref":"x","other":"y"},{"id":"B","ref":"z","other":"missing"}],
            "links":[{"id":"x","value":"West"},{"id":"z","value":"East"}],"seconds":[{"id":"y"}],
            "children":[], "wanted":"West"});
        assert_eq!(
            plan.execute(request.to_string().as_bytes()).unwrap(),
            json!({"missing":{"relationship":"second","referenceId":"missing"}})
        );
    }

    #[test]
    fn nullable_links_do_not_hide_broken_keys_or_publish_partial_rows() {
        let plan = load(model()).unwrap();
        let mut input = json!({"roots":[{"id":"B","ref":null},{"id":"A","ref":"a"}],
            "links":[{"id":"a","value":"ok"}],"children":[
                {"id":"a","fk":"A","n":1},{"id":"a","fk":"B","n":-1},
                {"id":"x","fk":"outside","n":0},
                {"id":"\u{e000}","fk":"B","n":0},{"id":"𐀀","fk":"B","n":0}]});
        let run = |snapshot: &Json| plan.execute(snapshot.to_string().as_bytes());
        assert_eq!(
            run(&input).unwrap(),
            json!({"rows":[
                {"key":"B","label":null,"items":[{"item":"a"},{"item":"𐀀"},{"item":"\u{e000}"}]},
                {"key":"A","label":"ok","items":[{"item":"a"}]}
            ]})
        );
        for key in ["unknown", "", " "] {
            input["roots"][1]["ref"] = json!(key);
            assert_eq!(
                run(&input).unwrap(),
                json!({"missing":{"relationship":"link","referenceId":key}})
            );
        }
        input["roots"][1]["ref"] = json!("a");
        for source in ["roots", "links", "children"] {
            let mut duplicate = input.clone();
            duplicate[source]
                .as_array_mut()
                .unwrap()
                .push(input[source][0].clone());
            assert!(run(&duplicate).is_err());
        }
        input["roots"][0].as_object_mut().unwrap().remove("ref");
        assert!(run(&input).is_err());
    }
}
