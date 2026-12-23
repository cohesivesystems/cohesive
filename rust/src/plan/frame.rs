//! Application frames only. Standalone queries, schedules and journal records
//! retain their existing envelopes. Preserve the original model bytes so an
//! embedded query and its standalone export still share a placement pin.
mod definitions;
pub use super::codec::APPLICATION_PROFILE;
use super::codec::{
    ApplicationPayload, Capability, Endpoint, FRAME_FORMAT, FRAME_LIMIT, FRAME_MAGIC, INDEX_SUFFIX,
    Manifest, Repository, SubjectCondition,
};
use super::strict;
#[cfg(all(test, feature = "host"))]
mod tests;

use super::Fingerprint;
use super::{
    Artifact, Catalog, Check, fingerprint,
    model::{EnumSchema, Target, enum_catalog},
};
use serde::Deserialize;
use serde_json::{Value, json, value::RawValue};
use std::collections::BTreeSet;

/// Deployment identity covers the complete frame or the legacy model.
/// Keep it separate from the digest envelope, which always hashes just the model.
pub(super) struct Decoded<'a> {
    pub revision: String,
    pub model: &'a RawValue,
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

fn dependencies(v: &Value, tags: &mut BTreeSet<Capability>) -> Check<()> {
    if v["enums"].as_array().is_some_and(|e| !e.is_empty()) {
        catalog(&v["enums"])?;
        tags.insert(Capability::Enums);
    }
    if !v["refinements"].is_null() {
        catalog(&v["refinements"]["schemas"])?;
        tags.insert(Capability::Refinements);
    }
    Ok(())
}

fn condition(op: &Value) -> Check<Option<SubjectCondition>> {
    op.get("subject")
        .map(|v| {
            SubjectCondition::deserialize(v).map_err(|e| format!("invalid subject condition: {e}"))
        })
        .transpose()
}

// Only visit workflow control edges. Payload literals
// with a field named "atomic" must never manufacture a capability.
fn workflow_requirements(node: &Value, tags: &mut BTreeSet<Capability>) {
    if node.get("matchOne").is_some() {
        tags.insert(Capability::CardinalityHandlers);
        return;
    }
    if let Some(join) = node.pointer("/fork/join") {
        workflow_requirements(&join["yes"], tags);
        workflow_requirements(&join["no"], tags);
        return;
    }
    if node.get("saga").is_some() {
        tags.extend([Capability::AtomicWorkflows, Capability::SagaCompensation]);
        return;
    }
    if node.get("atomic").is_some() {
        tags.insert(Capability::AtomicWorkflows);
    }
    for (edge, count) in [
        ("choice", 2),
        ("perform", 2),
        ("match", 2),
        ("atomic", 2),
        ("rollback", 1),
        ("fetch", 1),
        ("nonempty", 1),
        ("forEach", 1),
    ] {
        if let Some(parts) = node.get(edge).and_then(Value::as_array) {
            for child in parts.iter().rev().take(count) {
                workflow_requirements(child, tags);
            }
            return;
        }
    }
}

