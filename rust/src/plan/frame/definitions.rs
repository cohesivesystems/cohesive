//! Bottom-up pins for the normalized application. The local operation body
//! keeps ordered operands and exact targets. Its sorted edge set additionally
//! commits to the resolved meaning of each target, once per dependency.
//! Row references point to contracts, never to another module's commands.
use super::{Check, EnumSchema, Target, Value, json, semantic_hash};
use crate::plan::codec::{DefinitionKind as Kind, DefinitionPin, DefinitionRef};
use std::collections::{BTreeMap, BTreeSet};

type Edges = BTreeSet<DefinitionRef>;

#[derive(Default)]
struct Index {
    entries: BTreeMap<(Kind, String), DefinitionPin>,
    bytes: usize,
}

fn list(value: &Value) -> Check<&[Value]> {
    value
        .as_array()
        .map(Vec::as_slice)
        .ok_or_else(|| "expected definition list".into())
}

fn target(value: &Value, field: &str) -> Check<Target> {
    Ok(Target {
        id: value[field]
            .as_str()
            .filter(|s| !s.is_empty())
            .ok_or("missing definition ID")?
            .into(),
        revision: value["revision"]
            .as_u64()
            .filter(|n| *n > 0)
            .ok_or("missing definition revision")?,
    })
}

impl Index {
    fn get(&self, kind: Kind, id: &str) -> Check<&DefinitionRef> {
        self.entries
            .get(&(kind, id.to_owned()))
            .map(|pin| &pin.reference)
            .ok_or_else(|| format!("unknown {kind:?} definition '{id}'"))
    }

    fn resolve(&self, kind: Kind, target: &Target) -> Check<&DefinitionRef> {
        let found = self.get(kind, &target.id)?;
        if &found.target != target {
            return Err(format!(
                "unknown {kind:?} revision '{}@{}'",
                target.id, target.revision
            ));
        }
        Ok(found)
    }

    fn define(
        &mut self,
        kind: Kind,
        target: Target,
        body: &Value,
        edges: Edges,
    ) -> Check<DefinitionRef> {
        let dependencies: Vec<_> = edges.into_iter().collect();
        let fingerprint = semantic_hash(
            b"cohesive/definition/1/c14n/1\0",
            json!({
                "kind":kind, "target":target, "body":body, "dependencies":dependencies
            }),
        )?;
        let reference = DefinitionRef {
            kind,
            target,
            fingerprint,
        };
        let pin = DefinitionPin {
            reference: reference.clone(),
            dependencies,
        };
        let key = (kind, reference.target.id.clone());
        if let Some(existing) = self.entries.get(&key) {
            if existing != &pin {
                return Err(format!("conflicting {kind:?} definition '{}'", key.1));
            }
        } else {
            // Bound the expanded index too. A large shared catalog can be
            // referenced by many small definitions in a compact payload.
            self.bytes += serde_json::to_vec(&pin).map_err(|e| e.to_string())?.len();
            if self.bytes > super::FRAME_LIMIT {
                return Err("definition index too large".into());
            }
            self.entries.insert(key, pin);
        }
        Ok(reference)
    }

    fn contracts(&mut self, doc: &Value) -> Check<Edges> {
        let mut edges = Edges::new();
        for (kind, schemas) in [
            (Kind::Enumeration, &doc["enums"]),
            (Kind::Refinement, &doc["refinements"]["schemas"]),
        ] {
            if !schemas.is_null() {
                for schema in list(schemas)? {
                    edges.insert(self.define(kind, target(schema, "id")?, schema, Edges::new())?);
                }
            }
        }
        // Event pins depend only on their own payload and referenced enums.
        // The producing transition depends on the complete event pin.
        if let Some(events) = doc["outputs"].get("events") {
            for spec in list(events)? {
                let enums = self.field_dependencies(&spec[1])?;
                edges.insert(self.define(Kind::Event, target(&spec[0], "id")?, &spec[1], enums)?);
            }
        }
        Ok(edges)
    }

    fn field_dependencies(&self, fields: &Value) -> Check<Edges> {
        let mut edges = Edges::new();
        for field in list(fields)? {
            if let Some(id) = field[1]["enum"].as_str() {
                edges.insert(self.get(Kind::Enumeration, id)?.clone());
            }
        }
        Ok(edges)
    }

    // Reference targets and relation sources carry unrefined contracts.
    // The root's field refinements live alongside each command on this wire.
    fn entity(&mut self, spec: &Value, bindings: &[Value]) -> Check<DefinitionRef> {
        let mut edges = self.field_dependencies(&spec["fields"])?;
        for binding in bindings {
            let id = binding[1].as_str().ok_or("missing state refinement")?;
            edges.insert(self.get(Kind::Refinement, id)?.clone());
        }
        self.define(
            Kind::Entity,
            target(spec, "id")?,
            &json!({"schema":spec,"bindings":bindings}),
            edges,
        )
    }

