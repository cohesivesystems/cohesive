//! Closed-world resolution of an open set of adapters. A host supplies
//! trusted registrations. Artifacts can select one but cannot add evidence.
use super::{
    Check,
    codec::Target,
    model::check_target,
    runtime::{AdapterProfile, AdapterSelection},
    strict,
};
use serde::de::DeserializeOwned;
use std::collections::BTreeMap;

/// One family with a typed evidence language and its own factory signature.
/// Only admission uses the catalog. Prepared operations keep their reader.
pub struct AdapterCatalog<E, H> {
    family: Target,
    entries: BTreeMap<Target, (AdapterProfile<E>, H)>,
}

impl<E: DeserializeOwned + Eq, H> AdapterCatalog<E, H> {
    /// Start a host catalog for one versioned family reference encoded by Lean.
    /// # Errors
    /// Rejects malformed family identifiers and revisions.
    pub fn new(family: &str) -> Check<Self> {
        let family =
            strict::request_object(family.as_bytes()).map_err(|_| "invalid adapter family")?;
        Self::validate(&family)?;
        Ok(Self {
            family,
            entries: BTreeMap::new(),
        })
    }

    /// Register a trusted profile and a local handler. The declaration comes
    /// from the adapter package, never from an application requesting access.
    /// # Errors
    /// Rejects invalid profiles, other families and duplicate provider revisions.
    pub fn register(&mut self, declaration: &str, handler: H) -> Check<()> {
        self.register_checked(declaration, handler, |_| Ok(()))
    }

    // Family-specific invariants must hold before the revision becomes visible.
    // Use the same strict decode and conflict check as ordinary registrations.
    pub(crate) fn register_checked(
        &mut self,
        declaration: &str,
        handler: H,
        validate: impl FnOnce(&E) -> Check<()>,
    ) -> Check<()> {
        let p: AdapterProfile<E> = strict::request_object(declaration.as_bytes())
            .map_err(|_| "invalid adapter profile")?;
        self.check(&p)?;
        if self.entries.contains_key(&p.provider) {
            return Err(format!(
                "duplicate adapter registration {}@{}",
                p.provider.id, p.provider.revision
            ));
        }
        validate(&p.capabilities)
            .map_err(|e| format!("adapter {}@{}: {e}", p.provider.id, p.provider.revision))?;
        self.entries.insert(p.provider.clone(), (p, handler));
        Ok(())
    }

    fn check(&self, p: &AdapterProfile<E>) -> Check<()> {
        if p.family != self.family {
            return Err(format!(
                "expected adapter family {}@{}",
                self.family.id, self.family.revision
            ));
        }
        Self::validate(&p.provider)?;
        Self::validate(&p.schema)
    }

    fn validate(target: &Target) -> Check<()> {
        check_target(target)?;
        if target.id.trim_ascii().is_empty() || target.id.contains('\0') {
            return Err("invalid adapter identity".into());
        }
        Ok(())
    }

    /// Select a handler from a serialized Lean selection. The handler still
    /// owns strict settings decoding and the family's capability checks.
    /// # Errors
    /// Rejects invalid selections, missing revisions and changed evidence.
    pub fn select(&self, bytes: &[u8]) -> Check<(&H, serde_json::Value)> {
        let selection: AdapterSelection<E> =
            strict::request_object(bytes).map_err(|_| "invalid adapter selection")?;
        if !selection.settings.is_object() {
            return Err("expected adapter settings object".into());
        }
        Ok((self.resolve(&selection.profile)?, selection.settings))
    }

    pub(crate) fn resolve(&self, requested: &AdapterProfile<E>) -> Check<&H> {
        self.check(requested)?;
        let key = &requested.provider;
        let Some((registered, handler)) = self.entries.get(key) else {
            return Err(format!("unavailable adapter {}@{}", key.id, key.revision));
        };
        if registered != requested {
            return Err(format!(
                "adapter schema or capabilities differ for {}@{}",
                key.id, key.revision
            ));
        }
        Ok(handler)
    }
}
