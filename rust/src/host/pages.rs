//! Page evaluation accepts a single trusted adapter profile, never artifact-supplied evidence.
pub(crate) mod coordinator;
pub(crate) mod external;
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
    /// Bind a verified incremental page to a single trusted source.
    /// The adapter supplies the configured physical unit factor and live observations.
    /// # Errors
    /// Rejects profile, factor, capability or route mismatches before accepting rows.
    pub fn bind(
        bytes: &[u8],
        factor: u64,
        observed: &[PageSourceGuarantee],
    ) -> Result<Self, String> {
        use crate::plan::{Artifact, package_raw, strict::Exact};
        let (_, raw) = Artifact::verified_parts(bytes)?;
        let Exact(value) = serde_json::from_str(raw).map_err(|e| e.to_string())?;
        let spec: infra::PageSpec<&serde_json::value::RawValue> =
            serde_json::from_str(raw).map_err(|e| e.to_string())?;
        if spec.profile != infra::PAGE_PROFILE || value != serde_json::json!(spec) {
            return Err("invalid page profile".into());
        }
        if factor != spec.unit_factor
            || factor == 0
            || i64::try_from(factor).is_err()
            || (spec.online && factor == 1)
        {
            return Err("incompatible page unit factor".into());
        }
        check(
            infra::page_needs((true, true, factor != 1, spec.online)).to_vec(),
            observed,
        )?;
        let app = Application::load(package_raw(spec.program)?.as_bytes())?;
        let route = app
            .routes
            .iter()
            .find(|r| r.name == spec.endpoint)
            .ok_or("missing page endpoint")?;
        if !matches!(&route.binding,HttpBinding::View(v) if v.publishable())
            || !matches!(&app.ops[route.operation].action, Action::Catalog(_))
        {
            return Err("expected a bounded ordered catalog view".into());
        }
        Ok(Self {
            app,
            endpoint: spec.endpoint,
        })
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

#[test]
fn page_binding_fails_before_loading_an_incompatible_program() {
    let model = serde_json::json!({
        "profile":infra::PAGE_PROFILE,"endpoint":"picks","unitFactor":1000,
        "online":true,"program":{}
    });
    let raw = serde_json::value::to_raw_value(&model).unwrap();
    let envelope = crate::plan::package_raw(&raw).unwrap();
    let reason = |factor| {
        PageEvaluator::bind(envelope.as_bytes(), factor, POSTGRES)
            .err()
            .unwrap()
    };
    assert!(reason(1).contains("unit factor"));
    assert!(reason(1000).contains("WriterIntent"));
    let altered = envelope.replace("picks", "other");
    assert!(PageEvaluator::bind(altered.as_bytes(), 1000, POSTGRES).is_err());
}
