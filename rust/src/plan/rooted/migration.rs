//! A closed, finite projection. Pin the logical mapping separately from
//! placement. Neither a checkpoint nor the candidate is a source of truth.
use super::{
    Artifact, Check, Coverage, Exact, Json, Kind, Mapped, Object, RootedPlan, Window, backfill,
    check_target, json, text,
};
use crate::plan::codec::{
    MappingLookup, MappingSource, MigrationIdentity, MigrationPin, Shape, Target,
};
use crate::plan::{
    codec::{MigrationSpec, SchemaMapping},
    fingerprint,
    query::sql::rooted,
};
use std::collections::BTreeMap;

pub(crate) const ROWS: usize = 1000;
pub(crate) const ROW_BYTES: usize = 4096;
pub(crate) const SNAPSHOT_BYTES: usize = 16 * 1024 * 1024;

#[derive(serde::Serialize)]
pub(crate) struct Scan {
    pub input: String,
    pub table: String,
    pub keys: Vec<String>,
    pub columns: Vec<(String, &'static str)>,
    pub sql: String,
}

/// An admitted schema mapping for a private materialization. A subscription
/// can maintain the candidate without changing application write authority.
pub struct MigrationPlan {
    extents: Vec<Extent>,
    revision: String,
    mapping: String,
    source_schema: Target,
    source: String,
    destination: String,
    pub(crate) page_size: usize,
    pub(crate) scans: Vec<Scan>,
}

/// A deterministic, completely checked transfer. Keep no borrowed database
/// handles across a checkpoint. Re-observation must reproduce this exact cut.
pub(crate) struct Cut {
    pub pin: MigrationPin,
    pub rows: BTreeMap<String, BTreeMap<String, Json>>,
}

#[cfg(feature = "mongodb")]
impl Cut {
    pub(crate) fn len(&self) -> usize {
        self.pin.documents as usize
    }

    pub(crate) fn iter(&self) -> impl Iterator<Item = ((&str, &str), &Json)> {
        self.rows.iter().flat_map(|(id, rows)| {
            rows.iter()
                .map(move |(key, row)| ((id.as_str(), key.as_str()), row))
        })
    }

    pub(crate) fn status(self, generation: String, completed: usize) -> Json {
        json!(crate::plan::codec::MigrationStatus {
            generation,
            verified: completed == self.len(),
            pin: self.pin,
            completed: completed as u64,
        })
    }
}

pub(crate) struct Extent {
    relation: RootedPlan,
    target: Target,
    key: String,
    identity: MigrationIdentity,
    fields: Shape,
}

fn valid_label(label: &str) -> Check<()> {
    if label.starts_with('$') || label.contains(['.', '\0']) {
        return Err(format!("invalid destination field {label}"));
    }
    Ok(())
}

// RootedPlan has already proved that projected labels are unique per record.
fn check_columns(
    fields: &Shape,
    root: &MappingSource,
    joins: &Option<Vec<MappingLookup>>,
    collections: usize,
) -> Check<()> {
    let mut count = collections;
    for input in std::iter::once(root).chain(joins.iter().flatten().map(|j| &j.input)) {
        for (label, field) in &input.columns {
            valid_label(label)?;
            if input.fields.resolve(field)?.1 != fields.resolve(label)?.1 {
                return Err(format!("incompatible destination field {label}"));
            }
            count += 1;
        }
    }
    if count != fields.0.len() {
        return Err("incomplete destination projection".into());
    }
    Ok(())
}

impl Extent {
    fn validate(&self) -> Check<()> {
        let q = &self.relation.spec;
        if !q.lookups.is_empty()
            || q.sqlite.is_some()
            || q.page.is_some()
            || q.inputs().any(|i| !i.nullable.is_empty())
        {
            return Err("expected unfiltered migration over required inputs".into());
        }
        self.fields.validate(&Default::default(), true)?;
        if self.fields.resolve(&self.key)?.1 != Kind::Text
            || (self.identity == MigrationIdentity::Preserve
                && !q
                    .root
                    .columns
                    .iter()
                    .any(|(label, column)| label == &self.key && column == &q.root.key))
        {
            return Err("invalid migration identity".into());
        }
        check_columns(&self.fields, &q.root, &q.optional, q.children.len())?;
        for child in &q.children {
            valid_label(&child.label)?;
            let Kind::Collection(items) = self.fields.resolve(&child.label)?.1 else {
                return Err(format!("expected collection {}", child.label));
            };
            if !child
                .input
                .columns
                .iter()
                .any(|(_, col)| col == &child.input.key)
            {
                return Err(format!("{}: missing child identity", child.label));
            }
            check_columns(&items, &child.input, &child.optional, 0)?;
        }
        Ok(())
    }

