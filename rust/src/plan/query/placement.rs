//! Policy grants permission to consider a placement. Only a successful
//! adapter lowering supplies evidence that a particular query fits it.
use super::{access::Lookup, batch::Batch, *};
pub(super) use crate::plan::codec::placement::{
    Action, AggregateContract, Limits, Parameter, RejectionCode, Stage,
};
use crate::plan::codec::placement::{
    Candidate, Consistency, Decision, Deployment, Location, Manifest, Policy, Rejection, VERSION,
};
use std::sync::OnceLock;

/// Stable, machine-readable rejection attached to an occurrence in the
/// logical tree. The enclosing report carries the Lean declaration.
pub(super) struct Issue {
    code: RejectionCode,
    node: String,
    reason: String,
}
pub(super) type Admission<T> = Result<T, Issue>;

pub(super) fn reject(code: RejectionCode, node: &str, reason: impl Into<String>) -> Issue {
    Issue {
        code,
        node: node.to_owned(),
        reason: reason.into(),
    }
}

pub(super) fn unsupported_page(path: &str) -> Issue {
    reject(
        RejectionCode::Pagination,
        path,
        "ordered pages require a complete local snapshot or a certified total database order",
    )
}

impl Limits {
    pub(super) fn validate(&self) -> Check<()> {
        if [
            self.rows,
            self.bytes,
            self.batch_size,
            self.round_trips,
            self.fan_out,
            self.output_rows,
        ]
        .contains(&0)
            || self.round_trips < 2
        {
            return Err("positive limits and at least two round trips required".into());
        }
        Ok(())
    }
}

impl Stage {
    pub(super) fn local(node: &'static str, action: Action) -> Self {
        Self {
            node: node.into(),
            location: "memory".into(),
            action,
        }
    }

    fn decision(&self) -> Option<Decision> {
        match self.action {
            Action::Evaluate { .. } => Some(Decision::Native),
            Action::Statement(_) | Action::PartitionBatch { .. } => Some(Decision::Constrained),
            Action::OrderedLeftJoin { .. } => Some(Decision::Composed),
            Action::Transfer { .. } | Action::DistinctKeys { .. } => None,
        }
    }
}

pub(super) enum Strategy {
    Memory,
    Statement(sql::Dialect),
    Split(Batch),
    Unavailable,
}

/// Placement decision pinned to an admitted query. The report includes
/// rejected alternatives even if another strategy succeeded.
pub struct PhysicalPlan<'q> {
    pub(super) query: &'q QueryPlan,
    pub(super) strategy: Strategy,
    pub(super) manifest: Manifest,
    report: OnceLock<Json>,
}

impl PhysicalPlan<'_> {
    /// Return deterministic, parameter-free evidence suitable for review.
    pub fn explain(&self) -> &Json {
        self.report.get_or_init(|| json!(self.manifest))
    }

    /// Whether the deployment satisfies the selected physical recipe.
    /// A database plan still requires a provider to run its statement.
    pub fn available(&self) -> bool {
        !matches!(self.strategy, Strategy::Unavailable)
    }

    pub(super) fn check_pin(&self, expected: &str) -> Check<()> {
        if self.fingerprint() != expected {
            return Err("stale physical plan".into());
        }
        Ok(())
    }

    /// SHA-256 over logical identity, planning profile, policy, mappings and decision.
    pub fn fingerprint(&self) -> &str {
        &self.manifest.physical
    }
}

