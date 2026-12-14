//! Native in-memory repository and publication of compatible plans.
use crate::{Plan, plan::Row};
use std::{
    collections::BTreeMap,
    sync::{Arc, RwLock},
};

mod http;

// Lock order is always publication lease, then row. Publication takes the
// exclusive outer lease, so it can inspect retained rows without relocking them.
struct Live {
    plan: Plan,
    rows: BTreeMap<(String, String), RwLock<Row>>,
}

/// A running application backed by process-local, single-key transactions.
///
/// Clones share one revision and repository. Requests hold a shared publication
/// lease through response construction. Point reads share the row lock while
/// commands take it exclusively. Restarting loses all changes.
#[derive(Clone)]
pub struct Host(Arc<RwLock<Live>>);

impl Host {
    /// Create a fresh repository from the admitted seeds in `plan`.
    /// Use [`Self::publish`] to change rules while retaining the current rows.
    pub fn new(plan: Plan) -> Self {
        let rows = plan
            .seeds
            .iter()
            .map(|(id, row)| (id.clone(), RwLock::new(row.clone())))
            .collect();
        Self(Arc::new(RwLock::new(Live { plan, rows })))
    }

    /// Wait for current requests, validate every retained row and swap the plan.
    ///
    /// New requests see either the old revision or the complete replacement.
    /// A successful swap preserves current state, even for rows changed since startup.
    ///
    /// # Errors
    ///
    /// Returns an error for a poisoned lock, incompatible entity or state contracts,
    /// changed seeds, or a retained row that violates the new safety checks.
    /// A failed check leaves the installed plan and rows unchanged.
    pub fn publish(&self, plan: Plan) -> Result<(), String> {
        let mut live = self.0.write().map_err(|_| "repository unavailable")?;
        if live.plan.entity != plan.entity
            || !live.plan.same_state(&plan)
            || live.plan.seeds != plan.seeds
        {
            return Err(format!(
                "{}: incompatible entity, shape or seeds; restart explicitly to reset memory",
                plan.source
            ));
        }
        for (id, row) in &mut live.rows {
            if !plan.safe(row.get_mut().map_err(|_| "repository unavailable")?) {
                return Err(format!(
                    "{}: retained entity {id:?} violates invariant",
                    plan.source
                ));
            }
        }
        live.plan = plan;
        Ok(())
    }
}
