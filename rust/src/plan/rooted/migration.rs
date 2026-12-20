//! A closed, finite projection. Pin the logical mapping separately from
//! placement. Neither a checkpoint nor the candidate is a source of truth.
use super::{
    Artifact, Check, Exact, Json, Kind, Object, RootedPlan, backfill, check_target, index_optional,
    json, project_optional, text,
};
use crate::plan::codec::{MigrationPin, Target};
use crate::plan::{codec::MigrationSpec, fingerprint, query::sql::rooted};
use std::collections::BTreeMap;

pub(crate) const ROWS: usize = 1000;
pub(crate) const ROW_BYTES: usize = 4096;
pub(crate) const SNAPSHOT_BYTES: usize = 16 * 1024 * 1024;

#[derive(serde::Serialize)]
pub(crate) struct Scan {
    pub input: String,
    pub table: String,
    pub key: String,
    pub columns: Vec<(String, &'static str)>,
    pub sql: String,
}

/// An admitted, offline schema mapping. It can create a private materialization,
/// never publish it or change an application's write authority.
pub struct MigrationPlan {
    relation: RootedPlan,
    mapping: String,
    source_schema: Target,
    target_schema: Target,
    source: String,
    destination: String,
    pub(crate) page_size: usize,
    pub(crate) scans: Vec<Scan>,
}

/// A deterministic, completely checked transfer. Keep no borrowed database
/// handles across a checkpoint. Re-observation must reproduce this exact cut.
pub(crate) struct Cut {
    pub pin: MigrationPin,
    pub rows: BTreeMap<String, Json>,
}

#[cfg(feature = "mongodb")]
impl Cut {
    pub(crate) fn status(self, generation: String, completed: usize) -> Json {
        json!(crate::plan::codec::MigrationStatus {
            generation,
            pin: self.pin,
            completed: completed as u64,
            verified: completed == self.rows.len()
        })
    }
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
        let m = spec.mapping;
        for target in [&m.source_schema, &m.target_schema, &m.projection.target] {
            check_target(target)?;
            if target.id.trim().is_empty() || target.id.contains('\0') {
                return Err("invalid migration reference".into());
            }
        }
        let mut semantic = json!(m);
        // The artifact retains provenance. Moving a declaration in the
        // source file does not change its logical meaning.
        semantic["projection"]["source"] = Json::Null;
        let mapping = fingerprint(&semantic.to_string());
        let relation = RootedPlan::prepare(m.projection, frame.sha256)?;
        let q = &relation.spec;
        if !q.lookups.is_empty()
            || !q.children.is_empty()
            || q.sqlite.is_some()
            || q.page.is_some()
            || !q.root.nullable.is_empty()
            || !q.root.columns.contains(&(m.key, q.root.key.clone()))
        {
            return Err("expected flat total migration preserving the root identity".into());
        }
        m.fields.validate(&Default::default(), false)?;
        let destination = spec.mongo;
        let source = spec
            .postgres
            .first()
            .ok_or("missing migration source")?
            .domain
            .clone();
        if !(1..=100).contains(&spec.page_size)
            || spec.postgres.len() != q.inputs().count()
            || !super::valid_id(&destination)
            || !super::valid_id(&source)
            || source == destination
        {
            return Err("invalid migration placement or page size".into());
        }
        let mut scans = vec![];
        let mut count = 0;
        for input in q.inputs() {
            for (label, field) in &input.columns {
                if input.fields.resolve(field)?.1 != m.fields.resolve(label)?.1
                    || label.starts_with('$')
                    || label.contains(['.', '\0'])
                {
                    return Err(format!("incompatible destination field {label}"));
                }
                count += 1;
            }
            let table = spec
                .postgres
                .iter()
                .find(|t| t.input == input.name && t.domain == source)
                .ok_or_else(|| format!("missing single-snapshot input {}", input.name))?;
            let (key, query, physical) = rooted::acquisition_columns(table, input, None)?;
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
                input: input.name.clone(),
                table: table.table.clone(),
                key,
                columns,
                sql: backfill::bounded(query, &["limit"])?,
            });
        }
        if count != m.fields.0.len() {
            return Err("incomplete destination projection".into());
        }
        Ok(Self {
            relation,
            source_schema: m.source_schema,
            target_schema: m.target_schema,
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

    /// Inspect the compiled physical scans and explicit operating boundary.
    pub fn explain(&self) -> Json {
        json!({"mapping":self.mapping, "plan":self.relation.revision, "projection":self.relation.spec,
            "sourceSchema":self.source_schema, "targetSchema":self.target_schema,
            "postgres":self.source,"scans":self.scans,"mongo":self.destination,"pageSize":self.page_size,
            "maxRowsPerInput":ROWS,"maxRowBytes":ROW_BYTES,"maxSnapshotBytes":SNAPSHOT_BYTES,
            "maintenance":"offline","authority":"source"})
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
        Ok(json!({"pin":cut.pin,"rows":cut.rows}))
    }

    pub(crate) fn capture(&self, mut snapshot: Object) -> Check<Cut> {
        let q = &self.relation.spec;
        if snapshot.len() != self.scans.len() {
            return Err("incomplete migration scope".into());
        }
        // Sort in memory by the complete text key. Driver order and database
        // collations cannot change the checkpoint or split a duplicate key.
        for input in q.inputs() {
            let rows = snapshot
                .get_mut(&input.name)
                .and_then(Json::as_array_mut)
                .ok_or_else(|| format!("missing input {}", input.name))?;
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
            rows.sort_unstable_by(|a, b| a[&input.key].as_str().cmp(&b[&input.key].as_str()));
        }
        let serialized = serde_json::to_string(&snapshot).map_err(|e| e.to_string())?;
        if serialized.len() > SNAPSHOT_BYTES {
            return Err("migration snapshot too large".into());
        }
        let indexes = index_optional(&q.optional, &snapshot)?;
        let mut matches = Vec::with_capacity(indexes.len());
        let mut rows = BTreeMap::new();
        for root in q.root.rows(&snapshot, &Default::default())? {
            let key = text(root, &q.root.key);
            let mut out = Object::new();
            q.root.project(Some(root), &mut out);
            project_optional(&indexes, root, &mut out, &mut matches, Some(key))?;
            let value = Json::Object(out);
            if value.to_string().len() > ROW_BYTES {
                return Err(format!("oversize summary {key}"));
            }
            if rows.insert(key.to_owned(), value).is_some() {
                return Err(format!("duplicate root {key}"));
            }
        }
        let pin = MigrationPin {
            mapping: self.mapping.clone(),
            plan: self.relation.revision.clone(),
            cut: fingerprint(&serialized),
            projection: fingerprint(&serde_json::to_string(&rows).map_err(|e| e.to_string())?),
            roots: rows.len() as u64,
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
            "mapping":{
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
            },
            "postgres":[{"input":"orders","table":"orders","domain":"pg","rename":[]}],
            "mongo":"db", "pageSize":2
        })
    }

    fn admit(spec: &Json) -> Check<MigrationPlan> {
        MigrationPlan::load(crate::package(&spec.to_string())?.as_bytes())
    }

    #[test]
    fn reject_incomplete_or_forged_migration_contracts() {
        for (path, value) in [
            ("/mapping/targetSchema/revision", json!(0)),
            ("/mapping/key", json!("open")),
            ("/mapping/projection/root/columns/0/1", json!("qty")),
            ("/mapping/fields/2/1", json!("text")),
            ("/mapping/fields/2/0", json!("unknown")),
            ("/mapping/projection/root/nullable", json!(["id"])),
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
        spec["mapping"]["targetSchema"]["revision"] = json!(3);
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
