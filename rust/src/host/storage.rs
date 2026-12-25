//! State and receipt publication for one pinned application and trusted
//! partition. The caller supplies occurrence identity separately from input.
//! A conditional conflict permits reconciliation. An ambiguous error escapes
//! without a retry, so callers can resolve it by repeating the same occurrence.
mod memory;
#[cfg(test)]
pub(super) mod tests;
pub use memory::MemoryCommands;

use crate::{
    Application, Plan,
    plan::{Capability, Object, Row, application::Action},
};
use serde_json::{Value as Json, json};

pub(super) type Result<T> = std::result::Result<T, String>;

pub(super) fn object(value: Json) -> Result<Object> {
    match value {
        Json::Object(fields) => Ok(fields),
        _ => Err("expected record".into()),
    }
}

// Keys are data, not URL segments. The public transport can be stricter.
pub(super) fn opaque(key: &str) -> bool {
    !key.trim().is_empty() && !key.contains('\0')
}

impl Application {
    pub(crate) fn receipt_requirement(&self) -> Result<Capability> {
        let receipts = self
            .receipts
            .as_ref()
            .ok_or("expected a state and receipt repository")?;
        Ok(if receipts.durable {
            Capability::DurableReceipts
        } else {
            Capability::AtomicReceipts
        })
    }

    pub(crate) fn has_serialized_roots(&self) -> bool {
        self.receipts
            .as_ref()
            .is_some_and(|r| !r.serialized.is_empty())
    }

    #[cfg(feature = "databases")]
    pub(crate) fn serialized_root(&self, root: usize) -> bool {
        self.receipts
            .as_ref()
            .is_some_and(|r| r.serialized.contains(&root))
    }

    // Both admission and deployment qualification consume the linked catalog,
    // including private commands that can only be reached through workflows.
    pub(super) fn storage_demands(&self) -> Result<impl Iterator<Item = Capability>> {
        let publication = self.receipt_requirement()?;
        let creation = self
            .ops
            .iter()
            .any(|op| matches!(op.action, Action::Create(_)))
            .then_some(Capability::CreateIfAbsent);
        let serialized = self
            .has_serialized_roots()
            .then_some(Capability::SerializedCommands);
        Ok(creation.into_iter().chain([publication]).chain(serialized))
    }

    // Validate the actual combination before constructing an adapter or
    // accepting traffic. Each row and its receipt share an authority.
    pub(super) fn for_storage(bytes: &[u8], capabilities: &[Capability]) -> Result<Self> {
        let app = Self::load(bytes)?;
        app.check_host_local()?;
        if !app.routes.is_empty() {
            return Err("in-memory receipt adapter requires named methods".into());
        }
        app.bind_storage(capabilities)
    }

    pub(super) fn bind_storage(self, capabilities: &[Capability]) -> Result<Self> {
        let mut app = self;
        for need in app.storage_demands()? {
            if !capabilities.contains(&need) {
                return Err(match need {
                    Capability::CreateIfAbsent => "storage cannot guarantee atomic absence".into(),
                    _ => format!("storage cannot provide {need:?}"),
                });
            }
        }
        for op in &mut app.ops {
            if let Action::Command(plan) = &mut op.action {
                if !plan.seeds.is_empty() || !plan.has_domain() {
                    return Err("expected declared roots with exclusively offline seeds".into());
                }
                plan.valid_key = opaque;
            }
        }
        Ok(app)
    }

    pub(super) fn method(&self, name: &str) -> Result<usize> {
        self.lines
            .get(name)
            .copied()
            .ok_or_else(|| format!("unknown method '{name}'"))
    }

    pub(super) fn decode(&self, plan: &Plan, id: &str, value: Json) -> Result<Row> {
        plan.stored(&self.partition, id, object(value)?)
    }

    pub(super) fn seed(&self, name: &str, key: &str, body: Json) -> Result<(String, Json)> {
        let op = &self.ops[self.method(name)?];
        if !matches!(op.action, Action::Query(_)) {
            return Err("expected seed point read".into());
        }
        let plan = self.root(op.root);
        let row = self.decode(plan, key, body)?;
        Ok((plan.entity.clone(), json!(plan.state.object(&row))))
    }

    pub(super) fn direct(&self, method: &str, args: Json) -> Result<(usize, Row)> {
        let i = self.method(method)?;
        let Action::Command(plan) = &self.ops[i].action else {
            return Err("expected command".into());
        };
        Ok((i, plan.command_row(args).map_err(|_| "invalid command")?))
    }

    pub(super) fn operation<'a>(
        &'a self,
        occurrence: Occurrence<'a>,
        index: usize,
        key: &'a str,
        cmd: &'a Row,
    ) -> Result<Operation<'a>> {
        if !opaque(occurrence.instance) || !opaque(key) {
            return Err("invalid occurrence or entity key".into());
        }
        let Action::Command(plan) = &self.ops[index].action else {
            return Err("expected command".into());
        };
        let initial = self
            .receipts
            .as_ref()
            .ok_or("missing receipt plan")?
            .creates
            .get(&index)
            .map(|&i| match &self.ops[i].action {
                Action::Create(c) => c.candidate(plan, key).ok_or("invalid initial candidate"),
                _ => Err("invalid initializer binding"),
            })
            .transpose()?;
        Ok(Operation {
            app: self,
            plan,
            initial,
            cmd,
            request: Request {
                occurrence,
                root: &plan.entity,
                key,
                operation: &plan.operation,
                payload: json!(plan.command.object(cmd)),
            },
        })
    }
}

