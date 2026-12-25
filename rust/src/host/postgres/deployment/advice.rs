//! Explain the admitted acquisition plan without resolving resources, running
//! SQL or changing the deployment pin. Workload evidence is optional and only
//! applies to a single proposed change against the exact baseline.
use super::{PostgresDeployment, Result};
use crate::plan::{
    infra::{IndexAdvice, IndexEstimate, IndexObservation, IndexRecommendation},
    strict::Exact,
};
use serde::Serialize;
use std::collections::{BTreeMap, BTreeSet};

impl PostgresDeployment {
    /// Report undeclared secondary equality paths grouped by entity and field.
    /// Optional JSON observations are paired workload totals, never per-query
    /// savings to be added across potentially overlapping callers.
    /// # Errors
    /// Reject malformed, stale, duplicate or unrelated observations and
    /// signed differences outside the report's integer range.
    pub fn recommend_indexes(&self, observations: Option<&[u8]>) -> Result<impl Serialize> {
        let resource = self.coordinator_name();
        let deployment = &self.binding.fingerprint;
        let declared: BTreeSet<_> = self
            .binding
            .infrastructure
            .placements
            .iter()
            .flat_map(|p| p.indexes.iter().flatten().map(|f| (&p.subject, f.as_str())))
            .collect();
        let mut candidates: BTreeMap<_, (BTreeSet<_>, Option<IndexEstimate>)> = BTreeMap::new();
        for (i, q) in self.app.queries() {
            for (slot, field) in self.sources[&i].secondary_lookups() {
                let Some((subject, usage)) = q.secondary_lookup(slot, field) else {
                    continue;
                };
                if !declared.contains(&(&subject, field)) {
                    let (queries, _) = candidates.entry((subject, field.to_owned())).or_default();
                    queries.insert(usage);
                }
            }
        }

        if let Some(bytes) = observations {
            let Exact(value) =
                serde_json::from_slice(bytes).map_err(|e| format!("index observations: {e}"))?;
            let samples: Vec<IndexObservation> =
                serde_json::from_value(value).map_err(|e| format!("index observations: {e}"))?;
            for sample in samples {
                if sample.deployment != *deployment || sample.resource != resource {
                    return Err("index observation does not match deployment and resource".into());
                }
                let measured = sample.estimate()?;
                let (_, estimate) = candidates
                    .get_mut(&(sample.subject, sample.field))
                    .ok_or("index observation does not match a recommendation")?;
                if estimate.replace(measured).is_some() {
                    return Err("duplicate index observation".into());
                }
            }
        }

        let recommendations = candidates
            .into_iter()
            .map(
                |((subject, field), (queries, estimate))| IndexRecommendation {
                    subject,
                    field,
                    text_equality_queries: queries.into_iter().collect(),
                    estimate,
                },
            )
            .collect();
        Ok(IndexAdvice {
            deployment: deployment.clone(),
            resource: resource.into(),
            recommendations,
        })
    }
}

impl IndexObservation {
    fn estimate(&self) -> Result<IndexEstimate> {
        if self.evidence.trim().is_empty() {
            return Err("index observation requires an evidence reference".into());
        }
        // Subtract at full width before narrowing. A large absolute counter
        // can have a small delta. A net difference can overflow on its own.
        let delta = |a: u64, b: u64| i128::from(a) - i128::from(b);
        let signed = |n| i64::try_from(n).map_err(|_| "index estimate exceeds i64");
        let (a, b) = (&self.baseline, &self.indexed);
        let saved = delta(a.lookup_micros, b.lookup_micros);
        let extra = delta(b.write_micros, a.write_micros);
        Ok(IndexEstimate {
            evidence: self.evidence.clone(),
            lookup_saved_micros: signed(saved)?,
            write_added_micros: signed(extra)?,
            net_saved_micros: signed(saved - extra)?,
            added_bytes: signed(delta(b.storage_bytes, a.storage_bytes))?,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn workload_deltas_narrow_only_after_subtraction() {
        let mut observation: IndexObservation = serde_json::from_value(json!({
            "deployment":"test", "resource":"primary", "subject":{"id":"root","revision":1},
            "field":"key", "evidence":"large counters",
            "baseline":{"lookupMicros":u64::MAX,"writeMicros":1,"storageBytes":u64::MAX},
            "indexed":{"lookupMicros":u64::MAX-3,"writeMicros":0,"storageBytes":u64::MAX-2}
        }))
        .unwrap();
        let result = observation.estimate().unwrap();
        assert_eq!(result.net_saved_micros, 4);
        assert_eq!(result.added_bytes, -2);

        // Each bucket still fits i64, their sum does not.
        observation.indexed.lookup_micros = 1 << 63;
        assert!(observation.estimate().is_err());
    }
}
