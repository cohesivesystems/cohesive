//! Admission boundary shared by native execution and Wasm.
//!
//! `Artifact` borrows the model bytes for hashing. Generated codecs decode names and
//! wire contracts. Only `Plan` reaches the evaluators. Keep errors tied to the
//! source declaration and resolve names before executing user commands.
use serde_json::value::RawValue;
use std::collections::BTreeMap;

mod digest;
#[cfg(feature = "databases")]
pub(crate) use digest::append_hex;
pub(crate) use digest::{Fingerprint, fingerprint};

#[cfg(feature = "host")]
pub(crate) mod adapters;
pub(crate) mod application;
mod codec;
#[cfg(feature = "host")]
pub use codec::QueryPins;
pub(crate) use codec::runtime;
#[cfg(feature = "host")]
pub(crate) use codec::{Capability, journal};
#[cfg(feature = "databases")]
pub(crate) use codec::{ErrorBody, Target, infra};
#[cfg(test)]
mod codec_tests;
mod collection;
pub(crate) mod computation;
#[cfg(feature = "databases")]
pub(crate) mod conversation;
mod entities;
mod expressions;
#[cfg(feature = "databases")]
pub(crate) mod flow;
pub(crate) mod frame;
#[cfg(feature = "databases")]
pub(crate) mod import;
#[cfg(feature = "host")]
pub(crate) mod interaction;
#[cfg(feature = "databases")]
pub(crate) mod keyed;
mod model;
mod navigation;
#[cfg(feature = "databases")]
pub(crate) mod publication;
pub(crate) mod query;
mod reads;
pub(crate) mod rooted;
pub(crate) mod window;

#[cfg(feature = "host")]
pub(crate) mod realization;
#[cfg(feature = "host")]
pub(crate) mod schedule;
pub(crate) mod strict;
mod transitions;
mod typescript;
#[cfg(feature = "databases")]
pub(crate) use typescript::MAX_SAFE;
mod validation;
#[cfg(feature = "databases")]
pub(crate) mod view;

use codec::{OperationSpec, Repository, SharedState};
use expressions::{Bindings, Expr};
use model::{Catalog, Kind, Shape, Value, catalog, expect};
pub(crate) use model::{Object, Row};
use transitions::{Body, Outcome, Outputs, check_outcome};

type Check<T> = Result<T, String>;

/// Ordinal string comparison across HTTP pages and rooted collections.
fn ordinal(a: &str, b: &str) -> std::cmp::Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

/// Borrow the original model for digest checks and inner decoding.
pub(crate) type Artifact<'a> = codec::ArtifactEnvelope<&'a RawValue>;

/// An admitted transition. HTTP presentation belongs to its application routes.
pub(crate) struct Plan {
    // Opaque database identities need not be single ASCII route segments.
    pub(crate) valid_key: fn(&str) -> bool,
    enums: Catalog,
    validation: Option<validation::Prepared>,
    refinements: validation::Refinements,
    state_rules: Vec<validation::Rule<usize>>,
    pub(crate) entity: String,
    pub(crate) operation: String,
    pub(crate) source: String,
    pub(crate) state: Shape,
    pub(crate) command: Shape,
    domain: Option<entities::Prepared>,
    #[cfg(feature = "host")]
    pub(crate) seeds: BTreeMap<(String, String), Row>,
    outputs: Option<Outputs>,
    outcomes: BTreeMap<String, Outcome>,
    invariant: Expr<usize>,
    guards: Vec<(Expr<usize>, String)>,
    body: Body<usize>,
}

/// Wrap the compact model emitted by Lean in a JSON envelope with a SHA-256 digest.
///
/// Pass one JSON value without surrounding whitespace. The CLI trims the
/// exporter's trailing newline. Every byte of `model` contributes to the revision,
/// including the source location and verification marker.
///
/// This checks the JSON boundary. Use [`application::Application::load`] to check
/// application semantics before publishing.
///
/// # Errors
/// Returns an error for invalid JSON, surrounding whitespace or encoding failure.
pub fn package(model: &str) -> Check<String> {
    let raw: &RawValue = serde_json::from_str(model).map_err(|e| format!("artifact model: {e}"))?;
    if raw.get().len() != model.len() {
        return Err("expected a model without surrounding whitespace".into());
    }
    package_raw(raw)
}

