//! One local journal turn, one bounded unary exchange, one local settlement.
//! A transport can fail after a remote commit. Only the echoed request and
//! the role's durable receipt can retire a staged send.
use super::{Json, ProtocolRuntime, Result, conversation};
use crate::{
    AdapterCatalog, PostgresApplication,
    plan::{Artifact, package_raw, strict},
};
use conversation::{ExchangeLimits, ExternalParticipant, SyncReply, SyncRequest};
use futures_util::future::BoxFuture;
use serde::de::DeserializeOwned;
use serde_json::{json, value::RawValue};
use std::time::Duration;

mod http;

/// A prepared transport for the versioned unary exchange port. Authenticate
/// both endpoints, preserve exact frames and bound the reply before buffering.
/// A dropped future cancels local I/O only. Never retry a different intent.
pub trait ProtocolChannel: Send + Sync {
    /// Perform one attempt. The trusted host resolves the endpoint and
    /// credential at runtime. Never retain credentials in journal evidence.
    fn exchange<'a>(
        &'a self,
        endpoint: &'a str,
        credential: &'a str,
        request: Vec<u8>,
    ) -> BoxFuture<'a, Result<Vec<u8>>>;
}

type Factory = Box<dyn Fn(Json) -> Result<Box<dyn ProtocolChannel>> + Send + Sync>;

/// Trusted channel implementations, independent of the role's storage adapter.
pub struct ProtocolChannels(AdapterCatalog<ExchangeLimits, Factory>);

impl ProtocolChannels {
    /// Start without any providers.
    /// # Errors
    /// Reject invalid generated family evidence.
    pub fn empty() -> Result<Self> {
        Ok(Self(AdapterCatalog::new(conversation::EXCHANGE_FAMILY)?))
    }

    /// Register the loopback HTTP/1 client, including trusted local TLS sidecars.
    /// # Errors
    /// Reject invalid generated provider evidence.
    pub fn builtins() -> Result<Self> {
        let mut catalog = Self::empty()?;
        catalog.register(
            conversation::LOOPBACK_HTTP,
            |_: conversation::LoopbackHttp| Ok(http::Http),
        )?;
        Ok(catalog)
    }

    /// Register a provider and its strict, offline settings decoder.
    /// # Errors
    /// Reject duplicate, incompatible or undersized registrations.
    pub fn register<S: DeserializeOwned, C: ProtocolChannel + 'static>(
        &mut self,
        profile: &str,
        prepare: impl Fn(S) -> Result<C> + Send + Sync + 'static,
    ) -> Result<()> {
        self.0.register_checked(
            profile,
            Box::new(move |value| {
                if !value.is_object() {
                    return Err("protocol.invalidSettings".into());
                }
                let settings =
                    serde_json::from_value(value).map_err(|_| "protocol.invalidSettings")?;
                Ok(Box::new(prepare(settings)?))
            }),
            |limits| {
                if limits.request_bytes < conversation::REQUEST_LIMIT as u64
                    || limits.reply_bytes < conversation::REPLY_LIMIT as u64
                {
                    return Err("protocol.insufficientChannel".into());
                }
                Ok(())
            },
        )
    }
}

/// A role-specific entry point. Only the embedded conversation pins the
/// local inbox. Route changes never silently adopt a different deployment.
pub struct ProtocolParticipant {
    runtime: ProtocolRuntime,
    role: String,
    endpoint: String,
    timeout: Duration,
    profile: crate::plan::runtime::AdapterProfile<ExchangeLimits>,
    transport: Box<dyn ProtocolChannel>,
    resource: String,
}

impl ProtocolParticipant {
    /// Admit a standalone role artifact with the built-in channel catalog.
    /// # Errors
    /// Reject invalid frames, unbound roles and incompatible channels.
    pub fn load(bytes: &[u8]) -> Result<Self> {
        Self::load_with(bytes, &ProtocolChannels::builtins()?)
    }

