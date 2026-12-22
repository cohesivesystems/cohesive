//! Page evaluation accepts a single trusted adapter profile, never artifact-supplied evidence.
use crate::{
    Application,
    plan::{
        application::{Action, HttpBinding},
        infra,
        view::Projected,
    },
};
use PageSourceGuarantee::*;
pub use infra::PageSourceGuarantee;
type Spec = infra::Infrastructure<
    infra::Placement,
    infra::ImportPlan,
    infra::BackfillPlan,
    infra::MaterializedTable,
>;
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
    spec: &Spec,
    observed: &[PageSourceGuarantee],
    online: bool,
) -> Result<(), String> {
    let scaled = spec
        .read_tables
        .iter()
        .flatten()
        .any(|t| t.scaled.is_some());
    let needs = infra::page_needs((
        spec.page_publication.is_some(),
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
/// The declared ordered page over a complete, partitioned adapter snapshot.
pub struct PageEvaluator {
    pub(crate) app: Application,
    pub(crate) endpoint: String,
}
impl PageEvaluator {
    /// Resolve fields and apply the original query, projection, ordering and limit.
    /// # Errors
    /// Rejects malformed snapshots, oversized input and failed projection.
    pub fn project(
        &self,
        partition: &str,
        key: String,
        rows: serde_json::Value,
    ) -> Result<serde_json::Value, String> {
        let route = self
            .app
            .routes
            .iter()
            .find(|r| r.name == self.endpoint)
            .ok_or("missing page route")?;
        let HttpBinding::View(view) = &route.binding else {
            return Err("expected page view".into());
        };
        let Action::Catalog(q) = &self.app.ops[route.operation].action else {
            return Err("expected page query".into());
        };
        if partition.is_empty() || key.is_empty() {
            return Err("missing page identity".into());
        }
        let tables = q.snapshot_tables(
            partition,
            serde_json::from_value(rows).map_err(|e| e.to_string())?,
        )?;
        if tables.iter().map(Vec::len).sum::<usize>() > 20000 {
            return Err("page snapshot exceeds row limit".into());
        }
        let Projected::Body(body) =
            view.project(q.evaluate_rows(&view.arguments(key), &tables)?)?
        else {
            return Err("invalid page".into());
        };
        if serde_json::to_vec(&body).map_err(|e| e.to_string())?.len() as u64 > view.max_bytes {
            return Err("oversized page".into());
        }
        Ok(body)
    }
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
