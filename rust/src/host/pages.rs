//! Page evaluation accepts a single trusted adapter profile, never artifact-supplied evidence.
pub(crate) mod coordinator;
pub(crate) mod external;
use crate::plan::publication::Stores;
use crate::{Application, KeyedEvaluator, plan::infra};
use PageSourceGuarantee::*;
pub use infra::PageSourceGuarantee;
pub(crate) const POSTGRES: &[PageSourceGuarantee] = &[
    ConsistentPage,
    CommittedCapture,
    FencedProgress,
    PersistentKeys,
    PreviousAndCurrentKeys,
    BoundedLookup,
    ExactScale,
];

pub(crate) fn admit(
    spec: &Stores,
    observed: &[PageSourceGuarantee],
    online: bool,
) -> Result<(), String> {
    let scaled = spec
        .read_tables
        .iter()
        .flatten()
        .any(|t| t.scaled.is_some());
    let needs = infra::page_needs((
        spec.pages().next().is_some(),
        spec.incremental_pages.is_some(),
        scaled,
        online,
    ));
    check(needs.to_vec(), observed)
}
fn check(
    mut needs: Vec<PageSourceGuarantee>,
    observed: &[PageSourceGuarantee],
) -> Result<(), String> {
    needs.retain(|item| !observed.contains(item));
    if needs.is_empty() {
        Ok(())
    } else {
        Err(format!("missing page source guarantees: {needs:?}"))
    }
}
impl KeyedEvaluator {
    /// Bind a keyed query or a legacy page artifact to one trusted source.
    /// Validate the adapter's physical scale and live guarantees before reading data.
    /// # Errors
    /// Rejects profile, factor, capability, query or projection mismatches.
    pub fn bind(
        bytes: &[u8],
        factor: u64,
        observed: &[PageSourceGuarantee],
    ) -> Result<Self, String> {
        Self::decode(bytes, Some((factor, observed)))
    }

    /// Check an export before publishing it. A live source must still call
    /// [Self::bind] with its own evidence before evaluation.
    /// # Errors
    /// Rejects invalid envelopes, scales, query references and projections.
    pub fn validate(bytes: &[u8]) -> Result<(), String> {
        Self::decode(bytes, None).map(drop)
    }

    fn decode(bytes: &[u8], source: Option<(u64, &[PageSourceGuarantee])>) -> Result<Self, String> {
        use crate::plan::{Artifact, package_raw, strict::Exact};
        use serde_json::value::RawValue;
        let (_, raw) = Artifact::verified_parts(bytes)?;
        let Exact(value) = serde_json::from_str(raw).map_err(|e| e.to_string())?;
        let admit = |factor, online| {
            if factor == 0 || i64::try_from(factor).is_err() || (online && factor == 1) {
                return Err("incompatible page unit factor".into());
            }
            let Some((observed_factor, observed)) = source else {
                return Ok(());
            };
            if observed_factor != factor {
                return Err("incompatible page unit factor".into());
            }
            check(
                infra::page_needs((true, true, factor != 1, online)).to_vec(),
                observed,
            )
        };
        match value["profile"].as_str() {
            Some(infra::KEYED_PROFILE) => {
                let spec: infra::KeyedSpec<&RawValue> =
                    serde_json::from_str(raw).map_err(|e| e.to_string())?;
                if value != serde_json::json!(spec) {
                    return Err("invalid keyed profile".into());
                }
                admit(spec.unit_factor, spec.online)?;
                Self::standalone(spec.query.get(), &spec.computation)
            }
            Some(infra::PAGE_PROFILE) => {
                let spec: infra::PageSpec<&RawValue> =
                    serde_json::from_str(raw).map_err(|e| e.to_string())?;
                if value != serde_json::json!(spec) {
                    return Err("invalid page profile".into());
                }
                admit(spec.unit_factor, spec.online)?;
                let app = Application::load(package_raw(spec.program)?.as_bytes())?;
                Ok(Self::reader(&app, &spec.endpoint)?.1)
            }
            _ => Err("invalid keyed computation profile".into()),
        }
    }

