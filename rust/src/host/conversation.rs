//! The journal is both the serial decision authority and the durable mailbox.
//! One transaction makes the sender's receipt, receiver's message and next
//! registration visible. Authentication belongs to the calling adapter.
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
use serde_json::{Value as Json, json};

/// An admitted conversation. The caller supplies the resource at execution
/// and a trusted role separately from each untrusted message.
pub struct ProtocolRuntime {
    program: Program,
    publication: Publisher,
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
        let (program, binding) = Program::load(bytes)?;
        let publication = catalog.prepare_binding(binding, publication_needs(false, true))?;
        Ok(Self {
            program,
            publication,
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
        v
    }

    fn restore(&self, id: &str, r: PublicationRecord) -> Result<Cursor> {
        if r.binding != self.program.pin || r.digest != digest(&r.binding, &r.state) {
            return Err("protocol.incompatibleJournal".into());
        }
        self.program
            .restore(id, conversation::exact(&r.state)?)
            .map_err(rejection)
    }

    async fn read(&self, resource: &str, id: &str) -> Result<Cursor> {
        let name = self.program.key(id)?;
        self.restore(id, self.publication.store.inspect(resource, &name).await?)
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

    async fn apply(&self, resource: &str, id: &str, action: Action) -> Result<Cursor> {
        let turn = Turn {
            runtime: self,
            id,
            resource,
            key: self.program.key(id)?,
            action,
        };
        let (state, _) = execution::execute(&turn, &turn).await?;
        state.ok_or_else(|| "protocol.missingInstance".into())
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
struct Turn<'a> {
    runtime: &'a ProtocolRuntime,
    id: &'a str,
    resource: &'a str,
    key: String,
    action: Action,
}

impl Channel for Turn<'_> {
    type State = Option<Cursor>;
    type Writer = Box<dyn PublicationWriter>;

    async fn acquire(&self) -> Result<(Self::State, Self::Writer)> {
        let access = match self.action {
            Action::Start(_) => PublicationAccess::Provision,
            Action::Accept(_) => PublicationAccess::Advance,
        };
        let turn = self
            .runtime
            .publication
            .store
            .acquire(self.resource, &self.key, access)
            .await?;
        let state = turn
            .current
            .map(|r| self.runtime.restore(self.id, r))
            .transpose()?;
        Ok((state, turn.writer))
    }

    async fn commit(&self, writer: Self::Writer, state: &Self::State) -> Result<()> {
        let binding = self.runtime.program.pin.clone();
        let state = json!(state.as_ref().ok_or("protocol.missingInstance")?.record);
        writer
            .publish(PublicationRecord {
                digest: digest(&binding, &state),
                binding,
                state,
            })
            .await
    }
}

impl Computation<Self> for Turn<'_> {
    type Output = ();
    async fn compute(
        &self,
        state: &mut Option<Cursor>,
        _: &mut Box<dyn PublicationWriter>,
    ) -> Result<Option<()>> {
        let p = &self.runtime.program;
        match (&self.action, state.as_mut()) {
            (Action::Start(ms), Some(s)) if s.record.started_ms == *ms => Ok(None),
            (Action::Start(_), Some(_)) => Err("protocol.conflictingStart".into()),
            (Action::Start(ms), None) => {
                *state = Some(p.start(self.id, *ms).map_err(rejection)?);
                Ok(Some(()))
            }
            (Action::Accept(_), None) => Err("protocol.missingInstance".into()),
            (Action::Accept(o), Some(s)) => {
                Ok(s.accept(p, o.clone()).map_err(rejection)?.then_some(()))
            }
        }
    }
}