/// Nonnegative steps are compiled workflow slots. Reserve disjoint addresses
/// for direct calls, generated-key initializers and import occurrences.
#[derive(Clone, Copy)]
pub(super) struct Occurrence<'a> {
    pub instance: &'a str,
    pub step: i64,
}

impl<'a> Occurrence<'a> {
    const DIRECT: i64 = -1;

    pub fn direct(instance: &'a str) -> Self {
        Self {
            instance,
            step: Self::DIRECT,
        }
    }

    /// An occurrence-keyed flow cannot collide with imports, public
    /// commands or nonnegative workflow task slots.
    #[cfg(feature = "databases")]
    pub fn flow(instance: &'a str) -> Self {
        Self { instance, step: -4 }
    }

    /// Import identities are unique across all documents in this store.
    #[cfg(feature = "databases")]
    pub fn imported(instance: &'a str) -> Self {
        Self { instance, step: -3 }
    }

    #[cfg(feature = "databases")]
    pub fn is_direct(self) -> bool {
        self.step == Self::DIRECT
    }
}

pub(super) struct Request<'a> {
    pub occurrence: Occurrence<'a>,
    pub root: &'a str,
    pub key: &'a str,
    pub operation: &'a str,
    pub payload: Json,
}

/// The deployment pins operation revisions, root schema and partition.
/// Values below are the remaining exact replay identity and retained result.
#[derive(Clone)]
#[cfg_attr(
    feature = "databases",
    derive(serde::Serialize, serde::Deserialize),
    serde(deny_unknown_fields)
)]
pub(super) struct Receipt {
    pub root: String,
    pub key: String,
    pub operation: String,
    pub payload: Json,
    pub decision: Json,
}

impl Receipt {
    fn reconcile(self, request: &Request<'_>) -> Result<Json> {
        if self.root != request.root
            || self.key != request.key
            || self.operation != request.operation
            || self.payload != request.payload
        {
            return Err("operation occurrence reused with different intent".into());
        }
        Ok(self.decision)
    }
}

pub(super) struct Operation<'a> {
    app: &'a Application,
    plan: &'a Plan,
    initial: Option<Row>,
    cmd: &'a Row,
    pub request: Request<'a>,
}

/// None means the transaction must fence absence. A rejection still needs
/// the same fence and an immutable receipt, but leaves the entity untouched.
pub(super) struct Candidate {
    pub version: Option<i64>,
    pub decision: Json,
}

impl Candidate {
    pub fn write(&self) -> Option<&Json> {
        (self.decision["applied"] == true).then(|| &self.decision["after"])
    }
}

// Each execution owns a short-lived session. Memory and Cosmos borrow a
// shared authority. PostgreSQL can carry one live transaction across calls.
pub(super) trait Store {
    async fn lookup(&mut self, id: Occurrence<'_>) -> Result<Option<Receipt>>;
    async fn read(&mut self, request: &Request<'_>) -> Result<Option<(i64, Json)>>;
    /// False means neither write was committed by this attempt.
    async fn publish(&mut self, request: &Request<'_>, candidate: &Candidate) -> Result<bool>;
}

impl Operation<'_> {
    pub fn decide(&self, current: Option<(i64, Json)>) -> Result<Option<Candidate>> {
        let (version, before) = match (current, &self.initial) {
            (Some((v, body)), None) => {
                (Some(v), self.app.decode(self.plan, self.request.key, body)?)
            }
            (None, Some(row)) => (None, row.clone()),
            _ => return Ok(None),
        };
        let decision = self.plan.decide(&before, self.cmd)?;
        Ok(Some(Candidate {
            version,
            decision: json!(decision.response(self.plan)),
        }))
    }

    pub async fn execute(&self, mut store: impl Store) -> Result<Option<Json>> {
        let req = &self.request;
        if let Some(found) = store.lookup(req.occurrence).await? {
            return found.reconcile(req).map(Some);
        }
        let candidate = self.decide(store.read(req).await?)?;
        if let Some(change) = &candidate
            && store.publish(req, change).await?
        {
            return Ok(candidate.map(|c| c.decision));
        }
        // A concurrent winner may have published between lookup and either
        // fence. Only matching evidence can turn that conflict into success.
        if let Some(found) = store.lookup(req.occurrence).await? {
            return found.reconcile(req).map(Some);
        }
        if self.initial.is_some() {
            Err("creation requires an absent subject".into())
        } else if candidate.is_some() {
            Err("entity version conflict".into())
        } else {
            Ok(None)
        }
    }
}