    fn module(&mut self, group: &Value) -> Check<()> {
        let state = &group["state"];
        let commands = list(&group["transitions"])?;
        let mut contracts = Vec::new();
        for op in commands {
            contracts.push(self.contracts(op)?);
        }
        let mut subjects = Edges::new();
        let mut owner = Edges::new();
        if let Some(domain) = state.get("domain") {
            for spec in list(&domain["entities"])? {
                let root = spec["id"] == state["entity"];
                let bindings = if root {
                    commands
                        .first()
                        .and_then(|op| op["refinements"]["state"].as_array())
                        .map(Vec::as_slice)
                        .unwrap_or_default()
                } else {
                    &[]
                };
                let entity = self.entity(spec, bindings)?;
                if root {
                    owner.insert(entity.clone());
                }
                subjects.insert(entity);
            }
        }
        // External subjects have no independent revision. Embed their shape
        // rather than inventing an entity ID or coupling the pin to seed rows.
        let mut subject = json!({
            "entity":state["entity"], "external":state["state"],
            "references":state["domain"]["references"], "invariant":state["invariant"]
        });
        // Changing command concurrency invalidates mutations and their dependents.
        // Point reads and the underlying entity schema are unaffected.
        if let Some(concurrency) = group.get("concurrency") {
            subject["concurrency"] = concurrency.clone();
        }
        for create in list(&group["creates"])? {
            self.define(
                Kind::Initializer,
                target(&create[0], "id")?,
                &json!({"subject":subject,"initial":create[1]}),
                subjects.clone(),
            )?;
        }
        for (op, mut edges) in commands.iter().zip(contracts) {
            if let Some(super::SubjectCondition::Absent(initial)) = super::condition(op)? {
                edges.insert(self.resolve(Kind::Initializer, &initial)?.clone());
            }
            edges.extend(subjects.iter().cloned());
            self.define(
                Kind::Transition,
                target(op, "operation")?,
                &json!({"subject":subject,"command":op}),
                edges,
            )?;
        }
        for read in list(&group["queries"])? {
            self.define(Kind::Read, target(read, "id")?, read, owner.clone())?;
        }
        Ok(())
    }

    #[cfg(feature = "host")]
    fn workflows(&mut self, model: &Value, results: &[(Target, EnumSchema)]) -> Check<()> {
        let mut workflows = Vec::new();
        for (pair, (identity, result)) in list(&model["workflows"])?.iter().zip(results) {
            let body = &pair[1];
            let calls = crate::plan::application::workflow_dependencies(body)?;
            workflows.push((identity, result, body, calls));
        }
        // The executable profile permits coordinators to call private
        // children. Children cannot call another workflow. Local loops and
        // continuations stay inside one body and produce no self edges.
        workflows.sort_by_key(|(_, _, _, calls)| calls.iter().any(|(k, _)| *k == Kind::Workflow));
        for (identity, result, body, calls) in workflows {
            let mut edges = self.contracts(body)?;
            let schema = json!(result);
            edges.insert(self.define(
                Kind::Enumeration,
                target(&schema, "id")?,
                &schema,
                Edges::new(),
            )?);
            for (kind, callee) in calls {
                edges.insert(self.resolve(kind, &callee)?.clone());
            }
            self.define(Kind::Workflow, identity.clone(), body, edges)?;
        }
        Ok(())
    }
}

pub(super) fn derive(model: &Value, results: &[(Target, EnumSchema)]) -> Check<Vec<DefinitionPin>> {
    let mut index = Index::default();
    for group in list(&model["entities"])? {
        index.module(group)?;
    }
    for query in list(&model["queries"])? {
        let mut edges = index.contracts(query)?;
        for spec in list(&query["entities"])? {
            edges.insert(index.entity(spec, &[])?);
        }
        index.define(Kind::Query, target(&query["query"], "id")?, query, edges)?;
    }
    #[cfg(feature = "host")]
    index.workflows(model, results)?;
    #[cfg(not(feature = "host"))]
    if !results.is_empty() {
        return Err("workflows require a native host".into());
    }
    Ok(index.entries.into_values().collect())
}

pub(super) fn diagnose(supplied: &[DefinitionPin], expected: &[DefinitionPin]) -> Check<()> {
    if supplied.len() != expected.len() {
        return Err("missing or extra definition".into());
    }
    fn compare(actual: &DefinitionRef, wanted: &DefinitionRef) -> Check<()> {
        let id = &actual.target.id;
        if actual.kind != wanted.kind || id != &wanted.target.id {
            return Err(format!(
                "unexpected {:?} identity '{id}', expected {:?} '{}'",
                actual.kind, wanted.kind, wanted.target.id
            ));
        }
        if actual.target.revision != wanted.target.revision {
            return Err(format!(
                "unsupported revision '{id}@{}', expected {}",
                actual.target.revision, wanted.target.revision
            ));
        }
        if actual.fingerprint != wanted.fingerprint {
            return Err(format!(
                "fingerprint mismatch for '{id}@{}'",
                actual.target.revision
            ));
        }
        Ok(())
    }
    for (pin, wanted) in supplied.iter().zip(expected) {
        compare(&pin.reference, &wanted.reference)?;
        let id = &wanted.reference.target.id;
        if pin.dependencies.len() != wanted.dependencies.len() {
            return Err(format!("missing or extra dependency of '{id}'"));
        }
        for (dep, required) in pin.dependencies.iter().zip(&wanted.dependencies) {
            compare(dep, required).map_err(|e| format!("dependency of '{id}': {e}"))?;
        }
    }
    Ok(())
}
