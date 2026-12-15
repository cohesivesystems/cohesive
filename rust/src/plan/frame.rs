//! Application frames only. Standalone queries, schedules and journal records
//! retain their existing envelopes. Preserve the original model bytes so an
//! embedded query and its standalone export still share a placement pin.
mod definitions;
mod strict;
use super::references::DefinitionPin;
#[cfg(all(test, feature = "host"))]
mod tests;

use super::{
    Artifact, Catalog, Check, fingerprint,
    model::{EnumSchema, Target, enum_catalog},
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json, value::RawValue};
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;

const INDEX: &str = " definitions/1";
const MAGIC: &str = "COHESIVE/1 json";
const LIMIT: usize = 8 * 1024 * 1024;
/// Language profile selected by the compiler driver at verified export.
pub const APPLICATION_PROFILE: &str = "application/1";

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Payload<'a> {
    requires: Vec<String>,
    results: Vec<(Target, EnumSchema)>,
    #[serde(borrow)]
    model: &'a RawValue,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Manifest {
    language: &'static str,
    root: Target,
    requires: Vec<String>,
    semantic_sha256: String,
    payload_sha256: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    definitions: Option<Vec<DefinitionPin>>,
}

pub(super) struct Decoded<'a> {
    pub artifact: Artifact<'a>,
    pub results: Catalog,
    #[cfg(feature = "host")]
    pub manifest: Option<Manifest>,
}

fn array<'a>(v: &'a mut Value, key: &str) -> Check<&'a mut Vec<Value>> {
    v.get_mut(key)
        .and_then(Value::as_array_mut)
        .ok_or_else(|| format!("expected array '{key}'"))
}

// Only remove provenance at known document boundaries. A field or user
// argument called "source" or "verification" is executable data.
fn definition(v: &mut Value) -> Check<()> {
    v.as_object_mut()
        .ok_or("expected definition")?
        .remove("source");
    Ok(())
}

// The producer emits ID-sorted catalogs. Reject noncanonical sets rather
// than reordering arbitrary arrays such as guards, projections or seed rows.
fn catalog(v: &Value) -> Check<()> {
    if let Some(items) = v.as_array()
        && items
            .windows(2)
            .any(|w| w[0]["id"].as_str() >= w[1]["id"].as_str())
    {
        return Err("expected catalog in unique ID order".into());
    }
    Ok(())
}

fn dependencies(v: &Value, tags: &mut BTreeSet<&'static str>) -> Check<()> {
    if v["enums"].as_array().is_some_and(|e| !e.is_empty()) {
        catalog(&v["enums"])?;
        tags.insert("enums");
    }
    if !v["refinements"].is_null() {
        catalog(&v["refinements"]["schemas"])?;
        tags.insert("refinements");
    }
    Ok(())
}

fn normalize(model: &mut Value, results: &[(Target, EnumSchema)]) -> Check<BTreeSet<&'static str>> {
    let mut tags = BTreeSet::new();
    for group in array(model, "entities")? {
        tags.insert("transitions");
        tags.insert(match group["state"]["repository"].as_str() {
            Some("atomicEntity") => "atomic-entity",
            Some("durableAtomicEntity") => "durable-atomic-entity",
            _ => return Err("unknown repository requirement".into()),
        });
        catalog(&group["state"]["domain"]["entities"])?;
        if !array(group, "queries")?.is_empty() {
            tags.insert("point-reads");
        }
        if !array(group, "creates")?.is_empty() {
            tags.insert("initializers");
        }
        for op in array(group, "transitions")? {
            definition(op)?;
            op.as_object_mut()
                .ok_or("expected command")?
                .remove("verification");
            dependencies(op, &mut tags)?;
            if op["version"] == 7 {
                tags.insert("checked-i64");
            }
        }
    }
    for query in array(model, "queries")? {
        tags.extend(super::query::REQUIREMENTS);
        definition(query)?;
        dependencies(query, &mut tags)?;
    }
    let workflows = array(model, "workflows")?;
    if workflows.len() != results.len() {
        return Err("missing or extra workflow result contract".into());
    }
    for (pair, (target, schema)) in workflows.iter_mut().zip(results) {
        tags.extend(["workflows", "enums"]);
        if pair[0] != json!(target)
            || pair[1]["outcomes"] != json!(schema.cases.iter().map(|c| &c.1).collect::<Vec<_>>())
        {
            return Err(format!("workflow result mismatch for '{}'", target.id));
        }
        let body = pair.get_mut(1).ok_or("expected workflow body")?;
        definition(body)?;
        dependencies(body, &mut tags)?;
    }
    for endpoint in array(model, "endpoints")? {
        if endpoint.get("jsonLines").is_some() {
            tags.insert("json-lines");
        } else {
            tags.insert("http");
            if endpoint.get("decision").is_some() {
                tags.insert("decision");
            }
        }
    }
    Ok(tags)
}