impl QueryPlan {
    /// Bind without inspecting any rows. Invalid configuration is an error.
    /// Unsupported plans carry source-linked rejection evidence in the report.
    /// Pass no deployment for the explicit caller-owned snapshot target.
    pub fn place(&self, configuration: Option<&[u8]>) -> Check<PhysicalPlan<'_>> {
        let deployment: Deployment = match configuration {
            Some(bytes) => serde_json::from_slice(bytes)
                .map_err(|e| format!("{}: deployment: {e}", self.source))?,
            None => Deployment {
                policy: Policy::Memory,
                consistency: Consistency::SingleSnapshot,
                bindings: vec![],
            },
        };
        let mut bindings = BTreeMap::new();
        for mut b in deployment.bindings {
            b.adapter.normalize();
            if let Some(previous) = bindings.insert(b.id.clone(), b) {
                return Err(format!(
                    "{}: duplicate binding '{}'",
                    self.source, previous.id
                ));
            }
        }
        let mut requirements = self.demands();
        let mut rejected = Vec::new();
        let mut stages = Vec::new();
        let mut page_index = None;
        let mut page_inputs = BTreeMap::new();
        let mut select = || -> Admission<Strategy> {
            if matches!(deployment.policy, Policy::Memory) {
                if !bindings.is_empty() {
                    return Err(reject(
                        RejectionCode::Policy,
                        "root",
                        "memory policy requires caller-owned snapshots without remote bindings",
                    ));
                }
                stages.push(Stage::local(
                    "root",
                    Action::Evaluate {
                        work_limit: Self::WORK_LIMIT,
                    },
                ));
                return Ok(Strategy::Memory);
            }
            if let Node::Page(input, page) = &self.plan {
                let (dialect, stage) = sql::page::compile(
                    self,
                    &bindings,
                    input,
                    page,
                    &mut page_index,
                    &mut page_inputs,
                )?;
                stages.push(stage);
                return Ok(Strategy::Statement(dialect));
            }
            // Pushing a limit through another operator could hide ties or errors.
            if let Some(page) = requirements.iter().find(|r| {
                matches!(
                    r.demand,
                    crate::plan::codec::placement::Demand::OrderedPage { .. }
                )
            }) {
                return Err(unsupported_page(&page.node));
            }
            if let Some(plan) = aggregate::Plan::resolve(self, &bindings)? {
                let (dialect, stage) = plan.compile(self)?;
                stages.push(stage);
                return Ok(Strategy::Statement(dialect));
            }
            let access = Lookup::resolve(self, &bindings)?;
            match access.statement() {
                Ok((dialect, stage)) => {
                    stages.push(stage);
                    return Ok(Strategy::Statement(dialect));
                }
                Err(issue) => rejected.push((Candidate::Database, issue)),
            }
            let Policy::BoundedMixed(limits) = deployment.policy else {
                return Err(reject(
                    RejectionCode::Policy,
                    "root",
                    "databaseOnly prohibits local residuals",
                ));
            };
            if deployment.consistency != Consistency::Independent {
                return Err(reject(
                    RejectionCode::Consistency,
                    "root",
                    "split acquisition cannot guarantee a single snapshot",
                ));
            }
            let (batch, steps) = access.split(limits)?;
            stages = steps;
            Ok(Strategy::Split(batch))
        };
        let strategy = select().unwrap_or_else(|issue| {
            rejected.push((Candidate::Deployment, issue));
            Strategy::Unavailable
        });
        let (location, decision) = match strategy {
            Strategy::Memory => (Location::Memory, Decision::Native),
            Strategy::Statement(_dialect) => (Location::Database, Decision::Constrained),
            Strategy::Split(_) => (Location::Mixed, Decision::Composed),
            Strategy::Unavailable => (Location::Unavailable, Decision::Unavailable),
        };
        let rejected = rejected
            .into_iter()
            .map(|(candidate, issue)| Rejection {
                candidate,
                code: issue.code,
                node: issue.node,
                reason: issue.reason,
            })
            .collect();
        let methods = bindings
            .iter()
            .map(|(id, b)| (id.clone(), b.adapter.methods()))
            .collect();
        // A statement covers its whole subtree. The local mixed join consumes
        // two remote subtrees. Keep the logical occurrence path on every stage.
        for node in &mut requirements {
            let covering = stages
                .iter()
                .enumerate()
                .filter(|(_, s)| node.node.starts_with(&s.node))
                .filter_map(|(i, s)| s.decision().map(|d| (i, s.node.len(), d)))
                .max_by_key(|(_, length, _)| *length);
            if let Some((i, _, d)) = covering {
                node.stage = Some(i);
                node.decision = d;
            }
        }
        let mut manifest = Manifest {
            planner: VERSION.into(),
            query: self.target.clone(),
            source: self.source.clone(),
            logical: self.revision.clone(),
            policy: deployment.policy,
            consistency: deployment.consistency,
            methods,
            bindings,
            requirements,
            location,
            decision,
            stages,
            page_index,
            page_inputs: (!page_inputs.is_empty()).then_some(page_inputs),
            rejected,
            physical: String::new(),
        };
        // v4 hashes sorted object keys, independent of Rust declaration order.
        // Only the host's freshly compiled stages can reach a live reader.
        let mut evidence = json!(manifest);
        evidence
            .as_object_mut()
            .expect("manifest object")
            .remove("physical");
        manifest.physical = super::super::fingerprint(&evidence.to_string());
        Ok(PhysicalPlan {
            query: self,
            strategy,
            manifest,
            report: OnceLock::new(),
        })
    }
}
