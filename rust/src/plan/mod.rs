//! Admission boundary shared by native execution and Wasm.
//!
//! `Artifact` borrows the model bytes for hashing. `Model` decodes names and
//! wire contracts. Only `Plan` reaches the evaluators. Keep errors tied to the
//! source declaration and resolve names before executing user commands.
use serde::Deserialize;
use serde_json::value::RawValue;
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
#[cfg(feature = "host")]
use std::time::Instant;

#[cfg(feature = "host")]
pub(crate) mod application;
mod collection;
mod entities;
mod expressions;
mod model;
pub(crate) mod query;
mod reads;
#[cfg(feature = "host")]
pub(crate) mod schedule;
mod transitions;
mod typescript;
mod validation;

use expressions::{Bindings, Expr};
use model::{Catalog, EnumSchema, Kind, Shape, Value, catalog, expect};
pub(crate) use model::{Object, Row};
use transitions::{Body, Outcome, Outputs, check_outcome};

type Check<T> = Result<T, String>;

/// A linked application must provide one consistent repository guarantee
/// across all entity roots. Standalone hosts only provide volatile state.
#[derive(Clone, Copy, Debug, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub(crate) enum RepositoryKind {
    AtomicEntity,
    DurableAtomicEntity,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Model {
    version: u32,
    validation: Option<validation::Contract>,
    refinements: Option<validation::Refinements>,
    #[serde(default)]
    enums: Vec<EnumSchema>,
    entity: String,
    operation: String,
    source: String,
    repository: RepositoryKind,
    verification: String,
    state: Option<Shape>,
    domain: Option<entities::Domain>,
    command: Shape,
    outputs: Option<Outputs>,
    invariant: Expr<String>,
    guards: Vec<(Expr<String>, String)>,
    body: Body<String>,
    post: Option<String>,
    #[serde(rename = "pointRead")]
    read: Option<reads::Get>,
    collection: Option<collection::Spec>,
    responses: Option<Vec<(String, u16)>>,
    seeds: Vec<(String, Object)>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Artifact<'a> {
    pub(crate) sha256: String,
    #[serde(borrow)]
    pub(crate) model: &'a RawValue,
}

/// An immutable application revision with checked expressions and resolved field slots.
///
/// A transition can share its root with a point read and a collection initializer. State
/// belongs to the host or preview caller. The Wasm build validates seeds during
/// admission and discards them. Loading a plan never binds a port or commits a row.
pub struct Plan {
    pub(crate) revision: String,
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
    pub(crate) route: String,
    pub(crate) read: Option<reads::Prepared>,
    pub(crate) collection: Option<collection::Prepared>,
    outputs: Option<Outputs>,
    outcomes: BTreeMap<String, Outcome>,
    // Standalone only. Linked applications store the table on each HTTP route.
    pub(crate) statuses: Vec<u16>,
    invariant: Expr<usize>,
    guards: Vec<(Expr<usize>, String)>,
    body: Body<usize>,
}

pub(crate) fn fingerprint(model: &str) -> String {
    format!("{:x}", Sha256::digest(model.as_bytes()))
}

/// Wrap the compact model emitted by Lean in a JSON envelope with a SHA-256 digest.
///
/// Pass one JSON object without surrounding whitespace. The CLI trims the
/// exporter's trailing newline. Every byte of `model` contributes to the revision,
/// including the source location and verification marker.
///
/// This function only frames and hashes the input. Use [`Plan::load`] to detect
/// malformed or unsupported artifacts before publishing them.
pub fn package(model: &str) -> String {
    format!(r#"{{"sha256":"{}","model":{}}}"#, fingerprint(model), model)
}

impl Plan {
    /// Prepare a complete artifact from the envelope returned by [`package`].
    ///
    /// The returned plan owns all decoded data. The digest detects changes to
    /// the model bytes. A trusted producer must establish the verification claim.
    ///
    /// # Errors
    ///
    /// Returns a diagnostic for malformed JSON, a digest mismatch, unsupported
    /// features or repository guarantees, unresolved references, invalid expressions
    /// or unsafe seeds. Call [`Self::typescript`] separately for browser admission.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        #[cfg(feature = "host")]
        let start = Instant::now();
        Self::from_artifact(
            Artifact::decode(bytes)?,
            #[cfg(feature = "host")]
            (bytes.len(), start),
        )
    }

    pub(crate) fn from_artifact(
        artifact: Artifact<'_>,
        #[cfg(feature = "host")] timing: (usize, Instant),
    ) -> Check<Self> {
        let raw = artifact.model.get();
        let model: Model = serde_json::from_str(raw).map_err(|e| format!("model: {e}"))?;
        #[cfg(feature = "host")]
        let decoded = Instant::now();
        let source = model.source.clone();
        if model.post.is_none() {
            return Err(format!("{source}: missing POST route"));
        }
        let plan = model
            .prepare(artifact.sha256, RepositoryKind::AtomicEntity)
            .map_err(|e| format!("{source}: {e}"))?;
        #[cfg(feature = "host")]
        eprintln!(
            "{} {} revision={} bytes={} decode_hash={:?} prepare={:?}",
            plan.source,
            plan.operation,
            plan.revision,
            timing.0,
            decoded - timing.1,
            decoded.elapsed()
        );
        Ok(plan)
    }
}

