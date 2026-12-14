//! Decode a closed application once. Only prepared, typed slots reach execution.
use serde::Deserialize;
use serde_json::value::RawValue;
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
#[cfg(feature = "host")]
use std::time::Instant;

mod entities;
mod expressions;
mod model;
mod reads;
mod transitions;
mod typescript;
mod validation;

use expressions::{Bindings, Expr};
use model::{Catalog, EnumSchema, Kind, Shape, Value, catalog, expect};
pub(crate) use model::{Object, Row};
use transitions::{Body, Outputs, Response, check_outcome};

type Check<T> = Result<T, String>;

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
    repository: String,
    verification: String,
    state: Option<Shape>,
    domain: Option<entities::Domain>,
    command: Shape,
    outputs: Option<Outputs>,
    invariant: Expr<String>,
    guards: Vec<(Expr<String>, String)>,
    body: Body<String>,
    post: String,
    #[serde(rename = "pointRead")]
    read: Option<reads::Get>,
    responses: Vec<(String, u16)>,
    seeds: Vec<(String, Object)>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Artifact<'a> {
    sha256: String,
    #[serde(borrow)]
    model: &'a RawValue,
}

/// Immutable, validated executable revision for the in-memory target.
// The browser prepares the same validated contract but never mounts routes or stores seeds.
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
    outputs: Option<Outputs>,
    responses: BTreeMap<String, Response>,
    invariant: Expr<usize>,
    guards: Vec<(Expr<usize>, String)>,
    body: Body<usize>,
}

fn fingerprint(model: &str) -> String {
    format!("{:x}", Sha256::digest(model.as_bytes()))
}

/// Preserve Lean's exact compact JSON bytes. Evidence is covered by the digest.
pub fn package(model: &str) -> String {
    format!(r#"{{"sha256":"{}","model":{}}}"#, fingerprint(model), model)
}

impl Plan {
    /// Check integrity, schema, references and target support before admission.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        #[cfg(feature = "host")]
        let start = Instant::now();
        let artifact: Artifact =
            serde_json::from_slice(bytes).map_err(|e| format!("artifact: {e}"))?;
        let raw = artifact.model.get();
        if fingerprint(raw) != artifact.sha256 {
            return Err("model SHA-256 mismatch".into());
        }
        let model: Model = serde_json::from_str(raw).map_err(|e| format!("model: {e}"))?;
        #[cfg(feature = "host")]
        let decoded = Instant::now();
        let source = model.source.clone();
        let plan = model
            .prepare(artifact.sha256)
            .map_err(|e| format!("{source}: {e}"))?;
        #[cfg(feature = "host")]
        eprintln!(
            "{} {} revision={} bytes={} decode_hash={:?} prepare={:?}",
            plan.source,
            plan.operation,
            plan.revision,
            bytes.len(),
            decoded - start,
            decoded.elapsed()
        );
        Ok(plan)
    }
}

impl Model {
    fn prepare(self, revision: String) -> Check<Plan> {
        let enums = catalog(self.version, self.enums)?;
        if self.verification != "z3-unsat" {
            return Err("pending or unsupported verification".into());
        }
        if self.repository != "atomicEntity" {
            return Err(format!(
                "memory repository cannot provide {}",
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
        validate_path("POST", &self.post, domain.is_some())?;
        let read = self
            .read
            .map(|g| g.prepare(&self.entity, domain.as_ref(), &state, &enums))
            .transpose()?;
        if self.version < 7 && (self.version == 6) != self.outputs.is_some() {
            return Err("typed outputs require v6+ and are mandatory for v6".into());
        }
        let responses = transitions::responses(self.outputs.as_ref(), self.responses, &enums)?;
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
            check_outcome(&r, &responses)?;
            guards.push((
                bindings
                    .checked(p, Kind::Flag)
                    .map_err(|e| format!("guard[{i}]: {e}"))?,
                r,
            ));
        }
        let body = bindings.body(
            self.body,
            &responses,
            domain.as_ref(),
            self.outputs.as_ref(),
        )?;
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
        Ok(Plan {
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
            route: self.post,
            read,
            outputs: self.outputs,
            responses,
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
    Input(validation::Issues),
    Malformed(String),
    Snapshot(String),
    Execution(String),
}

impl Plan {
    /// Normalize before taking the row lock. Return the same guard to the caller
    /// so the native adapter can commit the decision against its original snapshot.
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
        if !self.safe(&before) {
            return Err(Failure::Execution("snapshot violates invariant".into()));
        }
        let decision = self.decide(&before, &cmd).map_err(Failure::Execution)?;
        Ok((before, decision))
    }

    #[cfg(any(test, not(feature = "host")))]
    pub(crate) fn snapshot(&self, obj: Object) -> Check<Row> {
        self.state.read(obj, &self.enums)
    }

    #[cfg(feature = "host")]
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
        self.domain.as_ref().is_none_or(|d| d.valid(row))
            && self.invariant.test(row, &[]) == Ok(true)
            && !self.state_rules.iter().any(|rule| rule.failed(row, false))
    }
}