// Canonical JSON is a versioned hashing language, independent of the frame
// codec. String keys sort by UTF-8 bytes. Integers never pass through f64.
fn semantic_hash(domain: &[u8], mut value: Value) -> Check<String> {
    value.sort_all_objects();
    let mut hash = Sha256::new();
    hash.update(domain);
    hash.update(serde_json::to_vec(&value).map_err(|e| e.to_string())?);
    Ok(format!("{:x}", hash.finalize()))
}

#[derive(Clone, Copy)]
enum Profile {
    Original,
    Indexed,
}

fn describe(payload: &str, profile: Profile) -> Check<(Manifest, &RawValue, Catalog)> {
    if !payload.starts_with('{') || !payload.ends_with('}') {
        return Err("expected a single payload object without surrounding whitespace".into());
    }
    let Payload {
        model,
        results,
        requires,
    } = serde_json::from_str(payload).map_err(|e| format!("application payload: {e}"))?;
    let strict::Exact(mut tree) =
        serde_json::from_str(model.get()).map_err(|e| format!("model: {e}"))?;
    let root =
        Target::deserialize(&tree["application"]).map_err(|e| format!("application root: {e}"))?;
    let tags = normalize(&mut tree, &results)?;
    if !requires.iter().map(String::as_str).eq(tags.iter().copied()) {
        return Err(format!(
            "application capability mismatch, expected {tags:?}"
        ));
    }
    let definitions = match profile {
        Profile::Original => None,
        Profile::Indexed => Some(definitions::derive(&tree, &results)?),
    };
    let mut semantic = json!({"requires":requires, "results":results});
    semantic["model"] = tree;
    let manifest = Manifest {
        language: APPLICATION_PROFILE,
        root,
        requires,
        semantic_sha256: semantic_hash(b"cohesive/application/1/c14n/1\0", semantic)?,
        definitions,
        payload_sha256: fingerprint(payload),
    };
    let mut schemas: Vec<_> = results.into_iter().map(|(_, schema)| schema).collect();
    // Several workflows can intentionally return the same enum. Only
    // identical definitions coalesce. The catalog rejects conflicting IDs.
    schemas.sort_by(|a, b| a.id.cmp(&b.id));
    schemas.dedup();
    let catalog = enum_catalog(schemas)?;
    Ok((manifest, model, catalog))
}

fn header(manifest: &Manifest, size: usize) -> Check<String> {
    let metadata = serde_json::to_string(manifest).map_err(|e| e.to_string())?;
    let suffix = if manifest.definitions.is_some() {
        INDEX
    } else {
        ""
    };
    Ok(format!("{MAGIC} {size}{suffix}\n{metadata}\n"))
}

/// Frame a verified Lean application payload. This computes identities, not
/// proof evidence. Load the resulting bytes before publishing an application.
/// # Errors
/// Fails on invalid payloads, mismatched requirements or excessive size.
#[cfg(feature = "host")]
pub fn package_application(payload: &str) -> Check<String> {
    if payload.len() > LIMIT {
        return Err("application frame too large".into());
    }
    let (manifest, _, _) = describe(payload, Profile::Indexed)?;
    let mut frame = header(&manifest, payload.len())?;
    if frame.len() + payload.len() > LIMIT {
        return Err("application frame too large".into());
    }
    frame.push_str(payload);
    Ok(frame)
}

pub(super) fn decode(bytes: &[u8]) -> Check<Decoded<'_>> {
    if !bytes.starts_with(b"COHESIVE") {
        return Ok(Decoded {
            artifact: Artifact::decode(bytes)?,
            results: Catalog::new(),
            #[cfg(feature = "host")]
            manifest: None,
        });
    }
    if bytes.len() > LIMIT {
        return Err("application frame too large".into());
    }
    let frame = std::str::from_utf8(bytes).map_err(|_| "invalid frame encoding")?;
    let (prefix, rest) = frame.split_once('\n').ok_or("truncated frame")?;
    let (metadata, payload) = rest.split_once('\n').ok_or("truncated manifest")?;
    let (prefix, profile) = match prefix.strip_suffix(INDEX) {
        Some(base) => (base, Profile::Indexed),
        None => (prefix, Profile::Original),
    };
    if prefix != format!("{MAGIC} {}", payload.len()) {
        return Err("unsupported frame version, codec or payload size".into());
    }
    let (manifest, model, results) = describe(payload, profile)?;
    // The header has exactly one encoding. Equality also excludes duplicate
    // keys, forged roots, changed feature lists and unknown language profiles.
    if !frame.starts_with(&header(&manifest, payload.len())?) {
        // Keep the success path to one canonical comparison. On failure,
        // explain which exact edge drifted using the generated decoder.
        if let Some(pins) = &manifest.definitions {
            definitions::diagnose(metadata, pins)
                .map_err(|e| format!("definition SHA-256 check: {e}"))?;
        }
        return Err("application manifest or SHA-256 fingerprint mismatch".into());
    }
    Ok(Decoded {
        artifact: Artifact {
            sha256: fingerprint(frame),
            model,
        },
        results,
        #[cfg(feature = "host")]
        manifest: Some(manifest),
    })
}
