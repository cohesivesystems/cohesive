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

impl Participant {
    fn replay(&self, p: &Program, id: &str, saved: Option<Mailbox>) -> Result<Mailbox> {
        let mut mailbox = Mailbox {
            latest: None,
            pending: None,
            settlements: p.owners.contains_key(&self.role).then(Vec::new),
        };
        if let Some(saved) = saved {
            if let Some(reply) = saved.latest {
                p.validate_reply(id, &self.role, &reply)?;
                mailbox.pending = reply.request.pending.clone();
                mailbox.confirm(reply)?;
            }
            let visible = mailbox.latest.as_ref().map_or(0, |r| r.view.messages.len());
            if saved.settlements.as_ref().map(Vec::len)
                != mailbox.settlements.as_ref().map(|_| visible)
            {
                return Err("participant.incompatibleReceipts".into());
            }
            mailbox.settlements = saved.settlements;
            if let Some(intent) = saved.pending
                && !p.stage(id, &self.role, &mut mailbox, intent)?
            {
                return Err("protocol.incompatibleJournal".into());
            }
        }
        Ok(mailbox)
    }
}

impl Decision for Participant {
    type State = Mailbox;
    fn restore(&self, p: &Program, id: &str, snapshot: Option<Json>) -> Result<Mailbox> {
        self.replay(
            p,
            id,
            snapshot.as_ref().map(conversation::exact).transpose()?,
        )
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

    pub(in crate::host) fn mailbox_key(&self, id: &str, role: &str) -> Result<String> {
        Ok(format!(
            "{}:{}",
            self.program.key(id)?,
            crate::plan::fingerprint(&json!(role).to_string())
        ))
    }

    // The original admission stores only the mailbox key. Recover the
    // conversation from the pinned receipt and check the reverse mapping.
    #[cfg(unix)]
    pub(in crate::host) fn admitting_mailbox(
        &self,
        role: &str,
        key: &str,
        current: PublicationRecord,
    ) -> Result<(String, Mailbox)> {
        let saved: Mailbox = conversation::exact(&verified(&self.program.pin, current)?)?;
        let id = saved
            .latest
            .as_ref()
            .ok_or("participant.missingReply")?
            .request
            .instance_id
            .clone();
        if self.mailbox_key(&id, role)? != key {
            return Err("participant.invalidOrigin".into());
        }
        let mailbox = Participant {
            role: role.into(),
            operation: Local::Open,
        }
        .replay(&self.program, &id, Some(saved))?;
        Ok((id, mailbox))
    }

    pub(in crate::host) fn restored_poll(
        &self,
        role: &str,
        id: &str,
        current: Option<PublicationRecord>,
    ) -> Result<SyncRequest> {
        let snapshot = current
            .map(|r| verified(&self.program.pin, r))
            .transpose()?;
        let mailbox = Participant {
            role: role.into(),
            operation: Local::Open,
        }
        .restore(&self.program, id, snapshot)?;
        self.program.request(id, role, mailbox.pending)
    }

    // The application borrows its own transaction. Reuse exactly the local
    // admission and replay checks before allowing any destination to run.
    pub(in crate::host) fn prepare_confirmation(
        &self,
        role: &str,
        id: &str,
        current: Option<PublicationRecord>,
        reply: SyncReply,
    ) -> Result<(Mailbox, bool)> {
        let operation = Participant {
            role: role.into(),
            operation: Local::Confirm(Box::new(reply)),
        };
        let pin = &self.program.pin;
        let raw = current.map(|r| verified(pin, r)).transpose()?;
        let mut mailbox = operation.restore(&self.program, id, raw)?;
        let change = operation.advance(&self.program, id, &mut mailbox)?;
        Ok((mailbox, change))
    }

    pub(in crate::host) fn confirmed_record(&self, mailbox: &Mailbox) -> Result<PublicationRecord> {
        let pin = &self.program.pin;
        let state = Participant::record(&self.program, mailbox)?;
        Ok(PublicationRecord {
            binding: pin.clone(),
            digest: digest(pin, &state),
            state,
        })
    }

    pub(in crate::host) fn postgres_role(&self, role: &str, connection: &str) -> Result<()> {
        let publisher = self.publisher(role)?;
        if publisher.resource != connection || publisher.kind != "postgres" {
            return Err("participant.wrongAuthority".into());
        }
        Ok(())
    }

    async fn local(
        &self,
        resource: &str,
        id: &str,
        role: &str,
        operation: Local,
    ) -> Result<Mailbox> {
        let publisher = self.publisher(role)?;
        if matches!(operation, Local::Confirm(_)) && self.program.owners.contains_key(role) {
            return Err("participant.applicationRequired".into());
        }
        let key = self.mailbox_key(id, role)?;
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
        Ok(json!(self.poll(resource, id, role).await?))
    }

    pub(super) async fn poll(&self, resource: &str, id: &str, role: &str) -> Result<SyncRequest> {
        let mailbox = self.local(resource, id, role, Local::Open).await?;
        self.program.request(id, role, mailbox.pending)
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
        self.confirm_reply(resource, id, role, conversation::decode(bytes)?)
            .await
    }

    pub(super) async fn confirm_reply(
        &self,
        resource: &str,
        id: &str,
        role: &str,
        reply: SyncReply,
    ) -> Result<Json> {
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