    /// Resolve fields and apply the original query, projection, ordering and limit.
    /// # Errors
    /// Rejects malformed snapshots, oversized input and failed projection.
    pub fn project(
        &self,
        partition: &str,
        key: String,
        rows: serde_json::Value,
    ) -> Result<serde_json::Value, String> {
        if !self.text_key() || partition.is_empty() || key.is_empty() {
            return Err("missing page identity".into());
        }
        self.evaluate(partition, Self::arguments(key), rows)
    }

    /// Compute a replacement for a named scalar key or a composite key.
    /// Key object order has no significance. The query owns the exact input schema.
    /// # Errors
    /// Rejects missing, extra or mistyped components and invalid or oversized snapshots.
    pub fn project_key(
        &self,
        partition: &str,
        key: serde_json::Value,
        rows: serde_json::Value,
    ) -> Result<serde_json::Value, String> {
        let args = self.key_row(partition, key)?;
        self.evaluate(partition, args, rows)
    }

    fn evaluate(
        &self,
        partition: &str,
        args: crate::plan::Row,
        rows: serde_json::Value,
    ) -> Result<serde_json::Value, String> {
        let q = &self.query;
        check_snapshot_size(&rows)?;
        let tables = q.snapshot_tables(
            partition,
            serde_json::from_value(rows).map_err(|e| e.to_string())?,
        )?;
        let (body, max_bytes) = self.result(q.evaluate_rows(&args, &tables)?)?;
        // Legacy snapshot-only artifacts measured unescaped JSON. New
        // contracts use the same bound as publication and direct reads.
        let encoded = if self.identity().is_some() {
            super::encoding::web(&body)
        } else {
            serde_json::to_vec(&body).map_err(|e| e.to_string())?
        };
        if encoded.len() as u64 > max_bytes {
            return Err("oversized page".into());
        }
        Ok(body)
    }
}

// Inspect only array lengths before allocating or decoding row objects.
// The budget belongs to the complete snapshot, including unused sources.
fn check_snapshot_size(rows: &serde_json::Value) -> Result<(), String> {
    let mut remaining = crate::host::SNAPSHOT_ROWS;
    for source in rows.as_object().ok_or("expected page source map")?.values() {
        let count = source.as_array().ok_or("expected page source array")?.len();
        remaining = remaining
            .checked_sub(count)
            .ok_or("page snapshot exceeds row limit")?;
    }
    Ok(())
}

#[test]
fn page_size_precedes_row_conversion_and_spans_sources() {
    use serde_json::{Value, json};
    let mut rows = json!({"one":[null],"two":[]});
    rows["two"] = Value::Array(vec![Value::Null; crate::host::SNAPSHOT_ROWS - 1]);
    check_snapshot_size(&rows).unwrap();
    rows["one"] = json!([null, null]);
    assert_eq!(
        check_snapshot_size(&rows).unwrap_err(),
        "page snapshot exceeds row limit"
    );
    assert!(check_snapshot_size(&json!({"one":{}})).is_err());
    assert!(check_snapshot_size(&json!([])).is_err());
}

#[test]
fn a_reader_cannot_attest_to_an_online_conversion() {
    let needs = infra::page_needs((true, true, true, true)).to_vec();
    let err = check(needs.clone(), POSTGRES).unwrap_err();
    assert!(err.contains("WriterIntent") && err.contains("ResumableBatches"));
    for missing in &needs {
        let mut partial = needs.clone();
        partial.retain(|g| g != missing);
        assert!(check(needs.clone(), &partial).is_err());
    }
}

#[test]
fn page_binding_fails_before_loading_an_incompatible_program() {
    let model = serde_json::json!({
        "profile":infra::PAGE_PROFILE,"endpoint":"picks","unitFactor":1000,
        "online":true,"program":{}
    });
    let raw = serde_json::value::to_raw_value(&model).unwrap();
    let envelope = crate::plan::package_raw(&raw).unwrap();
    let reason = |factor| {
        KeyedEvaluator::bind(envelope.as_bytes(), factor, POSTGRES)
            .err()
            .unwrap()
    };
    assert!(reason(1).contains("unit factor"));
    assert!(reason(1000).contains("WriterIntent"));
    let altered = envelope.replace("picks", "other");
    assert!(KeyedEvaluator::bind(altered.as_bytes(), 1000, POSTGRES).is_err());
}