fn normalize(model: &mut Value, results: &[(Target, EnumSchema)]) -> Check<BTreeSet<Capability>> {
    let mut tags = BTreeSet::new();
    for group in array(model, "entities")? {
        tags.insert(Capability::Transitions);
        let repository = Repository::deserialize(&group["state"]["repository"])
            .map_err(|e| format!("unknown repository requirement: {e}"))?;
        tags.insert(match repository {
            Repository::AtomicEntity => Capability::AtomicEntity,
            Repository::DurableAtomicEntity => Capability::DurableAtomicEntity,
            Repository::AtomicReceipts => Capability::AtomicReceipts,
            Repository::DurableReceipts => Capability::DurableReceipts,
        });
        if let Some(concurrency) = group.get("concurrency") {
            if !matches!(
                repository,
                Repository::AtomicReceipts | Repository::DurableReceipts
            ) || super::codec::Concurrency::deserialize(concurrency).ok()
                != Some(super::codec::Concurrency::Serialized)
            {
                return Err("invalid command concurrency requirement".into());
            }
            tags.insert(Capability::SerializedCommands);
        }
        catalog(&group["state"]["domain"]["entities"])?;
        if !array(group, "queries")?.is_empty() {
            tags.insert(Capability::PointReads);
        }
        if !array(group, "creates")?.is_empty() {
            tags.insert(Capability::Initializers);
        }
        for op in array(group, "transitions")? {
            definition(op)?;
            if matches!(condition(op)?, Some(SubjectCondition::Absent(_))) {
                tags.insert(Capability::CreateIfAbsent);
            }
            op.as_object_mut()
                .ok_or("expected command")?
                .remove("verification");
            dependencies(op, &mut tags)?;
            if op["outputs"].get("events").is_some() {
                tags.insert(Capability::NamedEvents);
            }
            if op["version"] == 7 {
                tags.insert(Capability::CheckedI64);
            }
        }
    }
    for query in array(model, "queries")? {
        let profile = Vec::<Capability>::deserialize(&query["requires"])
            .map_err(|e| format!("query capability profile: {e}"))?;
        if !profile.starts_with(&super::query::REQUIREMENTS)
            || profile[super::query::REQUIREMENTS.len()..]
                .iter()
                .any(|tag| {
                    !matches!(
                        tag,
                        Capability::Pagination
                            | Capability::ProjectedJoins
                            | Capability::RelationalWindows
                    )
                })
            || profile[super::query::REQUIREMENTS.len()..]
                .windows(2)
                .any(|pair| pair[0] >= pair[1])
        {
            return Err("unsupported query capability profile".into());
        }
        tags.extend(profile);
        definition(query)?;
        dependencies(query, &mut tags)?;
    }
    let workflows = array(model, "workflows")?;
    if workflows.len() != results.len() {
        return Err("missing or extra workflow result contract".into());
    }
    for (pair, (target, schema)) in workflows.iter_mut().zip(results) {
        tags.extend([Capability::Workflows, Capability::Enums]);
        if pair[0] != json!(target)
            || pair[1]["outcomes"] != json!(schema.cases.iter().map(|c| &c.1).collect::<Vec<_>>())
        {
            return Err(format!("workflow result mismatch for '{}'", target.id));
        }
        let body = pair.get_mut(1).ok_or("expected workflow body")?;
        workflow_requirements(&body["entry"], &mut tags);
        for block in array(body, "continuations")? {
            workflow_requirements(&block[1], &mut tags);
        }
        if let Some(value) = body.get("atomicIsolation") {
            super::codec::Isolation::deserialize(value)
                .map_err(|_| "invalid workflow isolation")?;
            tags.insert(Capability::AtomicWorkflows);
        }
        if let Some(value) = body.get("durability") {
            if super::codec::WorkflowDurability::deserialize(value).ok()
                != Some(super::codec::WorkflowDurability::Required)
            {
                return Err("invalid workflow durability".into());
            }
            tags.insert(Capability::DurableWorkflows);
        }
        definition(body)?;
        dependencies(body, &mut tags)?;
    }
    for endpoint in array(model, "endpoints")? {
        // Match the same variants as the linker. A future transport must
        // declare its requirements before it can participate in a frame.
        match Endpoint::deserialize(&*endpoint).map_err(|e| format!("endpoint: {e}"))? {
            Endpoint::JsonLines(..) => {
                tags.insert(Capability::JsonLines);
            }
            Endpoint::Http(..) => {
                tags.insert(Capability::Http);
            }
            Endpoint::View(..) => tags.extend([
                Capability::Http,
                Capability::HttpView,
                Capability::Navigation,
            ]),
            Endpoint::Transaction(..) => {
                tags.extend([Capability::Http, Capability::HttpTransaction])
            }
            Endpoint::Admission(..) => tags.extend([Capability::Http, Capability::HttpAdmission]),
            Endpoint::Action(..) => tags.extend([
                Capability::Http,
                Capability::Decision,
                Capability::HttpAction,
            ]),
            Endpoint::Decision(..) => tags.extend([Capability::Http, Capability::Decision]),
        }
    }
    Ok(tags)
}

