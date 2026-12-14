//! Policy grants permission to consider a placement. Only a successful
//! adapter lowering supplies evidence that a particular query fits it.
use super::{access::Lookup, adapter::Binding, batch::Batch, *};
use serde::Serialize;

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct Deployment {
    policy: Policy,
    consistency: Consistency,
    bindings: Vec<Binding>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
enum Policy {
    Memory,
    DatabaseOnly,
    BoundedMixed(Limits),
}

#[derive(Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
enum Consistency {
    SingleSnapshot,
    Independent,
}

/// Stable, machine-readable rejection attached to an occurrence in the
/// logical tree. The enclosing report carries the Lean declaration.
#[derive(Serialize)]
pub(super) struct Issue {
    code: &'static str,
    node: String,
    reason: String,
}
pub(super) type Admission<T> = Result<T, Issue>;

pub(super) fn reject(code: &'static str, node: &str, reason: impl Into<String>) -> Issue {
    Issue {
        code,
        node: node.to_owned(),
        reason: reason.into(),
    }
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub(super) struct Limits {
    pub rows: usize,
    pub bytes: usize,
    pub batch_size: usize,
    pub round_trips: usize,
    pub fan_out: usize,
    pub output_rows: usize,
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

/// Scope and user arguments are separate namespaces even if an argument
/// happens to use the same spelling as the host's partition.
#[derive(Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) enum Parameter {
    Partition,
    Argument(String),
}

/// A pushed group returns one complete JSON result or one failure.
/// The input probe protects both work and exact accumulator bounds.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct AggregateContract {
    pub max_input_rows: usize,
    pub bounded_inputs: Vec<String>,
    pub correlation: Option<&'static str>,
    pub accumulator: &'static str,
    pub result: &'static str,
}

/// Stage roots identify the logical subtree they cover. Auxiliary transfer
/// steps have no independent logical operator.
#[derive(Serialize)]
pub(super) struct Stage {
    pub node: &'static str,
    pub location: String,
    #[serde(flatten)]
    pub action: Action,
}

#[derive(Serialize)]
#[serde(
    tag = "operation",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
pub(super) enum Action {
    Evaluate {
        work_limit: usize,
    },
    Statement {
        // The versioned adapter profile is already included in the pin.
        #[cfg(feature = "host")]
        #[serde(skip)]
        dialect: sql::Dialect,
        statement: String,
        parameters: Vec<Parameter>,
        #[serde(skip_serializing_if = "Option::is_none")]
        aggregate: Option<AggregateContract>,
    },
    Transfer {
        fields: Vec<String>,
    },
    DistinctKeys {
        field: String,
    },
    PartitionBatch {
        key: String,
        batch_size: usize,
        max_key_bytes: usize,
        fields: Vec<String>,
    },
    OrderedLeftJoin {
        limits: Limits,
        work_limit: usize,
    },
}

impl Stage {
    pub(super) fn local(node: &'static str, action: Action) -> Self {
        Self {
            node,
            location: "memory".into(),
            action,
        }
    }

    fn decision(&self) -> Option<&'static str> {
        match self.action {
            Action::Evaluate { .. } => Some("native"),
            Action::Statement { .. } | Action::PartitionBatch { .. } => Some("constrained"),
            Action::OrderedLeftJoin { .. } => Some("composed"),
            Action::Transfer { .. } | Action::DistinctKeys { .. } => None,
        }
    }
}

pub(super) enum Strategy {
    Memory,
    Statement(Box<Stage>),
    Split(Batch),
    Unavailable,
}

/// Placement decision pinned to an admitted query. The report includes
/// rejected alternatives even if another strategy succeeded.
pub struct PhysicalPlan<'q> {
    pub(super) query: &'q QueryPlan,
    pub(super) strategy: Strategy,
    report: Json,
}

impl PhysicalPlan<'_> {
    /// Return deterministic, parameter-free evidence suitable for review.
    pub fn explain(&self) -> &Json {
        &self.report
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
        self.report["physical"].as_str().expect("planner digest")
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
        for b in &deployment.bindings {
            if bindings.insert(b.id.as_str(), b).is_some() {
                return Err(format!("{}: duplicate binding '{}'", self.source, b.id));
            }
        }
        let mut rejected = Vec::new();
        let mut stages = Vec::new();
        let mut select = || -> Admission<Strategy> {
            if matches!(deployment.policy, Policy::Memory) {
                if !bindings.is_empty() {
                    return Err(reject(
                        "policy",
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
            if let Some(plan) = aggregate::Plan::resolve(self, &bindings)? {
                return Ok(Strategy::Statement(Box::new(plan.compile(self)?)));
            }
            let access = Lookup::resolve(self, &bindings)?;
            match access.statement() {
                Ok(stage) => return Ok(Strategy::Statement(Box::new(stage))),
                Err(issue) => rejected.push(("database", issue)),
            }
            let Policy::BoundedMixed(limits) = deployment.policy else {
                return Err(reject(
                    "policy",
                    "root",
                    "databaseOnly prohibits local residuals",
                ));
            };
            if deployment.consistency != Consistency::Independent {
                return Err(reject(
                    "consistency",
                    "root",
                    "split acquisition cannot guarantee a single snapshot",
                ));
            }
            let (batch, steps) = access.split(limits)?;
            stages = steps;
            Ok(Strategy::Split(batch))
        };
        let strategy = select().unwrap_or_else(|issue| {
            rejected.push(("deployment", issue));
            Strategy::Unavailable
        });
        let (location, decision) = match strategy {
            Strategy::Memory => ("memory", "native"),
            Strategy::Statement(_) => ("database", "constrained"),
            Strategy::Split(_) => ("mixed", "composed"),
            Strategy::Unavailable => ("unavailable", "unavailable"),
        };
        // Execution and explanation consume the same typed statement. Never
        // accept a serialized plan or parse SQL back out of a report.
        let stages = match &strategy {
            Strategy::Statement(stage) => std::slice::from_ref(stage.as_ref()),
            _ => stages.as_slice(),
        };
        let rejected: Vec<_> = rejected
            .into_iter()
            .map(|(candidate, issue)| {
                let mut detail = json!(issue);
                detail["candidate"] = json!(candidate);
                detail
            })
            .collect();
        let methods: BTreeMap<_, _> = bindings
            .iter()
            .map(|(id, b)| (*id, b.adapter.methods()))
            .collect();
        let mut requirements = self.demands();
        // A statement covers its whole subtree. The local mixed join consumes
        // two remote subtrees. Keep the logical occurrence path on every stage.
        for node in &mut requirements {
            let path = node["node"].as_str().expect("logical path");
            let covering = stages
                .iter()
                .enumerate()
                .filter(|(_, s)| path.starts_with(s.node))
                .filter_map(|(i, s)| s.decision().map(|d| (i, s.node.len(), d)))
                .max_by_key(|(_, length, _)| *length);
            if let Some((i, _, d)) = covering {
                node["stage"] = json!(i);
                node["decision"] = json!(d);
            } else {
                node["decision"] = json!("unavailable");
            }
        }
        let mut report = json!({
            "planner":"catalog-placement-v4","query":self.target,"source":self.source,
            "logical":self.revision,"policy":deployment.policy,"consistency":deployment.consistency,
            "methods":methods,"bindings":bindings,"requirements":requirements,"location":location,
            "decision":decision,"stages":stages,"rejected":rejected
        });
        report["physical"] = json!(super::super::fingerprint(&report.to_string()));
        Ok(PhysicalPlan {
            query: self,
            strategy,
            report,
        })
    }
}
