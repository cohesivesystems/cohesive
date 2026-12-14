//! Native in-memory repository and publication of compatible plans.
use crate::{Plan, plan::Row};
use std::{
    collections::BTreeMap,
    sync::{Arc, RwLock},
};

mod http;
#[cfg(unix)]
mod journal;
mod queries;
mod runtime;
pub use runtime::Runtime;

// The publication lease protects the whole request. Hold the index only to
// insert or clone a row handle, releasing it before waiting for a row lock.
// Exclusive publication can inspect every row without competing requests.
struct Live {
    plan: Plan,
    index: Repository,
}

struct Index {
    rows: BTreeMap<(String, String), Arc<RwLock<Row>>>,
    last_id: u64,
}

struct Repository(RwLock<Index>);

impl Repository {
    fn new(plan: &Plan) -> Self {
        let rows = plan
            .seeds
            .iter()
            .map(|(id, row)| (id.clone(), Arc::new(RwLock::new(row.clone()))))
            .collect();
        Self(RwLock::new(Index { rows, last_id: 0 }))
    }

    fn lookup(&self, key: &(String, String)) -> Result<Option<Arc<RwLock<Row>>>, &'static str> {
        let index = self.0.read().map_err(|_| "repository unavailable")?;
        Ok(index.rows.get(key).cloned())
    }

    /// Allocate and insert under one exclusive index lock. IDs are local to
    /// this process. A lost reply followed by a retry creates another row.
    fn create(
        &self,
        partition: &str,
        candidate: impl FnOnce(&str) -> Option<Row>,
    ) -> Result<String, &'static str> {
        let mut index = self.0.write().map_err(|_| "repository unavailable")?;
        loop {
            index.last_id = index.last_id.checked_add(1).ok_or("ID space exhausted")?;
            let id = index.last_id.to_string();
            let key = (partition.to_owned(), id.clone());
            if let std::collections::btree_map::Entry::Vacant(entry) = index.rows.entry(key) {
                let row = candidate(&id).ok_or("unsafe generated row")?;
                entry.insert(Arc::new(RwLock::new(row)));
                return Ok(id);
            }
        }
    }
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
        let index = Repository::new(&plan);
        Self(Arc::new(RwLock::new(Live { plan, index })))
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
        live.index.validate(&live.plan, &plan)?;
        live.plan = plan;
        Ok(())
    }
}

impl Repository {
    fn validate(&self, previous: &Plan, plan: &Plan) -> Result<(), String> {
        if previous.entity != plan.entity
            || !previous.same_state(plan)
            || previous.seeds != plan.seeds
        {
            return Err(format!(
                "{}: incompatible entity, shape or seeds; restart explicitly to reset memory",
                plan.source
            ));
        }
        let index = self.0.read().map_err(|_| "repository unavailable")?;
        for (id, row) in &index.rows {
            let snapshot = row.read().map_err(|_| "repository unavailable")?;
            if !plan.safe(&snapshot) {
                return Err(format!(
                    "{}: retained entity {id:?} violates invariant",
                    plan.source
                ));
            }
        }
        Ok(())
    }
}