impl<'a> Artifact<'a> {
    pub(crate) fn decode(bytes: &'a [u8]) -> Check<Self> {
        let artifact: Artifact =
            serde_json::from_slice(bytes).map_err(|e| format!("artifact: {e}"))?;
        if fingerprint(artifact.model.get()) != artifact.sha256 {
            return Err("model SHA-256 mismatch".into());
        }
        Ok(artifact)
    }
}

impl Model {
    /// Validate every branch and seed, even if the first request cannot reach them.
    /// Publish the plan only after the full catalog and all slot indices agree.
    fn prepare(self, revision: String, repository: RepositoryKind) -> Check<Plan> {
        let enums = catalog(self.version, self.enums)?;
        if self.verification != "z3-unsat" {
            return Err("pending or unsupported verification".into());
        }
        if self.repository != repository {
            return Err(format!(
                "{repository:?} repository cannot provide {:?}",
                self.repository
            ));
        }
        if self.entity.is_empty() || self.operation.is_empty() || self.source.is_empty() {
            return Err("missing identity or source".into());
        }

        let (state, domain) = match (self.version, self.state, self.domain) {
            (5..=7, None, Some(domain)) => {
                let (state, domain) = domain.prepare(&self.entity, &enums)?;
                (state, Some(domain))
            }
            (1..=4 | 6..=7, Some(state), None) => {
                state.validate(&enums, false)?;
                (state, None)
            }
            _ => {
                return Err(
                    "expected state for v1-v4, domain for v5 or exactly one for v6+".into(),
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
        if let Some(path) = &self.post {
            validate_path("POST", path, domain.is_some() && self.collection.is_none())?;
        }
        let read = self
            .read
            .map(|g| g.prepare(&self.entity, domain.as_ref(), &state, &enums))
            .transpose()?;
        if self.version < 7 && (self.version == 6) != self.outputs.is_some() {
            return Err("typed outputs require v6+ and are mandatory for v6".into());
        }
        let outcomes =
            transitions::outcomes(self.outputs.as_ref(), self.responses.as_deref(), &enums)?;
        let statuses = match (&self.post, self.responses) {
            (Some(_), Some(entries)) => transitions::statuses(&outcomes, entries)?,
            (None, None) => Vec::new(),
            _ => return Err("HTTP response table must accompany a POST binding".into()),
        };
        let invariant = Bindings {
            arithmetic: false,
            state: &state,
            enums: &enums,
            command: &Shape(vec![]),
        }
        .checked(self.invariant, Kind::Flag)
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
        for (id, obj) in self.seeds {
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
        let mut plan = Plan {
            revision,
            enums,
            validation,
            refinements,
            state_rules,
            entity: self.entity,
            source: self.source,
            operation: self.operation,
            state,
            domain,
            command: self.command,
            #[cfg(feature = "host")]
            seeds,
            route: self.post.unwrap_or_default(),
            read,
            collection: None,
            outputs: self.outputs,
            outcomes,
            statuses,
            invariant,
            guards,
            body,
        };
        plan.collection = self.collection.map(|c| c.prepare(&plan)).transpose()?;
        Ok(plan)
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
        let cmd = self.command_row(raw).map_err(|issues| {
            if self.validation.is_some() {
                Failure::Input(issues)
            } else {
                Failure::Malformed(issues.first())
            }
        })?;
        let before = snapshot().map_err(Failure::Snapshot)?;
        let decision = self.decide(&before, &cmd).map_err(Failure::Execution)?;
        Ok((before, decision))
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

    #[cfg(feature = "host")]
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

    #[cfg(feature = "host")]
    fn same_kind(&self, k: &Kind, other: &Self) -> bool {
        match k {
            Kind::Enum(id) => self.enums[id] == other.enums[id],
            _ => true,
        }
    }

    pub(crate) fn safe(&self, row: &Row) -> bool {
        self.domain.as_ref().is_none_or(|d| d.valid(row)) && self.safe_fields(row)
    }

    fn safe_fields(&self, row: &Row) -> bool {
        self.invariant.test(row, &[]) == Ok(true)
            && !self.state_rules.iter().any(|rule| rule.failed(row, false))
    }
}