// Canonical JSON is a versioned hashing language, independent of the frame
// codec. String keys sort by UTF-8 bytes. Integers never pass through f64.
pub(super) fn semantic_hash(domain: &[u8], mut value: Value) -> Check<String> {
    value.sort_all_objects();
    let mut hash = Fingerprint::new(domain);
    hash.json(&value)?;
    Ok(hash.finish())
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
    let ApplicationPayload {
        model,
        results,
        requires,
    }: ApplicationPayload<&RawValue> =
        serde_json::from_str(payload).map_err(|e| format!("application payload: {e}"))?;
    let strict::Exact(mut tree) =
        serde_json::from_str(model.get()).map_err(|e| format!("model: {e}"))?;
    let root =
        Target::deserialize(&tree["application"]).map_err(|e| format!("application root: {e}"))?;
    let tags = normalize(&mut tree, &results)?;
    if !requires.iter().eq(&tags) {
        return Err(format!(
            "application capability mismatch, expected {}",
            json!(tags)
        ));
    }
    let definitions = match profile {
        Profile::Original => None,
        Profile::Indexed => Some(definitions::derive(&tree, &results)?),
    };
    let mut semantic = json!({"requires":requires, "results":results});
    semantic["model"] = tree;
    let manifest = Manifest {
        language: APPLICATION_PROFILE.into(),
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
        INDEX_SUFFIX
    } else {
        ""
    };
    Ok(format!("{FRAME_FORMAT} {size}{suffix}\n{metadata}\n"))
}

/// Frame a verified Lean application payload. This computes identities, not
/// proof evidence. Load the resulting bytes before publishing an application.
/// # Errors
/// Fails on invalid payloads, mismatched requirements or excessive size.
#[cfg(feature = "host")]
pub fn package_application(payload: &str) -> Check<String> {
    if payload.len() > FRAME_LIMIT {
        return Err("application frame too large".into());
    }
    let (manifest, _, _) = describe(payload, Profile::Indexed)?;
    let mut frame = header(&manifest, payload.len())?;
    if frame.len() + payload.len() > FRAME_LIMIT {
        return Err("application frame too large".into());
    }
    frame.push_str(payload);
    Ok(frame)
}

pub(super) fn decode(bytes: &[u8]) -> Check<Decoded<'_>> {
    if !bytes.starts_with(FRAME_MAGIC.as_bytes()) {
        let artifact = Artifact::decode(bytes)?;
        return Ok(Decoded {
            revision: artifact.sha256,
            model: artifact.model,
            results: Catalog::new(),
            #[cfg(feature = "host")]
            manifest: None,
        });
    }
    if bytes.len() > FRAME_LIMIT {
        return Err("application frame too large".into());
    }
    let frame = std::str::from_utf8(bytes).map_err(|_| "invalid frame encoding")?;
    let (prefix, rest) = frame.split_once('\n').ok_or("truncated frame")?;
    let (metadata, payload) = rest.split_once('\n').ok_or("truncated manifest")?;
    let (prefix, profile) = match prefix.strip_suffix(INDEX_SUFFIX) {
        Some(base) => (base, Profile::Indexed),
        None => (prefix, Profile::Original),
    };
    if prefix != format!("{FRAME_FORMAT} {}", payload.len()) {
        return Err("unsupported frame version, codec or payload size".into());
    }
    let (manifest, model, results) = describe(payload, profile)?;
    // The header has exactly one encoding. Equality also excludes duplicate
    // keys, forged roots, changed feature lists and unknown language profiles.
    if !frame.starts_with(&header(&manifest, payload.len())?) {
        // Keep the success path to one canonical comparison. On failure,
        // explain which exact edge drifted using the generated decoder.
        let supplied: Manifest = serde_json::from_str(metadata)
            .map_err(|e| format!("invalid application manifest: {e}"))?;
        if let Some(pins) = &manifest.definitions {
            let actual = supplied
                .definitions
                .as_deref()
                .ok_or("invalid definition index: missing definitions")?;
            definitions::diagnose(actual, pins)
                .map_err(|e| format!("definition SHA-256 check: {e}"))?;
        }
        return Err("application manifest or SHA-256 fingerprint mismatch".into());
    }
    Ok(Decoded {
        revision: fingerprint(frame),
        model,
        results,
        #[cfg(feature = "host")]
        manifest: Some(manifest),
    })
}