    /// Link trusted channel evidence and the exact nested deployment before I/O.
    /// # Errors
    /// Reject invalid frames, unknown providers, settings and unbound roles.
    pub fn load_with(bytes: &[u8], channels: &ProtocolChannels) -> Result<Self> {
        let (_, raw) = Artifact::verified_parts(bytes)?;
        let strict::Exact(value) =
            serde_json::from_str(raw).map_err(|_| "protocol.invalidParticipant")?;
        let spec: ExternalParticipant<&RawValue> =
            serde_json::from_str(raw).map_err(|_| "protocol.invalidParticipant")?;
        if json!(spec) != value {
            return Err("protocol.noncanonical".into());
        }
        if spec.endpoint.is_empty()
            || !spec
                .endpoint
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'_')
        {
            return Err("protocol.invalidEndpoint".into());
        }
        if !(1..=conversation::MAX_EXCHANGE_MS).contains(&spec.timeout_ms) {
            return Err("protocol.invalidTimeout".into());
        }
        let factory = channels.0.resolve(&spec.channel.profile)?;
        let transport = factory(spec.channel.settings)?;
        let runtime = ProtocolRuntime::load(package_raw(spec.protocol)?.as_bytes())?;
        let role = runtime.program.bound_role(&spec.role)?;
        let resource = runtime.mailbox_resource(&role)?.to_owned();
        Ok(Self {
            runtime,
            role,
            resource,
            transport,
            profile: spec.channel.profile,
            endpoint: spec.endpoint,
            timeout: Duration::from_millis(spec.timeout_ms),
        })
    }

    /// Logical channel resource. No endpoint address or secret is packaged.
    pub fn endpoint(&self) -> &str {
        &self.endpoint
    }

    /// Only this mailbox's storage alias is required by the participant.
    pub fn resource(&self) -> &str {
        &self.resource
    }

    /// Inspect this role's permissions, routing and journal pin without I/O.
    pub fn explain(&self) -> Json {
        json!({"role":self.role, "resource":self.resource, "protocol":self.runtime.program.target,
            "pin":self.runtime.program.pin, "endpoint":self.endpoint, "timeoutMs":self.timeout.as_millis(),
            "channel": self.profile, "participant":self.runtime.program.actor(&self.role).ok(),
            "owner": self.runtime.program.owners.get(&self.role)})
    }

    /// Read the retained local view without contacting the decision authority.
    /// # Errors
    /// Reject an incompatible mailbox or unavailable local store.
    pub async fn inbox(&self, local: &str, id: &str) -> Result<Json> {
        self.runtime.inbox(local, id, &self.role).await
    }

    /// Durably stage an enabled send. Synchronization retries this exact intent.
    /// # Errors
    /// Reject invalid intent, conflicting pending work or storage failure.
    pub async fn stage(&self, local: &str, id: &str, intent: &[u8]) -> Result<Json> {
        self.runtime.stage(local, id, &self.role, intent).await
    }

    async fn exchange(
        &self,
        endpoint: &str,
        credential: &str,
        request: SyncRequest,
    ) -> Result<SyncReply> {
        let bytes = serde_json::to_vec(&request).map_err(|e| e.to_string())?;
        let response = tokio::time::timeout(
            self.timeout,
            self.transport.exchange(endpoint, credential, bytes),
        )
        .await
        .map_err(|_| "protocol.exchangeTimeout")??;
        if response.len() > conversation::REPLY_LIMIT {
            return Err("protocol.oversize".into());
        }
        let reply: SyncReply = conversation::decode(&response)?;
        if reply.request != request {
            return Err("protocol.unmatchedReply".into());
        }
        Ok(reply)
    }

    /// Complete one poll or pending send for a standalone role. No lock spans I/O.
    /// # Errors
    /// Reject application-owned roles, transport failures and invalid evidence.
    /// On ambiguous failure retry from the same durable mailbox.
    pub async fn sync(
        &self,
        local: &str,
        id: &str,
        endpoint: &str,
        credential: &str,
    ) -> Result<Json> {
        if self.runtime.program.owners.contains_key(&self.role) {
            return Err("participant.applicationRequired".into());
        }
        let request = self.runtime.poll(local, id, &self.role).await?;
        let reply = self.exchange(endpoint, credential, request).await?;
        self.runtime
            .confirm_reply(local, id, &self.role, reply)
            .await
    }

    /// Complete one exchange through the owning application's transaction.
    /// The local pool supplies both the outbox snapshot and the eventual commit.
    /// # Errors
    /// Reject a mismatched owner before dispatch, invalid replies, channel
    /// errors or failed reactions. Failed settlement leaves the prefix retryable.
    pub async fn sync_application(
        &self,
        app: &PostgresApplication,
        id: &str,
        endpoint: &str,
        credential: &str,
    ) -> Result<Json> {
        let request = app
            .participant_poll(&self.runtime.program.pin, &self.role, id)
            .await?;
        let reply = self.exchange(endpoint, credential, request).await?;
        app.accept_participant(id, reply).await
    }
}

#[cfg(test)]
mod tests;
