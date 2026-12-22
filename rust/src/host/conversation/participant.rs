//! Split transport at the request and reply boundary. No participant
//! operation needs the authority's resource or holds a lock across an RPC.
use super::*;
use conversation::{Intent, Mailbox, SyncReply, SyncRequest};

enum Local {
    Open,
    Stage(Intent),
    Confirm(Box<SyncReply>),
}

struct Participant {
    role: String,
    operation: Local,
}

impl Decision for Participant {
    type State = Mailbox;
    fn restore(&self, p: &Program, id: &str, snapshot: Option<Json>) -> Result<Mailbox> {
        let mut mailbox = Mailbox {
            latest: None,
            pending: None,
        };
        if let Some(raw) = snapshot {
            let saved: Mailbox = conversation::exact(&raw)?;
            if let Some(reply) = saved.latest {
                p.validate_reply(id, &self.role, &reply)?;
                mailbox.pending = reply.request.pending.clone();
                mailbox.confirm(reply)?;
            }
            if let Some(intent) = saved.pending
                && !p.stage(id, &self.role, &mut mailbox, intent)?
            {
                return Err("protocol.incompatibleJournal".into());
            }
        }
        Ok(mailbox)
    }

    fn record(_: &Program, state: &Mailbox) -> Result<Json> {
        Ok(json!(state))
    }

    fn advance(&self, p: &Program, id: &str, state: &mut Mailbox) -> Result<bool> {
        match &self.operation {
            Local::Open => Ok(false),
            Local::Stage(intent) => p.stage(id, &self.role, state, intent.clone()),
            Local::Confirm(reply) => {
                p.validate_reply(id, &self.role, reply)?;
                state.confirm(*reply.clone())
            }
        }
    }
}

impl ProtocolRuntime {
    /// Maximum participant poll size in bytes, including a CLI line ending.
    pub const REQUEST_LIMIT: usize = conversation::REQUEST_LIMIT;
    /// Maximum coordinator reply size in bytes.
    pub const REPLY_LIMIT: usize = conversation::REPLY_LIMIT;

    fn publisher(&self, role: &str) -> Result<&Arc<Publisher>> {
        self.mailboxes
            .get(role)
            .ok_or_else(|| "protocol.unboundRole".into())
    }

    /// Local resource alias for an independently hosted role.
    /// # Errors
    /// Reject a role without a declared local publisher.
    pub fn mailbox_resource(&self, role: &str) -> Result<&str> {
        Ok(&self.publisher(role)?.resource)
    }

    async fn local(
        &self,
        resource: &str,
        id: &str,
        role: &str,
        operation: Local,
    ) -> Result<Mailbox> {
        let publisher = self.publisher(role)?;
        let key = format!(
            "{}:{}",
            self.program.key(id)?,
            crate::plan::fingerprint(&json!(role).to_string())
        );
        let turn = Turn {
            program: self.program.clone(),
            publisher: publisher.clone(),
            id: id.into(),
            resource: resource.into(),
            key,
            access: PublicationAccess::Provision,
            action: Participant {
                role: role.into(),
                operation,
            },
        };
        Ok(execution::execute(&turn, &turn).await?.0)
    }

    /// Inspect the local projection, last reply and outstanding send while offline.
    /// # Errors
    /// Reject invalid storage, role or instance evidence.
    pub async fn inbox(&self, resource: &str, id: &str, role: &str) -> Result<Json> {
        Ok(json!(self.local(resource, id, role, Local::Open).await?))
    }

    /// Commit a local choice before dispatch. Input contains a ticket and
    /// message. The coordinator supplies observation time.
    /// # Errors
    /// Reject an unauthorized or disabled send, changed forwarding payload,
    /// second pending intent or storage failure.
    pub async fn stage(&self, resource: &str, id: &str, role: &str, bytes: &[u8]) -> Result<Json> {
        let intent = conversation::decode(bytes)?;
        Ok(json!(
            self.local(resource, id, role, Local::Stage(intent)).await?
        ))
    }

    /// Produce the next poll, including the pending intent on every retry.
    /// # Errors
    /// Reject an invalid mailbox or resource failure.
    pub async fn request(&self, resource: &str, id: &str, role: &str) -> Result<Json> {
        let mailbox = self.local(resource, id, role, Local::Open).await?;
        Ok(json!(self.program.request(id, role, mailbox.pending)?))
    }

    /// Atomically install an authenticated coordinator reply locally. The
    /// adapter must authenticate its origin before calling this method.
    /// # Errors
    /// Reject unrelated, regressing or contradictory evidence and storage failures.
    pub async fn confirm(
        &self,
        resource: &str,
        id: &str,
        role: &str,
        bytes: &[u8],
    ) -> Result<Json> {
        let reply = conversation::decode(bytes)?;
        Ok(json!(
            self.local(resource, id, role, Local::Confirm(Box::new(reply)))
                .await?
        ))
    }

    /// Answer a poll on the decision authority. The adapter supplies an
    /// authorized role and instance and the arrival time in milliseconds.
    /// # Errors
    /// Reject malformed requests, time errors and unavailable journals.
    /// A failed call must leave the participant's send pending.
    pub async fn exchange(
        &self,
        resource: &str,
        id: &str,
        role: &str,
        ms: u64,
        bytes: &[u8],
    ) -> Result<Json> {
        self.publisher(role)?;
        let request: SyncRequest = conversation::decode(bytes)?;
        self.program.check_scope(id, role, &request)?;
        let (state, rejection) = if let Some(intent) = &request.pending {
            let obs = Observation {
                ticket: intent.ticket.clone(),
                input: intent.input.clone(),
                time_ms: ms,
            };
            self.decide(resource, id, Action::Accept(obs)).await?
        } else {
            (self.read(resource, id).await?, None)
        };
        let view = state.projection(&self.program, role)?;
        Ok(json!(SyncReply {
            request,
            position: state.record.history.len() as u64,
            view,
            rejection
        }))
    }
}
