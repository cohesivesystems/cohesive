//! Match every graph input to one registered provider before opening sessions.
pub(crate) mod providers;
mod requirements;
use super::{Check, Json, MaintenancePlan, MappingSource, valid_id};
use crate::plan::{
    adapters::AdapterCatalog,
    codec::placement::RootedTable,
    query::sql::rooted,
    runtime::{
        CHANGE_FEED_FAMILY, ChangeFeedBinding, ChangeFeedCursor, FeedCapabilities, FeedPlacement,
        FeedRequirements, RootedChange, SourceSettlement,
    },
};
use futures_util::future::BoxFuture;
use serde::de::DeserializeOwned;
use std::collections::{BTreeMap, BTreeSet};

pub(crate) const MAX_ROWS: usize = super::migration::ROWS;

/// Physical address and logical role of one prepared change feed.
pub struct FeedSource {
    /// Name expected on every returned change image.
    pub input: String,
    /// Logical connection name, resolved by the host.
    pub domain: String,
    /// Physical table, collection or other mapped extent.
    pub table: String,
}

/// A cold-start-safe, complete-image pull adapter. Implementations must
/// validate source incarnation on every call and keep credentials private.
/// A failed read cannot consume changes or acknowledge a new position.
pub trait ChangeFeedReader: Send + Sync {
    /// Read a complete writer-fenced baseline and its scoped starting position.
    fn baseline<'a>(
        &'a self,
        source: &'a FeedSource,
        url: &'a str,
    ) -> BoxFuture<'a, Check<(Vec<Json>, ChangeFeedCursor)>>;
    /// Return a single ordered page within the registered change limit and
    /// its next opaque token. Honor any advertised transaction boundaries.
    /// An empty page may advance only a proven idle watermark.
    fn next<'a>(
        &'a self,
        source: &'a FeedSource,
        url: &'a str,
        cursor: &'a ChangeFeedCursor,
    ) -> BoxFuture<'a, Check<(Vec<RootedChange>, String)>>;
    /// Idempotently acknowledge the already committed position. Cursor-only
    /// readers never receive this call. Missing feedback fails closed.
    fn settle<'a>(
        &'a self,
        _source: &'a FeedSource,
        _url: &'a str,
        _cursor: &'a ChangeFeedCursor,
    ) -> BoxFuture<'a, Check<()>> {
        Box::pin(async { Err("adapter does not support settlement".into()) })
    }
}

/// Access to one checked graph input during offline preparation.
pub struct FeedMapping<'a> {
    table: &'a RootedTable,
    input: &'a MappingSource,
    claims: &'a mut BTreeSet<(String, String, String)>,
}

impl FeedMapping<'_> {
    /// Logical key field within a row.
    pub fn key(&self) -> &str {
        &self.input.key
    }
    /// Mapped table or collection name.
    pub fn table(&self) -> &str {
        &self.table.table
    }
    /// Resolve direct aliases in logical field order.
    /// # Errors
    /// Rejects unknown, empty or ambiguous aliases and unsupported ordinals.
    pub fn columns(&self) -> Check<Vec<(String, String)>> {
        if self.table.ordinal.is_some() {
            return Err("unsupported feed ordinal".into());
        }
        let fields: Vec<_> = self
            .input
            .fields
            .0
            .iter()
            .map(|(k, _)| k.as_str())
            .collect();
        let names = rooted::aliases(self.table, &fields, |n| {
            if n.trim().is_empty() || n.contains('\0') {
                return Err("invalid feed field".into());
            }
            Ok(())
        })?;
        Ok(fields.into_iter().map(str::to_owned).zip(names).collect())
    }
    /// Reserve a provider-owned name within this connection during admission.
    /// # Errors
    /// Rejects a second use of the same kind and name.
    pub fn claim(&mut self, kind: &str, name: &str) -> Check<()> {
        if !self
            .claims
            .insert((self.table.domain.clone(), kind.to_owned(), name.to_owned()))
        {
            return Err(format!("duplicate {kind} {name} for {}", self.table.domain));
        }
        Ok(())
    }
}