    fn project(&self, snapshot: &Object, bytes: &mut usize) -> Check<BTreeMap<String, Json>> {
        let Mapped::Rows { rows, .. } =
            self.relation
                .project(snapshot, &[], Window::all(), &[], Coverage::Total, None)?
        else {
            return Err("incomplete migration join".into());
        };
        let mut distinct = BTreeMap::new();
        for value in rows {
            contribute(&mut distinct, &self.key, value, bytes)?;
        }
        Ok(distinct)
    }
}

// Regroup after projection so a page may replace every contributor to a key
// without observing an intermediate, conflicting value.
pub(super) fn contribute(
    distinct: &mut BTreeMap<String, Json>,
    field: &str,
    value: Json,
    bytes: &mut usize,
) -> Check<()> {
    let key = value[field].as_str().ok_or("expected text identity")?;
    let size = value.to_string().len();
    if key.trim_ascii().is_empty() || size > ROW_BYTES {
        return Err(format!("blank identity or oversize destination row {key}"));
    }
    if let Some(prior) = distinct.get(key) {
        if prior != &value {
            return Err(format!("conflicting identity {key}"));
        }
    } else {
        // Stop accumulating destinations early. The final serialized check
        // below includes map keys, empty extents and JSON framing as well.
        *bytes += size;
        if *bytes > SNAPSHOT_BYTES {
            return Err("migration projection too large".into());
        }
        distinct.insert(key.to_owned(), value);
    }

    Ok(())
}

// One logical source can supply different selections in several projections.
// Its row shape and key scope must still describe the same physical scan.
fn inputs(extents: &[Extent]) -> Check<BTreeMap<&str, (&MappingSource, Option<&str>)>> {
    let mut sources = BTreeMap::new();
    for extent in extents {
        let q = &extent.relation.spec;
        for input in q.inputs() {
            let owner = q
                .children
                .iter()
                .find(|c| c.input.name == input.name)
                .map(|c| c.owner.as_str());
            if let Some((prior, scope)) = sources.insert(input.name.as_str(), (input, owner))
                && (scope != owner || prior.key != input.key || prior.fields != input.fields)
            {
                return Err(format!("conflicting migration input {}", input.name));
            }
        }
    }
    Ok(sources)
}

pub(super) fn check_rows(input: &MappingSource, rows: &[Json]) -> Check<()> {
    if rows.len() > ROWS {
        return Err("migration row limit exceeded".into());
    }
    for (i, row) in rows.iter().enumerate() {
        let obj = row.as_object().ok_or("expected migration record")?;
        input.check_row(obj, i, &Default::default())?;
        if obj.len() != input.fields.0.len()
            || text(obj, &input.key).trim_ascii().is_empty()
            || row.to_string().len() > ROW_BYTES
        {
            return Err(format!(
                "{}[{i}]: invalid key, layout or row size",
                input.name
            ));
        }
    }
    Ok(())
}

// Offline acquisition and continuous maintenance admit exactly the same
// projection contracts. Table bindings and write batches belong only to the former.
fn prepare(mappings: Vec<SchemaMapping>, revision: &str) -> Check<(Vec<Extent>, Target)> {
    let source_schema = mappings
        .first()
        .ok_or("missing destination extent")?
        .source_schema
        .clone();
    let mut extents: Vec<Extent> = Vec::new();
    for m in mappings {
        for target in [&m.source_schema, &m.target_schema, &m.projection.target] {
            check_target(target)?;
            if target.id.trim_ascii().is_empty() || target.id.contains('\0') {
                return Err("invalid migration reference".into());
            }
        }
        if m.source_schema != source_schema
            || extents.iter().any(|e| {
                e.target.id == m.target_schema.id
                    || e.relation.spec.target.id == m.projection.target.id
            })
        {
            return Err("mixed source revisions or duplicate destination or mapping".into());
        }
        let extent = Extent {
            relation: RootedPlan::prepare(m.projection, revision.to_owned())?,
            target: m.target_schema,
            key: m.key,
            identity: m.identity,
            fields: m.fields,
        };
        extent
            .validate()
            .map_err(|e| format!("{}: {e}", extent.target.id))?;
        extents.push(extent);
    }
    Ok((extents, source_schema))
}

#[cfg(feature = "databases")]
pub(super) fn retained(
    mappings: Vec<SchemaMapping>,
    revision: &str,
) -> Check<(Vec<Extent>, Target)> {
    let (extents, catalog) = prepare(mappings, revision)?;
    inputs(&extents)?;
    Ok((extents, catalog))
}

#[cfg(feature = "host")]
pub(super) fn program(extents: &[Extent]) -> super::sync::Program<'_> {
    super::sync::Program(
        extents
            .iter()
            .map(|e| super::sync::Branch::migration(&e.relation, &e.target.id, &e.key))
            .collect(),
    )
}

