//! The journal is both the serial decision authority and the durable mailbox.
//! One transaction makes the sender's receipt, receiver's message and next
//! registration visible. Authentication belongs to the calling adapter.
mod external;
mod participant;
use super::{
    execution::{self, Channel, Computation},
    publication::{PublicationAccess, PublicationRecord, PublicationWriter, Publisher, digest},
    storage::Result,
};
use crate::{
    PublicationCatalog,
    plan::{
        conversation::{self, Cursor, Input, Observation, Program, Rejection},
        runtime::publication_needs,
    },
};
pub use external::{ProtocolChannel, ProtocolChannels, ProtocolParticipant};
use serde_json::{Value as Json, json};
use std::{collections::BTreeMap, sync::Arc};

/// An admitted conversation. The caller supplies the resource at execution
/// and a trusted role separately from each untrusted message.
pub struct ProtocolRuntime {
    pub(super) program: Arc<Program>,
    publication: Arc<Publisher>,
    mailboxes: BTreeMap<String, Arc<Publisher>>,
}

fn rejection(reason: Rejection) -> String {
    format!(
        "protocol.{}",
        json!(reason).as_str().expect("Lean rejection token")
    )
}

impl ProtocolRuntime {
    /// Check a Lean protocol deployment and its selected store before any I/O.
    /// # Errors
    /// Reject incompatible graphs, projections, capabilities or artifact pins.
    pub fn load(bytes: &[u8]) -> Result<Self> {
        Self::load_with(bytes, &PublicationCatalog::builtins()?)
    }

    /// Admit a protocol with an explicit catalog of trusted publication providers.
    /// # Errors
    /// The same checks as [Self::load] apply to custom registrations.
    pub fn load_with(bytes: &[u8], catalog: &PublicationCatalog) -> Result<Self> {
        let (program, binding, roles) = Program::load(bytes)?;
        let mut mailboxes = BTreeMap::new();
        for b in roles {
            let (name, store) = b.into_parts();
            mailboxes.insert(
                name,
                Arc::new(catalog.prepare_binding(store, publication_needs(false, true))?),
            );
        }
        let publication = catalog.prepare_binding(binding, publication_needs(false, true))?;
        Ok(Self {
            program: Arc::new(program),
            publication: Arc::new(publication),
            mailboxes,
        })
    }

    /// Logical resource name to resolve to a file or connection string.
    pub fn resource(&self) -> &str {
        &self.publication.resource
    }

    /// Operator inspection of all actions, global decisions and role projections.
    pub fn explain(&self) -> Json {
        let mut v = self.program.explain();
        v["resource"] = json!(self.resource());
        v["kind"] = json!(self.publication.kind);
        if !self.mailboxes.is_empty() {
            v["mailboxes"] = json!(
                self.mailboxes
                    .iter()
                    .map(|(role, b)| json!({"role":role,"resource":b.resource,"kind":b.kind}))
                    .collect::<Vec<_>>()
            );
        }
        v
    }

    async fn read(&self, resource: &str, id: &str) -> Result<Cursor> {
        let name = self.program.key(id)?;
        let raw = verified(
            &self.program.pin,
            self.publication.store.inspect(resource, &name).await?,
        )?;
        self.program
            .restore(id, conversation::exact(&raw)?)
            .map_err(rejection)
    }

    /// Read the scheduler's current outcome or open registration and deadline.
    /// # Errors
    /// Reject missing, corrupt or incompatible histories and storage failures.
    pub async fn status(&self, resource: &str, id: &str) -> Result<Json> {
        Ok(self.read(resource, id).await?.status(&self.program))
    }

    /// Read only the specified role's accepted exchanges and active options.
    /// The caller must authorize access to this role and instance first.
    /// # Errors
    /// Reject unknown roles, invalid histories and storage failures.
    pub async fn view(&self, resource: &str, id: &str, role: &str) -> Result<Json> {
        self.read(resource, id).await?.view(&self.program, role)
    }

    async fn decide(
        &self,
        resource: &str,
        id: &str,
        action: Action,
    ) -> Result<(Cursor, Option<Rejection>)> {
        let turn = Turn {
            program: self.program.clone(),
            publisher: self.publication.clone(),
            id: id.into(),
            resource: resource.into(),
            key: self.program.key(id)?,
            access: if matches!(action, Action::Start(_)) {
                PublicationAccess::Provision
            } else {
                PublicationAccess::Advance
            },
            action,
        };
        let ((cursor, refusal), _) = execution::execute(&turn, &turn).await?;
        Ok((cursor.ok_or("protocol.missingInstance")?, refusal))
    }

    async fn apply(&self, resource: &str, id: &str, action: Action) -> Result<Cursor> {
        let (cursor, refusal) = self.decide(resource, id, action).await?;
        if let Some(reason) = refusal {
            return Err(rejection(reason));
        }
        Ok(cursor)
    }

