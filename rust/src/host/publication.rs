//! One authority commits the whole bounded maintenance result. The adapter
//! owns isolation and durable visibility. Only the worker interprets state,
//! checks the pin and decides which provider receipt can be sent.
pub(super) mod postgres;
mod sqlite;

use super::storage::Result;
use crate::{
    AdapterCatalog,
    plan::{
        runtime::{
            AdapterSelection, MaintenanceGraph, POSTGRES_PUBLICATION, PUBLICATION_FAMILY,
            PublicationBinding, PublicationCapabilities, SQLITE_PUBLICATION, SourceSettlement,
            SubscriptionStore, publication_needs,
        },
        strict,
    },
};
use futures_util::future::BoxFuture;
use serde::{Deserialize, de::DeserializeOwned};
use serde_json::Value;

/// An indivisible generation. Stores must preserve the exact JSON values.
#[derive(Debug, PartialEq)]
pub struct PublicationRecord {
    /// Exact deployment fingerprint. A different deployment cannot adopt this record.
    pub binding: String,
    /// Working snapshot, outputs, checkpoints and any pending receipt.
    pub state: Value,
    /// Worker-computed digest covering binding and state.
    pub digest: String,
}

/// Bind a snapshot to the complete deployed model, in canonical JSON order.
pub(super) fn digest(pin: &str, value: &Value) -> String {
    crate::plan::fingerprint(&serde_json::to_string(&(pin, value)).expect("JSON values serialize"))
}

/// A single-use writer for the exact prior generation observed under exclusion.
/// Dropping it must leave no visible changes and release exclusion.
pub trait PublicationWriter: Send {
    /// Commit the entire candidate durably. Reject a changed prior generation.
    /// An ambiguous error requires rereading committed state on the next turn.
    fn publish(self: Box<Self>, next: PublicationRecord) -> BoxFuture<'static, Result<()>>;
}

/// Snapshot acquired together with ownership of this publication turn.
pub struct PublicationTurn {
    /// Absence is valid only on first provisioning.
    pub current: Option<PublicationRecord>,
    /// Authority to replace precisely the observed state.
    pub writer: Box<dyn PublicationWriter>,
}

/// Only explicit provisioning can install a new publication.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum PublicationAccess {
    /// Install storage and fence first use, retaining any prior generation.
    Provision,
    /// Acquire an existing publication to apply a page or settle a receipt.
    Advance,
}

/// Prepared publication adapter. The host resolves the resource at execution.
/// Publications are isolated by consumer name, including during first use.
pub trait PublicationStore: Send + Sync {
    /// Observe one committed generation without acquiring writer ownership.
    fn inspect<'a>(
        &'a self,
        resource: &'a str,
        name: &'a str,
    ) -> BoxFuture<'a, Result<PublicationRecord>>;

    /// Serialize workers before reading a source or confirming a receipt.
    /// Exclusion must survive until the returned writer is consumed or dropped.
    fn acquire<'a>(
        &'a self,
        resource: &'a str,
        name: &'a str,
        access: PublicationAccess,
    ) -> BoxFuture<'a, Result<PublicationTurn>>;
}

type Factory = Box<dyn Fn(Value) -> Result<Box<dyn PublicationStore>> + Send + Sync>;

/// Trusted registrations for the subscription publication family.
pub struct PublicationCatalog(AdapterCatalog<PublicationCapabilities, Factory>);

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct NoSettings {}

pub(crate) struct Publisher {
    pub resource: String,
    pub kind: String,
    pub store: Box<dyn PublicationStore>,
}

impl PublicationCatalog {
    /// Create a catalog with no providers.
    /// # Errors
    /// Rejects an invalid generated family reference.
    pub fn empty() -> Result<Self> {
        Ok(Self(AdapterCatalog::new(PUBLICATION_FAMILY)?))
    }

    /// Register the built-in PostgreSQL row and SQLite generation protocols.
    /// # Errors
    /// Rejects invalid or duplicate generated profiles.
    pub fn builtins() -> Result<Self> {
        let mut catalog = Self::empty()?;
        catalog.register(POSTGRES_PUBLICATION, |_: NoSettings| Ok(postgres::Store))?;
        catalog.register(SQLITE_PUBLICATION, |_: NoSettings| Ok(sqlite::Store))?;
        Ok(catalog)
    }

    /// Register an exact trusted profile and an offline settings decoder.
    /// The factory must perform no I/O. Use a strict settings type.
    /// # Errors
    /// Rejects malformed, foreign or duplicate profiles and noncanonical evidence.
    pub fn register<S, P>(
        &mut self,
        profile: &str,
        prepare: impl Fn(S) -> Result<P> + Send + Sync + 'static,
    ) -> Result<()>
    where
        S: DeserializeOwned,
        P: PublicationStore + 'static,
    {
        self.0.register_checked(
            profile,
            Box::new(move |settings| {
                if !settings.is_object() {
                    return Err("invalid publication settings".into());
                }
                let settings =
                    serde_json::from_value(settings).map_err(|_| "invalid publication settings")?;
                Ok(Box::new(prepare(settings)?))
            }),
            |c| {
                if c.resource_kind.trim().is_empty() || !c.guarantees.is_sorted_by(|a, b| a < b) {
                    return Err("publication.invalidEvidence".into());
                }
                Ok(())
            },
        )
    }

    pub(crate) fn prepare(
        &self,
        store: SubscriptionStore,
        graph: &MaintenanceGraph,
        settlement: &SourceSettlement,
    ) -> Result<Publisher> {
        let binding = match store {
            SubscriptionStore::Binding(b) => *b,
            // Keep deployed PostgreSQL checkpoints pinned to their original bytes.
            SubscriptionStore::Postgres(resource) => PublicationBinding {
                resource,
                adapter: AdapterSelection {
                    profile: strict::request_object(POSTGRES_PUBLICATION.as_bytes())
                        .map_err(|_| "invalid PostgreSQL publication profile")?,
                    settings: serde_json::json!({}),
                },
            },
        };
        let multiple = matches!(graph, MaintenanceGraph::Migration(ms) if ms.len() > 1);
        self.prepare_binding(
            binding,
            publication_needs(multiple, !matches!(settlement, SourceSettlement::Cursor)),
        )
    }

    pub(crate) fn prepare_binding(
        &self,
        binding: PublicationBinding,
        needs: &[crate::plan::runtime::PublicationGuarantee],
    ) -> Result<Publisher> {
        let PublicationBinding { resource, adapter } = binding;
        let factory = self.0.resolve(&adapter.profile)?;
        let caps = adapter.profile.capabilities;
        for fact in needs {
            if !caps.guarantees.contains(fact) {
                return Err(format!(
                    "publication.guaranteeUnavailable {resource} {}",
                    serde_json::json!(fact)
                ));
            }
        }
        Ok(Publisher {
            resource,
            kind: caps.resource_kind,
            store: factory(adapter.settings)?,
        })
    }
}