/// Already serialized journal records can skip parsing their own JSON.
pub(crate) fn package_raw(model: &RawValue) -> Check<String> {
    serde_json::to_string(&Artifact {
        sha256: fingerprint(model.get()),
        model,
    })
    .map_err(|e| format!("artifact: {e}"))
}

impl<'a> Artifact<'a> {
    #[cfg(feature = "databases")]
    pub(crate) fn verified_parts(bytes: &'a [u8]) -> Check<(String, &'a str)> {
        if bytes.len() > codec::FRAME_LIMIT {
            return Err("artifact too large".into());
        }
        let artifact = Self::decode(bytes)?;
        Ok((artifact.sha256, artifact.model.get()))
    }

    /// Only expose verified inner bytes to the journal reader.
    #[cfg(feature = "host")]
    pub(crate) fn verified_model(bytes: &'a [u8]) -> Check<&'a str> {
        Ok(Self::decode(bytes)?.model.get())
    }

    pub(crate) fn decode(bytes: &'a [u8]) -> Check<Self> {
        let artifact: Artifact =
            serde_json::from_slice(bytes).map_err(|e| format!("artifact: {e}"))?;
        if fingerprint(artifact.model.get()) != artifact.sha256 {
            return Err("model SHA-256 mismatch".into());
        }
        Ok(artifact)
    }
}

impl OperationSpec {
    /// Validate every branch and seed, even if the first request cannot reach them.
    /// Publish the plan only after the full catalog and all slot indices agree.
    fn prepare(self, shared: SharedState, repository: Repository) -> Check<Plan> {
        let enums = catalog(self.version, self.enums.unwrap_or_default())?;
        if self.verification != "z3-unsat" {
            return Err("pending or unsupported verification".into());
        }
        if shared.repository != repository {
            return Err(format!(
                "{repository:?} repository cannot provide {:?}",
                shared.repository
            ));
        }
        if shared.entity.is_empty() || self.operation.is_empty() || self.source.is_empty() {
            return Err("missing identity or source".into());
        }

        let (state, domain) = match (self.version, shared.state, shared.domain) {
            (5..=7, None, Some(domain)) => {
                let (state, domain) = domain.prepare(&shared.entity, &enums)?;
                (state, Some(domain))
            }
            (1..=4 | 6..=7, Some(state), None) => {
                state.validate(&enums, false)?;
                (state, None)
            }
            _ => {
                return Err(
                    "invalid shared state: expected state for v1-v4, domain for v5 or exactly one for v6+".into(),
                );
            }
        };
        self.command.validate(&enums, self.version >= 3)?;
        if (self.version >= 3) != self.validation.is_some() {
            return Err("validation requires IR version 3 or later and vice versa".into());
        }
        if self.version < 5 && (self.version == 4) != self.refinements.is_some() {
            return Err("refinements require IR version 4 and vice versa".into());
        }
        let has_refinements = self.refinements.is_some();
        let refinements = self.refinements.unwrap_or_default();
        if self.version >= 4 && has_refinements && refinements.schemas.is_empty() {
            return Err("empty refinement catalog".into());
        }
        refinements.validate()?;
        let state_rules = refinements.rules(&state, &refinements.state)?;
        let validation = self
            .validation
            .map(|v| v.prepare(&self.command, &enums, &refinements))
            .transpose()?;
        if self.version < 7 && (self.version == 6) != self.outputs.is_some() {
            return Err("typed outputs require v6+ and are mandatory for v6".into());
        }
        let outcomes =
            transitions::outcomes(self.outputs.as_ref(), self.text_outcomes.as_deref(), &enums)?;
        let invariant = Bindings {
            arithmetic: false,
            state: &state,
            enums: &enums,
            command: &Shape(vec![]),
        }
        .checked(shared.invariant, Kind::Flag)
        .map_err(|e| format!("invariant: {e}"))?;
        let bindings = Bindings {
            arithmetic: self.version >= 7,
            state: &state,
            enums: &enums,
            command: &self.command,
        };
        let mut guards = Vec::with_capacity(self.guards.len());
        for (i, (p, r)) in self.guards.into_iter().enumerate() {
            check_outcome(&r, &outcomes)?;
            guards.push((
                bindings
                    .checked(p, Kind::Flag)
                    .map_err(|e| format!("guard[{i}]: {e}"))?,
                r,
            ));
        }
        let body = bindings.body(self.body, &outcomes, domain.as_ref(), self.outputs.as_ref())?;
        let mut seeds = BTreeMap::new();
        for (id, obj) in shared.seeds {
            if obj.len() != state.0.len() {
                return Err(format!("seed '{id}' must match the state shape"));
            }
            let row = state.read(obj, &enums)?;
            let partition = match &domain {
                Some(d) => d.seed_partition(&row, &id)?,
                None => String::new(),
            };
            if let Some(rule) = state_rules.iter().find(|rule| rule.failed(&row, false)) {
                return Err(format!("seed '{id}' violates refinement '{}'", rule.code));
            }
            if !valid_id(&id)
                || !invariant.test(&row, &[])?
                || seeds.insert((partition, id.clone()), row).is_some()
            {
                return Err(format!("invalid, duplicate or unsafe seed '{id}'"));
            }
        }
        Ok(Plan {
            valid_key: valid_id,
            enums,
            validation,
            refinements,
            state_rules,
            entity: shared.entity,
            source: self.source,
            operation: self.operation,
            state,
            domain,
            command: self.command,
            #[cfg(feature = "host")]
            seeds,
            outputs: self.outputs,
            outcomes,
            invariant,
            guards,
            body,
        })
    }
}

fn validate_path(method: &str, path: &str, partitioned: bool) -> Check<()> {
    let (prefix, suffix) = path
        .split_once("/{id}")
        .ok_or_else(|| format!("{method} requires /{{id}}"))?;
    let (prefix, middle) = if partitioned {
        prefix
            .split_once("/{partition}")
            .ok_or_else(|| format!("partitioned {method} requires /{{partition}} before /{{id}}"))?
    } else {
        (prefix, "")
    };
    if !path.starts_with('/')
        || path.split('/').any(|segment| matches!(segment, "." | ".."))
        || (!suffix.is_empty() && !suffix.starts_with('/'))
        || (!middle.is_empty() && !middle.starts_with('/'))
        || ![prefix, middle, suffix].iter().all(|s| {
            s.bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"/_-.".contains(&b))
        })
    {
        return Err(format!("unsupported {method} path {}", path));
    }
    Ok(())
}
pub(super) const ID_CHARS: &str =
    "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-";