    /// Start or recover the exact original execution with the same initial time.
    /// # Errors
    /// Reject a conflicting start, clock overflow or failed publication.
    pub async fn start(&self, resource: &str, id: &str, ms: u64) -> Result<Json> {
        Ok(self
            .apply(resource, id, Action::Start(ms))
            .await?
            .status(&self.program))
    }

    /// Atomically admit a message for an authorized role and return its local view.
    /// Repeat the same ticket and input after an uncertain commit.
    /// # Errors
    /// Reject forged senders, invalid or conflicting observations and storage failures.
    pub async fn send(&self, resource: &str, id: &str, role: &str, input: &[u8]) -> Result<Json> {
        let o = conversation::decode(input)?;
        self.program.sender(role, &o)?;
        self.apply(resource, id, Action::Accept(o))
            .await?
            .view(&self.program, role)
    }

    /// Report an explicit timer observation from a trusted scheduler.
    /// # Errors
    /// Reject non-timers, premature, stale or conflicting observations and storage failures.
    pub async fn timeout(&self, resource: &str, id: &str, input: &[u8]) -> Result<Json> {
        let o: Observation = conversation::decode(input)?;
        if o.input != Input::Timeout {
            return Err("protocol.expectedTimeout".into());
        }
        Ok(self
            .apply(resource, id, Action::Accept(o))
            .await?
            .status(&self.program))
    }
}

enum Action {
    Start(u64),
    Accept(Observation),
}

// Both authorities use the same pin, fence and publish-on-change rule.
// Every turn touches one database and ends before any transport operation.
struct Turn<A> {
    program: Arc<Program>,
    publisher: Arc<Publisher>,
    id: String,
    resource: String,
    key: String,
    access: PublicationAccess,
    action: A,
}

fn verified(pin: &str, r: PublicationRecord) -> Result<Json> {
    if r.binding != pin || r.digest != digest(&r.binding, &r.state) {
        return Err("protocol.incompatibleJournal".into());
    }
    Ok(r.state)
}

trait Decision {
    type State;
    fn restore(&self, p: &Program, id: &str, snapshot: Option<Json>) -> Result<Self::State>;
    fn record(program: &Program, state: &Self::State) -> Result<Json>;
    fn advance(&self, p: &Program, id: &str, state: &mut Self::State) -> Result<bool>;
}

impl<A: Decision> Channel for Turn<A> {
    type State = A::State;
    type Writer = Box<dyn PublicationWriter>;

    async fn acquire(&self) -> Result<(Self::State, Self::Writer)> {
        let acquired = self
            .publisher
            .store
            .acquire(&self.resource, &self.key, self.access)
            .await?;
        let raw = acquired
            .current
            .map(|r| verified(&self.program.pin, r))
            .transpose()?;
        Ok((
            self.action.restore(&self.program, &self.id, raw)?,
            acquired.writer,
        ))
    }

    async fn commit(&self, writer: Self::Writer, state: &Self::State) -> Result<()> {
        let binding = self.program.pin.clone();
        let state = A::record(&self.program, state)?;
        writer
            .publish(PublicationRecord {
                digest: digest(&binding, &state),
                binding,
                state,
            })
            .await
    }
}

impl<A: Decision> Computation<Self> for Turn<A> {
    type Output = ();
    async fn compute(
        &self,
        state: &mut A::State,
        _: &mut Box<dyn PublicationWriter>,
    ) -> Result<Option<()>> {
        Ok(self
            .action
            .advance(&self.program, &self.id, state)?
            .then_some(()))
    }
}

impl Decision for Action {
    type State = (Option<Cursor>, Option<Rejection>);

    fn restore(&self, p: &Program, id: &str, snapshot: Option<Json>) -> Result<Self::State> {
        let cursor = snapshot
            .map(|v| p.restore(id, conversation::exact(&v)?).map_err(rejection))
            .transpose()?;
        Ok((cursor, None))
    }

    fn record(program: &Program, (cursor, _): &Self::State) -> Result<Json> {
        let cursor = cursor.as_ref().ok_or("protocol.missingInstance")?;
        program.check_views(cursor)?;
        Ok(json!(cursor.record))
    }

    fn advance(&self, p: &Program, id: &str, (cursor, refusal): &mut Self::State) -> Result<bool> {
        match (self, cursor.as_mut()) {
            (Action::Start(ms), Some(s)) if s.record.started_ms == *ms => Ok(false),
            (Action::Start(_), Some(_)) => Err("protocol.conflictingStart".into()),
            (Action::Start(ms), None) => {
                *cursor = Some(p.start(id, *ms).map_err(rejection)?);
                Ok(true)
            }
            (Action::Accept(_), None) => Err("protocol.missingInstance".into()),
            (Action::Accept(o), Some(s)) => match s.accept(p, o.clone()) {
                Ok(changed) => Ok(changed),
                // Only stable negative evidence can settle a remote outbox.
                Err(reason @ (Rejection::Conflict | Rejection::Stale)) => {
                    *refusal = Some(reason);
                    Ok(false)
                }
                Err(reason) => Err(rejection(reason)),
            },
        }
    }
}