impl MigrationPlan {
    /// Resolve input names, required paths, identity and target coverage before I/O.
    /// # Errors
    /// Rejects malformed artifacts, partial placements and unsupported projections.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let frame = Artifact::decode(bytes)?;
        let Exact(raw) = serde_json::from_str(frame.model.get()).map_err(|e| e.to_string())?;
        let spec: MigrationSpec =
            serde_json::from_value(raw).map_err(|e| format!("migration: {e}"))?;
        // Offline cut comparison excludes authoring locations. A subscription
        // instead pins the complete maintenance graph, including provenance.
        let semantic = spec
            .mappings
            .iter()
            .map(|m| {
                let mut logical = json!(m);
                logical["projection"]["source"] = Json::Null;
                logical
            })
            .collect();
        let mapping = fingerprint(&Json::Array(semantic).to_string());
        let (extents, source_schema) = prepare(spec.mappings, &frame.sha256)?;
        let destination = spec.mongo;
        let source = spec
            .postgres
            .first()
            .ok_or("missing migration source")?
            .domain
            .clone();
        let sources = inputs(&extents)?;
        if !(1..=100).contains(&spec.page_size)
            || spec.postgres.len() != sources.len()
            || !super::valid_id(&destination)
            || !super::valid_id(&source)
            || source == destination
        {
            return Err("invalid migration placement or page size".into());
        }
        let mut scans = vec![];
        for (name, (input, owner)) in sources {
            let table = spec
                .postgres
                .iter()
                .find(|t| t.input == name && t.domain == source)
                .ok_or_else(|| format!("missing single-snapshot input {name}"))?;
            let (key, query, physical) = rooted::acquisition_columns(table, input, None)?;
            let mut keys = vec![];
            if let Some(owner) = owner {
                keys.push(physical[input.fields.resolve(owner)?.0].clone());
            }
            keys.push(key);
            let columns = physical
                .into_iter()
                .zip(&input.fields.0)
                .map(|(name, (_, kind))| {
                    Ok((
                        name,
                        match kind {
                            Kind::Text => "text",
                            Kind::Integer => "int8",
                            Kind::Flag => "bool",
                            _ => return Err("expected scalar migration fields".to_owned()),
                        },
                    ))
                })
                .collect::<Check<Vec<_>>>()?;
            scans.push(Scan {
                input: name.to_owned(),
                table: table.table.clone(),
                keys,
                columns,
                sql: backfill::bounded(query, &["limit"])?,
            });
        }
        Ok(Self {
            extents,
            revision: frame.sha256,
            source_schema,
            mapping,
            source,
            destination,
            page_size: spec.page_size as usize,
            scans,
        })
    }

    /// Named source and destination resources. Credentials are supplied at runtime.
    pub fn resources(&self) -> (&str, &str) {
        (&self.source, &self.destination)
    }

    /// Inspect each projection and its identity policy alongside the shared scans.
    pub fn explain(&self) -> Json {
        let extents: Vec<_> = self
            .extents
            .iter()
            .map(|e| {
                json!({
            "targetSchema":e.target,"key":e.key,"identity":e.identity,"fields":e.fields,
            "projection":e.relation.spec})
            })
            .collect();
        json!({"mapping":self.mapping, "plan":self.revision, "extents":extents,
            "sourceSchema":self.source_schema,
            "postgres":self.source,"scans":self.scans,"mongo":self.destination,"pageSize":self.page_size,
            "maxRowsPerInput":ROWS,"maxRowBytes":ROW_BYTES,"maxSnapshotBytes":SNAPSHOT_BYTES,
            "maintenance":"offline","authority":"source"})
    }

    /// Maintain every destination in one bounded local replay.
    /// # Errors
    /// A failed join, conflicting contribution or invalid page rejects the replay.
    #[cfg(feature = "host")]
    pub fn replay(&self, bytes: &[u8]) -> Check<Json> {
        self.maintenance().replay(bytes)
    }

    #[cfg(feature = "host")]
    pub(crate) fn maintenance(&self) -> super::sync::Program<'_> {
        program(&self.extents)
    }

    /// Evaluate a complete input locally with the same checks as a live transfer.
    /// # Errors
    /// A duplicate, dangling reference, incomplete scope or budget failure rejects the entire input.
    pub fn preview(&self, bytes: &[u8]) -> Check<Json> {
        let Exact(value) = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
        let Json::Object(input) = value else {
            return Err("expected snapshot".into());
        };
        let cut = self.capture(input)?;
        if let [extent] = self.extents.as_slice() {
            return Ok(json!({"pin":cut.pin,"rows":cut.rows[&extent.target.id]}));
        }
        Ok(json!({"pin":cut.pin,"extents":cut.rows}))
    }

    pub(crate) fn capture(&self, mut snapshot: Object) -> Check<Cut> {
        if snapshot.len() != self.scans.len() {
            return Err("incomplete migration scope".into());
        }
        for (_, (input, owner)) in inputs(&self.extents)? {
            let rows = snapshot
                .get_mut(&input.name)
                .and_then(Json::as_array_mut)
                .ok_or_else(|| format!("missing input {}", input.name))?;
            check_rows(input, rows)?;
            rows.sort_unstable_by(|a, b| {
                owner
                    .map(|o| a[o].as_str().cmp(&b[o].as_str()))
                    .unwrap_or(std::cmp::Ordering::Equal)
                    .then_with(|| a[&input.key].as_str().cmp(&b[&input.key].as_str()))
            });
        }
        let serialized = serde_json::to_string(&snapshot).map_err(|e| e.to_string())?;
        if serialized.len() > SNAPSHOT_BYTES {
            return Err("migration snapshot too large".into());
        }
        let mut rows = BTreeMap::new();
        let mut bytes = 0;
        for e in &self.extents {
            let values = e
                .project(&snapshot, &mut bytes)
                .map_err(|reason| format!("{}: {reason}", e.target.id))?;
            rows.insert(e.target.id.clone(), values);
        }
        let projection = serde_json::to_string(&rows).map_err(|e| e.to_string())?;
        if projection.len() > SNAPSHOT_BYTES {
            return Err("migration projection too large".into());
        }
        let pin = MigrationPin {
            mapping: self.mapping.clone(),
            plan: self.revision.clone(),
            cut: fingerprint(&serialized),
            projection: fingerprint(&projection),
            documents: rows.values().map(BTreeMap::len).sum::<usize>() as u64,
            page_size: self.page_size as u64,
        };
        Ok(Cut { pin, rows })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // Small identity migration with a renamed key. Real multi-hop plans
    // are compared to the Lean oracle in examples/migration.py.
    fn model() -> Json {
        json!({
            "mappings":[{
                "identity":"preserve",
                "sourceSchema":{"id":"orders","revision":1},
                "targetSchema":{"id":"orders","revision":2},
                "fields":[["orderId","text"],["qty","integer"],["open","flag"]],
                "key":"orderId",
                "projection":{
                    "target":{"id":"upgrade","revision":1},"source":"test:1",
                    "root":{"name":"orders","key":"id","nullable":[],
                        "fields":[["id","text"],["qty","integer"],["open","flag"]],
                        "columns":[["orderId","id"],["qty","qty"],["open","open"]]},
                    "lookups":[], "children":[]
                }
            }],
            "postgres":[{"input":"orders","table":"orders","domain":"pg","rename":[]}],
            "mongo":"db", "pageSize":2
        })
    }

    fn admit(spec: &Json) -> Check<MigrationPlan> {
        MigrationPlan::load(crate::package(&spec.to_string())?.as_bytes())
    }

    #[cfg(feature = "databases")]
    #[test]
    fn admit_only_complete_subscription_deployments_before_connecting() {
        let deployment = json!({
            "subscription": {
                "target":{"id":"orders-1","revision":1}, "source":"sales_v4",
                "settlement":"explicit","maintain":{"migration":model()["mappings"]}
            },
            "placement":{"source":{"postgres":"events"},"publication":{"postgres":"warehouse"}}
        });
        let load = |value: &Json| {
            crate::PostgresSubscription::load(
                crate::package(&value.to_string()).unwrap().as_bytes(),
            )
        };
        assert_eq!(
            load(&deployment).unwrap().resources(),
            (vec!["events"], "warehouse")
        );
        for (path, value) in [
            ("/subscription/target/id", json!("")),
            ("/subscription/target/revision", json!(0)),
            ("/subscription/source", json!("a".repeat(129))),
            ("/placement/source/postgres", json!("postgres://localhost")),
            ("/placement/publication", json!({"mongo":"unsafe"})),
            ("/subscription/settlement", json!("bestEffort")),
            ("/subscription/maintain", json!({})),
            ("/subscription/maintain/migration", json!([])),
            ("/subscription/maintain/migration/0/key", json!("qty")),
            (
                "/subscription/maintain/migration/0/projection/target/revision",
                json!(0),
            ),
        ] {
            let mut invalid = deployment.clone();
            *invalid.pointer_mut(path).unwrap() = value;
            assert!(load(&invalid).is_err(), "{path}");
        }
        assert!(load(&model()).is_err());

        let demand = |guarantees: Json, capacity: u64| {
            json!({
                "guarantees":guarantees, "minPageCapacity":capacity, "minRetentionMs":0
            })
        };
        let mut retained = deployment.clone();
        retained["subscription"]["requirements"] = demand(json!(["retainedStart"]), 100);
        assert!(load(&retained).is_ok());
        retained["subscription"]["requirements"] = demand(json!(["transactionAligned"]), 1);
        assert!(matches!(load(&retained), Err(msg) if msg.contains("feed.guaranteeUnavailable")));
        retained["subscription"]["requirements"] = demand(json!([]), 1);
        assert!(matches!(load(&retained), Err(msg) if msg == "omit default feed requirements"));
        retained["subscription"]["requirements"] = demand(json!(["inputOrder", "deletes"]), 1);
        assert!(matches!(load(&retained), Err(msg) if msg.contains("canonical order")));
        for invalid in [
            demand(json!([]), 0),
            demand(json!([]), 101),
            demand(json!(["inputOrder", "inputOrder"]), 1),
            demand(json!(["unsupported"]), 1),
            json!(null),
        ] {
            retained["subscription"]["requirements"] = invalid;
            assert!(load(&retained).is_err());
        }
        let mut feeds = deployment;
        let table = &model()["postgres"][0];
        let profile: Json = serde_json::from_str(crate::plan::runtime::PGOUTPUT_PROFILE).unwrap();
        let settings = json!({"publication":"orders_pub","slot":"order_slot"});
        let binding = json!({"id":"changes","provider":{"mapping":table,"adapter":{"profile":profile,"settings":settings}}});
        feeds["placement"]["source"] = json!({"feeds":[binding]});
        let mut collision = feeds.clone();
        collision["subscription"]["settlement"] = json!("cursor");
        let mongo: Json = serde_json::from_str(crate::plan::runtime::MONGO_PROFILE).unwrap();
        collision["placement"]["source"]["feeds"][0]["provider"]["adapter"] =
            json!({"profile":mongo,"settings":{}});
        collision["placement"]["publication"] = json!({"postgres":"pg"});
        #[cfg(feature = "mongodb")]
        assert!(matches!(load(&collision), Err(msg) if msg.contains("mixed feed providers")));
        #[cfg(not(feature = "mongodb"))]
        assert!(matches!(load(&collision), Err(msg) if msg.contains("unavailable adapter")));
        assert_eq!(load(&feeds).unwrap().resources(), (vec!["pg"], "warehouse"));
        let mut aligned = feeds.clone();
        aligned["subscription"]["requirements"] = demand(json!(["transactionAligned"]), 100);
        assert!(load(&aligned).is_ok());
        aligned["subscription"]["requirements"]["minRetentionMs"] = json!(1);
        assert!(
            matches!(load(&aligned), Err(msg) if msg.contains("feed.limitUnavailable retentionMs"))
        );
        aligned["placement"]["source"]["feeds"][0]["provider"]["adapter"]["profile"]["capabilities"]
            ["delivery"]["retentionMs"] = json!(1);
        assert!(matches!(load(&aligned), Err(msg) if msg.contains("capabilities differ")));
        for (path, value) in [
            ("/subscription/settlement", json!("cursor")),
            ("/subscription/settlement", json!({"selected":["missing"]})),
            (
                "/subscription/settlement",
                json!({"selected":["orders","orders"]}),
            ),
            ("/placement/source/feeds", json!([])),
            (
                "/placement/source/feeds/0/provider/adapter/profile/family/revision",
                json!(1),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/profile/provider/revision",
                json!(2),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/profile/schema/revision",
                json!(2),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/profile/capabilities/resourceKind",
                json!("other"),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/settings",
                json!({"slot":"s","publication":"p","extra":true}),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/settings",
                json!([]),
            ),
            ("/placement/source/feeds/0/id", json!("bad/id")),
            ("/placement/source/feeds/0/id", json!("x".repeat(129))),
            (
                "/placement/source/feeds/0/provider",
                json!({"unknown":table}),
            ),
            ("/placement/source", json!({"native":[binding["provider"]]})),
            ("/placement/source/feeds", json!([binding, binding])),
            (
                "/placement/source/feeds/0/provider/mapping/input",
                json!("unknown"),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/settings/publication",
                json!("a,b"),
            ),
            (
                "/placement/source/feeds/0/provider/adapter/settings/slot",
                json!("a".repeat(64)),
            ),
        ] {
            let mut invalid = feeds.clone();
            *invalid.pointer_mut(path).unwrap() = value;
            assert!(load(&invalid).is_err(), "{path}");
        }
    }

    #[test]
    fn reject_incomplete_or_forged_migration_contracts() {
        for (path, value) in [
            ("/mappings", json!([])),
            ("/mappings/0/identity", json!("lastWriterWins")),
            ("/mappings/0/targetSchema/revision", json!(0)),
            ("/mappings/0/key", json!("open")),
            ("/mappings/0/projection/root/columns/0/1", json!("qty")),
            ("/mappings/0/fields/2/1", json!("text")),
            ("/mappings/0/fields/2/0", json!("unknown")),
            ("/mappings/0/projection/root/nullable", json!(["id"])),
            ("/postgres/0/input", json!("other")),
            ("/postgres/0/rename", json!([["id", "open"]])),
            ("/mongo", json!("pg")),
            ("/pageSize", json!(0)),
            ("/pageSize", json!(101)),
        ] {
            let mut invalid = model();
            *invalid.pointer_mut(path).unwrap() = value;
            assert!(admit(&invalid).is_err(), "{path}");
        }
    }

    #[test]
    fn split_requires_distinct_targets_and_one_unambiguous_source_contract() {
        let mut spec = model();
        let mut second = spec["mappings"][0].clone();
        second["targetSchema"]["id"] = json!("archive");
        second["projection"]["target"]["id"] = json!("copy");
        spec["mappings"].as_array_mut().unwrap().push(second);
        let plan = admit(&spec).unwrap();
        assert_eq!(plan.scans.len(), 1);
        let empty = plan.preview(br#"{"orders":[]}"#).unwrap();
        assert_eq!(empty["extents"], json!({"orders":{}, "archive":{}}));
        assert_eq!(empty["pin"]["documents"], 0);
        for (path, value) in [
            ("/targetSchema/id", json!("orders")),
            ("/projection/target/id", json!("upgrade")),
            ("/sourceSchema/revision", json!(3)),
            ("/projection/root/fields/1/1", json!("text")),
        ] {
            let mut invalid = spec.clone();
            let extent = &mut invalid["mappings"][1];
            *extent.pointer_mut(path).unwrap() = value;
            if path.ends_with("/1/1") {
                // Internally valid in isolation, inconsistent with the shared scan.
                extent["fields"][1][1] = json!("text");
            }
            assert!(admit(&invalid).is_err(), "{path}");
        }
    }

    #[test]
    fn only_explicit_derivation_groups_identical_projections() {
        let mut spec = model();
        let m = &mut spec["mappings"][0];
        m["projection"]["root"]["fields"]
            .as_array_mut()
            .unwrap()
            .push(json!(["customer", "text"]));
        m["projection"]["root"]["columns"][0][1] = json!("customer");
        assert!(admit(&spec).is_err());
        spec["mappings"][0]["identity"] = json!("derive");
        let plan = admit(&spec).unwrap();
        let mut data = json!({"orders":[
            {"id":"a","customer":"C","qty":2,"open":true},
            {"id":"b","customer":"C","qty":2,"open":true}
        ]});
        let actual = plan.preview(data.to_string().as_bytes()).unwrap();
        assert_eq!(
            actual["rows"],
            json!({"C":{"orderId":"C","qty":2,"open":true}})
        );
        data["orders"][1]["qty"] = json!(3);
        assert!(
            plan.preview(data.to_string().as_bytes())
                .unwrap_err()
                .contains("conflicting identity C")
        );
        data["orders"][1]["customer"] = json!(" ");
        assert!(plan.preview(data.to_string().as_bytes()).is_err());
    }

    #[cfg(feature = "host")]
    #[test]
    fn replay_replaces_hidden_memberships_and_fences_feed_progress() {
        use crate::plan::codec::runtime::SYNC_LIMIT;
        let plan = admit(&model()).unwrap();
        let old = json!({"id":"a","qty":1,"open":true});
        let new = json!({"id":"b","qty":1,"open":true});
        let page = json!({"position":1,"changes":[{"input":"orders","before":old,"after":new}]});
        let delete = json!({"position":2,"changes":[{"input":"orders","before":new}]});
        let run = |pages: Json| {
            let request = json!({"baseline":{"orders":[old]},"pages":pages});
            plan.replay(request.to_string().as_bytes())
        };
        let first = run(json!([page])).unwrap();
        assert_eq!(first["revision"], plan.revision);
        assert_eq!(first["trace"][0]["affected"]["orders"], json!(["a", "b"]));
        assert_eq!(
            first["extents"]["orders"],
            json!({"b":{"orderId":"b","qty":1,"open":true}})
        );
        assert_eq!(first, run(json!([page, page])).unwrap());
        let done = run(json!([page, delete])).unwrap();
        assert_eq!(done["extents"]["orders"], json!({}));
        assert_eq!(done["checkpoints"]["orders"], 2);
        for invalid in [
            json!([delete]),
            json!([page, delete, page]),
            json!([{"position":1,"changes":[{"input":"orders"}]}]),
            json!([{"position":1,"changes":[{"input":"orders","after":old}]}]),
            json!([{"position":1,"changes":[{"input":"orders","after":null}]}]),
            Json::Array(vec![page; SYNC_LIMIT + 1]),
        ] {
            assert!(run(invalid).is_err());
        }
    }

    #[test]
    fn pin_semantics_placement_and_contents_independently() {
        let mut spec = model();
        let plan = admit(&spec).unwrap();
        let data = json!({"orders":[{"id":"0","qty":i64::MAX,"open":true}]});
        let original = plan.preview(data.to_string().as_bytes()).unwrap();
        assert_eq!(
            original["rows"]["0"],
            json!({"orderId":"0","qty":i64::MAX,"open":true})
        );
        spec["postgres"][0]["table"] = json!("shadow");
        let moved = admit(&spec).unwrap().explain();
        assert_eq!(original["pin"]["mapping"], moved["mapping"]);
        assert_ne!(original["pin"]["plan"], moved["plan"]);
        spec["mappings"][0]["targetSchema"]["revision"] = json!(3);
        assert_ne!(moved["mapping"], admit(&spec).unwrap().explain()["mapping"]);
        for invalid in [
            json!({"orders":[data["orders"][0],data["orders"][0]]}),
            json!({"orders":[{"id":" ","qty":0,"open":false}]}),
            json!({"orders":[{"id":"x","qty":1.25,"open":false}]}),
            json!({"orders":[{"id":"x","qty":0,"open":false,"extra":1}]}),
            json!({"orders":[],"extra":[]}),
        ] {
            assert!(plan.preview(invalid.to_string().as_bytes()).is_err());
        }
    }
}
