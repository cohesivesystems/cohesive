//! Native in-memory repository and publication of compatible plans.
use crate::{Plan, plan::Row};
use std::{
    collections::BTreeMap,
    sync::{Arc, Mutex, RwLock},
};

mod http;

struct Live {
    plan: Plan,
    rows: BTreeMap<(String, String), Mutex<Row>>,
}

/// One in-memory service and its replaceable application revision.
#[derive(Clone)]
pub struct Host(Arc<RwLock<Live>>);

impl Host {
    /// Initialize storage exactly once from the first plan's seeds.
    pub fn new(plan: Plan) -> Self {
        let rows = plan
            .seeds
            .iter()
            .map(|(id, row)| (id.clone(), Mutex::new(row.clone())))
            .collect();
        Self(Arc::new(RwLock::new(Live { plan, rows })))
    }

    /// Replace a compatible revision atomically, leaving the old one live on failure.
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