pub(crate) fn valid_id(id: &str) -> bool {
    !id.is_empty() && id.bytes().all(|b| ID_CHARS.as_bytes().contains(&b))
}
/// Legacy commands have one diagnostic. Structured input issues remain available
/// to both transports, independently of domain rejection and execution errors.
pub(crate) enum Failure {
    /// Field diagnostics for a model with structured input validation.
    Input(validation::Issues),
    /// First input diagnostic for the legacy command format.
    Malformed(String),
    /// The adapter could not provide the current row.
    Snapshot(String),
    /// The snapshot or candidate was unsafe, or checked evaluation failed.
    Execution(String),
}

impl Plan {
    // A repository-keyed state has no partition selector. Declared entities
    // always use the partition supplied by the admitted endpoint or workflow.
    #[cfg(feature = "host")]
    pub(crate) fn scope<'a>(&self, partition: &'a str) -> &'a str {
        if self.domain.is_some() { partition } else { "" }
    }

    /// Admit a raw command before requesting its snapshot, then evaluate once.
    ///
    /// The provider returns a borrowed row for preview or an exclusive guard for
    /// commit. Returning that guard with the decision prevents a second lookup
    /// from observing another version. A failed business guard is a successful
    /// evaluation with `applied == false`. A [`Failure`] supplies no candidate.
    pub(crate) fn execute<S: std::ops::Deref<Target = Row>>(
        &self,
        raw: serde_json::Value,
        snapshot: impl FnOnce() -> Check<S>,
    ) -> Result<(S, transitions::Decision<'_>), Failure> {
        let cmd = self.admit_command(raw)?;
        let before = snapshot().map_err(Failure::Snapshot)?;
        let decision = self.decide(&before, &cmd).map_err(Failure::Execution)?;
        Ok((before, decision))
    }

    pub(crate) fn admit_command(&self, raw: serde_json::Value) -> Result<Row, Failure> {
        self.command_row(raw).map_err(|issues| {
            if self.validation.is_some() {
                Failure::Input(issues)
            } else {
                Failure::Malformed(issues.first())
            }
        })
    }

    /// Receipts persist the stable wire outcome, never an in-process ordinal.
    #[cfg(feature = "databases")]
    pub(crate) fn receipt_index(&self, wire: &str) -> Check<usize> {
        self.outcomes
            .values()
            .find(|o| o.wire == wire)
            .map(|o| o.index)
            .ok_or_else(|| "unknown receipt outcome".into())
    }

    #[cfg(feature = "host")]
    pub(crate) fn has_domain(&self) -> bool {
        self.domain.is_some()
    }

    #[cfg(feature = "host")]
    pub(crate) fn stored(&self, partition: &str, id: &str, obj: Object) -> Check<Row> {
        let row = self.state.read(obj, &self.enums)?;
        let domain = self
            .domain
            .as_ref()
            .ok_or("storage requires declared keys")?;
        if domain.key(&row) != (partition, id) || !self.safe(&row) {
            return Err(format!("{}: invalid stored key or state", self.entity));
        }
        Ok(row)
    }

    #[cfg(any(test, unix, not(feature = "host")))]
    pub(crate) fn snapshot(&self, obj: Object) -> Check<Row> {
        self.state.read(obj, &self.enums)
    }

    // A restored transition may change state fields but never move a row
    // to another seed address. Reuse seed identity and live safety checks.
    #[cfg(all(unix, feature = "host"))]
    pub(crate) fn checkpoint_row(&self, key: &(String, String), obj: Object) -> Check<Row> {
        let row = self.snapshot(obj)?;
        if let Some(domain) = &self.domain
            && domain.seed_partition(&row, &key.1)? != key.0
        {
            return Err("checkpoint partition mismatch".into());
        }
        if !self.safe_fields(&row) {
            return Err("unsafe checkpoint row".into());
        }
        Ok(row)
    }

    /// Compare stored layouts and their referenced contracts. Publication separately
    /// checks the entity, seed set and every retained row against the new invariant.
    pub(crate) fn same_state(&self, other: &Self) -> bool {
        self.domain == other.domain
            && self.state == other.state
            && self.refinements.same_state(&other.refinements)
            && self.domain.as_ref().map_or_else(
                || self.state.0.iter().all(|(_, k)| self.same_kind(k, other)),
                |d| d.domain.kinds().all(|k| self.same_kind(k, other)),
            )
    }

    fn same_kind(&self, k: &Kind, other: &Self) -> bool {
        match k {
            Kind::Enum(id) => self.enums[id] == other.enums[id],
            _ => true,
        }
    }

    pub(crate) fn safe(&self, row: &Row) -> bool {
        self.domain
            .as_ref()
            .is_none_or(|d| d.valid(row, self.valid_key))
            && self.safe_fields(row)
    }

    fn safe_fields(&self, row: &Row) -> bool {
        self.invariant.test(row, &[]) == Ok(true)
            && !self.state_rules.iter().any(|rule| rule.failed(row, false))
    }
}

#[cfg(feature = "host")]
pub(crate) mod effects;
#[cfg(all(feature = "databases", unix))]
pub(crate) use codec::process::EffectPolicy;