type Factory =
    Box<dyn Fn(&mut FeedMapping<'_>, Json) -> Check<Box<dyn ChangeFeedReader>> + Send + Sync>;

/// Host-owned registrations for the complete-image pull family. Registration
/// is explicit and conflicts never replace an existing handler.
pub struct ChangeFeedCatalog(AdapterCatalog<FeedCapabilities, Factory>);

impl ChangeFeedCatalog {
    /// Start with no registered providers.
    /// # Errors
    /// Rejects an invalid generated family reference.
    pub fn empty() -> Check<Self> {
        Ok(Self(AdapterCatalog::new(CHANGE_FEED_FAMILY)?))
    }

    /// Pair a trusted Lean profile with its typed settings decoder and factory.
    /// Use a strict settings record. Preparation must perform no external I/O.
    /// # Errors
    /// Rejects invalid resource kinds, malformed delivery evidence, duplicate
    /// revisions and wrong-family registrations. Subscription-specific demands
    /// are checked when loading a deployment.
    pub fn register<C, R>(
        &mut self,
        profile: &str,
        prepare: fn(&mut FeedMapping<'_>, C) -> Check<R>,
    ) -> Check<()>
    where
        C: DeserializeOwned + 'static,
        R: ChangeFeedReader + 'static,
    {
        self.0.register_checked(
            profile,
            Box::new(move |mapping, settings| {
                if !settings.is_object() {
                    return Err("expected adapter settings object".into());
                }
                let config =
                    serde_json::from_value(settings).map_err(|_| "invalid adapter settings")?;
                Ok(Box::new(prepare(mapping, config)?))
            }),
            |evidence| {
                if evidence.resource_kind.trim_ascii().is_empty() {
                    return Err("feed.invalidEvidence resourceKind".into());
                }
                evidence.delivery.validate()
            },
        )
    }
}

pub(crate) struct Feed {
    pub id: String,
    pub source: FeedSource,
    pub reader: Box<dyn ChangeFeedReader>,
    pub max_changes: u64,
}

impl SourceSettlement {
    pub(crate) fn required(&self, name: &str) -> bool {
        match self {
            Self::Explicit => true,
            Self::Cursor => false,
            Self::Selected(names) => names.iter().any(|n| n == name),
        }
    }
}

impl MaintenancePlan {
    pub(crate) fn feeds(
        &self,
        bindings: Vec<ChangeFeedBinding<FeedPlacement>>,
        settlement: &SourceSettlement,
        requirements: &FeedRequirements,
        destination: (&str, &str),
        catalog: &ChangeFeedCatalog,
    ) -> Check<Vec<Feed>> {
        let plan = self.program();
        let mut inputs = plan.inputs();
        if let SourceSettlement::Selected(names) = settlement
            && (names.is_empty()
                || !names.is_sorted_by(|a, b| a < b)
                || names.iter().any(|n| !inputs.contains_key(n.as_str())))
        {
            return Err("expected distinct known settlement inputs in canonical order".into());
        }
        for pair in bindings.windows(2) {
            let (a, b) = (&pair[0], &pair[1]);
            if a.id == b.id {
                return Err(format!(
                    "duplicate change feed ID {} for inputs {} and {}",
                    a.id, a.provider.mapping.input, b.provider.mapping.input
                ));
            }
            if a.id > b.id {
                return Err("expected change feed IDs in canonical order".into());
            }
        }
        let mut claims = BTreeSet::new();
        let mut resources = BTreeSet::new();
        let mut domains = BTreeMap::from([(destination.0.to_owned(), destination.1.to_owned())]);
        let mut feeds = Vec::with_capacity(bindings.len());
        for ChangeFeedBinding { id, provider } in bindings {
            if !valid_id(&id) || id.len() > 128 {
                return Err("invalid change feed ID".into());
            }
            let FeedPlacement {
                mapping: table,
                adapter,
            } = provider;
            let name = &table.input;
            let input = inputs
                .remove(name.as_str())
                .ok_or_else(|| format!("duplicate or unknown feed {name}"))?;
            if !input.nullable.is_empty()
                || !valid_id(&table.domain)
                || table.domain.len() > 128
                || table.table.trim().is_empty()
                || table.table.contains('\0')
                || !resources.insert((table.domain.clone(), table.table.clone()))
            {
                return Err(format!("invalid or duplicate change source {name}"));
            }
            let prepare = catalog.0.resolve(&adapter.profile)?;
            let provider = adapter.profile.provider;
            let context = format!(
                "feed {id} input {name} via {}@{}",
                provider.id, provider.revision
            );
            let evidence = adapter.profile.capabilities;
            requirements.check(&evidence.delivery, &context)?;
            if settlement.required(name) != evidence.requires_receipt {
                return Err(format!(
                    "{context}: feed.settlementMismatch incompatible settlement for {name}"
                ));
            }
            let kind = evidence.resource_kind;
            if domains
                .insert(table.domain.clone(), kind.clone())
                .is_some_and(|prior| prior != kind)
            {
                return Err(format!("mixed feed providers for {}", table.domain));
            }
            let reader = prepare(
                &mut FeedMapping {
                    table: &table,
                    input,
                    claims: &mut claims,
                },
                adapter.settings,
            )
            .map_err(|e| format!("feed {id}: {e}"))?;
            feeds.push(Feed {
                id,
                reader,
                max_changes: evidence.delivery.max_changes,
                source: FeedSource {
                    input: table.input,
                    domain: table.domain,
                    table: table.table,
                },
            });
        }
        if let Some(name) = inputs.keys().next() {
            return Err(format!("missing change feed {name}"));
        }
        Ok(feeds)
    }
}
