//! Policy grants permission to consider a placement. Only a successful
//! adapter lowering supplies evidence that a particular query fits it.
use super::{batch::Batch, *};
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

/// Versioned adapter contracts. A batched key reader cannot answer a relational
/// request just because it happens to be deployed beside a SQL source.
#[derive(Clone, Copy, Deserialize, Serialize, PartialEq, Eq, PartialOrd, Ord)]
#[serde(rename_all = "camelCase")]
pub(super) enum Profile {
    Postgres16OrderedV1,
    PartitionBatchV1,
}

#[derive(Deserialize, Serialize, PartialEq, Eq, PartialOrd, Ord, Clone, Copy)]
#[serde(rename_all = "camelCase")]
enum Guarantee {
    PartitionScope,
    Complete,
    OrderedBag,
    BinaryText,
    ExactI64,
    StatementSnapshot,
}

/// Access methods are narrow contracts. Statement rendering remains the
/// final check for supported predicates, projection shapes and parameter types.
#[derive(Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub(super) enum Method {
    ScopedLookup,
    OrderedLeftJoin,
    PartitionBatch,
}

impl Profile {
    fn methods(self) -> &'static [Method] {
        use Method::*;
        match self {
            Self::Postgres16OrderedV1 => &[ScopedLookup, OrderedLeftJoin],
            Self::PartitionBatchV1 => &[PartitionBatch],
        }
    }

    fn guarantees(self) -> impl Iterator<Item = Guarantee> {
        use Guarantee::*;
        [PartitionScope, Complete, OrderedBag, BinaryText, ExactI64]
            .into_iter()
            .chain(match self {
                Self::Postgres16OrderedV1 => Some(StatementSnapshot),
                Self::PartitionBatchV1 => None,
            })
    }
}

/// Trusted deployment evidence. The schema digest covers ordered fields, key
/// selectors, revision and referenced enum definitions. An index is an ordered
/// list of logical columns. Transfer permission is denied by default.
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub(super) struct Binding {
    pub id: String,
    schema: String,
    pub domain: String,
    pub profile: Profile,
    pub relation: String,
    indexes: BTreeSet<Vec<String>>,
    guarantees: BTreeSet<Guarantee>,
    #[serde(default)]
    pub transfer: BTreeSet<String>,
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

impl Binding {
    pub(super) fn supports(&self, method: Method) -> bool {
        self.profile.methods().contains(&method)
    }

    pub(super) fn validate(&self, q: &QueryPlan, index: usize, key: usize) -> Check<()> {
        let source = &q.sources[index];
        let fields = &source.entity.fields.0;
        if self.schema != q.schema(index) {
            return Err(format!("{}: stale source schema", self.id));
        }
        if self.domain.trim().is_empty() || self.relation.trim().is_empty() {
            return Err(format!("{}: missing execution domain or relation", self.id));
        }
        let required = [fields[source.partition].0.clone(), fields[key].0.clone()];
        if !self.indexes.iter().any(|cols| cols.starts_with(&required)) {
            return Err(format!("{}: missing scoped index {required:?}", self.id));
        }
        for g in self.profile.guarantees() {
            if !self.guarantees.contains(&g) {
                return Err(format!("{}: missing guarantee {}", self.id, json!(g)));
            }
        }
        Ok(())
    }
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
        statement: String,
        parameters: [String; 2],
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
    Statement,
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
        let mut select = || -> Check<Strategy> {
            if matches!(deployment.policy, Policy::Memory) {
                if !bindings.is_empty() {
                    return Err(
                        "memory policy requires caller-owned snapshots without remote bindings"
                            .into(),
                    );
                }
                stages.push(Stage::local(
                    "root",
                    Action::Evaluate {
                        work_limit: Self::WORK_LIMIT,
                    },
                ));
                return Ok(Strategy::Memory);
            }
            let access = postgres::Access::resolve(self, &bindings)?;
            match access.statement() {
                Ok(stage) => {
                    stages.push(stage);
                    return Ok(Strategy::Statement);
                }
                Err(reason) => {
                    rejected.push(json!({"candidate":"database","node":"root","reason":reason}))
                }
            }
            let Policy::BoundedMixed(limits) = deployment.policy else {
                return Err("databaseOnly prohibits local residuals".into());
            };
            if deployment.consistency != Consistency::Independent {
                return Err("split acquisition cannot guarantee a single snapshot".into());
            }
            let (batch, steps) = access.split(limits)?;
            stages = steps;
            Ok(Strategy::Split(batch))
        };
        let strategy = select().unwrap_or_else(|reason| {
            rejected.push(json!({"candidate":"deployment","node":"root","reason":reason}));
            Strategy::Unavailable
        });
        let (location, decision) = match strategy {
            Strategy::Memory => ("memory", "native"),
            Strategy::Statement => ("database", "constrained"),
            Strategy::Split(_) => ("mixed", "composed"),
            Strategy::Unavailable => ("unavailable", "unavailable"),
        };
        let profiles: BTreeMap<_, _> = bindings
            .values()
            .map(|b| {
                let p = b.profile;
                (
                    p,
                    json!({"methods":p.methods(),"requires":p.guarantees().collect::<Vec<_>>()}),
                )
            })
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
            "planner":"catalog-placement-v1","query":self.target,"source":self.source,
            "logical":self.revision,"policy":deployment.policy,"consistency":deployment.consistency,
            "profiles":profiles,"bindings":bindings,"requirements":requirements,"location":location,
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
