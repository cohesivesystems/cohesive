//! Interpret the complete import contract emitted by Lean. Only the application
//! supplies scope, key selectors and references. No endpoint needs to expose a root.
use super::{
    Bindings, Catalog, Check, Expr, Plan, Row, Shape, Value, application::Application,
    entities::Entity, infra::ImportPlan, model::enum_catalog, strict::Exact,
};
use serde_json::{Value as Json, json};
use std::collections::BTreeSet;

impl Plan {
    pub(super) fn root_entity(&self) -> Check<&Entity> {
        self.domain
            .as_ref()
            .and_then(|d| d.domain.entities.iter().find(|e| e.id == self.entity))
            .ok_or_else(|| "missing entity definition".into())
    }

    fn prepare_import(&self, mapping: &ImportPlan, scope: &str) -> Check<Prepared> {
        let entity = self.root_entity()?;
        if mapping.subject.id != self.entity || mapping.subject.revision != entity.revision {
            return Err(format!("{}: incompatible import contract", self.entity));
        }
        let input = &mapping.input;
        let enums = enum_catalog(mapping.enums.clone())?;
        input.validate(&enums, false)?;
        self.state.validate(&enums, false)?;
        for (id, schema) in &self.enums {
            if enums.get(id).is_some_and(|other| other != schema) {
                return Err(format!("conflicting import enum '{id}'"));
            }
        }
        if input.0.iter().any(|(name, _)| *name == entity.partition) {
            return Err(format!("reserved scope field '{}'", entity.partition));
        }

        // The only lexical binding is the source. Scope is never an operand.
        let (partition, _) = self.state.resolve(&entity.partition)?;
        let mut target = self.state.clone();
        target.0.remove(partition);
        let mut fields = Bindings {
            state: input,
            command: &Shape(vec![]),
            enums: &enums,
            arithmetic: true,
        }
        .projection("import", mapping.fields.clone(), &target)?;
        let (identity, _) = target.resolve(&entity.identity)?;
        if !matches!(fields[identity].1, Expr::Entity(_)) {
            return Err("import identity must come directly from the source".into());
        }
        fields.insert(
            partition,
            (
                entity.partition.clone(),
                Expr::Lit(Value::Text(scope.to_owned())),
            ),
        );
        Ok(Prepared {
            collection: mapping.collection.clone(),
            input: input.clone(),
            enums,
            fields,
        })
    }
}

/// Fully resolved expressions in entity order, including trusted scope.
/// The original declaration remains available for deployment inspection.
#[derive(Clone)]
pub(crate) struct Prepared {
    collection: String,
    input: Shape,
    enums: Catalog,
    fields: Vec<(String, Expr<usize>)>,
}

impl Prepared {
    fn project(&self, input: Json) -> Check<Row> {
        let Json::Object(input) = input else {
            return Err("expected object".into());
        };
        // Command normalization intentionally ignores unknown members. An
        // import must account for every key even when the projection drops it.
        if input.len() != self.input.0.len()
            && let Some(extra) = input
                .keys()
                .find(|key| !self.input.0.iter().any(|(field, _)| field == *key))
        {
            return Err(format!("unexpected field '{extra}'"));
        }
        let source = self.input.read(input, &self.enums)?;
        self.fields
            .iter()
            .map(|(name, expr)| {
                expr.eval(&source, &[])
                    .map_err(|why| format!("{name}: {why}"))
            })
            .collect()
    }
}

impl Application {
    /// Recheck untrusted artifacts before opening a connection. Lean emits
    /// mappings in application root order, even for reordered declarations.
    pub(crate) fn prepare_imports(&self, mappings: &[ImportPlan]) -> Check<Vec<Prepared>> {
        if mappings.is_empty() {
            return Ok(Vec::new());
        }
        if mappings.len() != self.roots.len() {
            return Err("expected one import per entity".into());
        }
        let mut names = BTreeSet::new();
        let mut prepared = Vec::with_capacity(mappings.len());
        for (index, mapping) in mappings.iter().enumerate() {
            if mapping.collection.is_empty() || !names.insert(&mapping.collection) {
                return Err("empty or duplicate import collection".into());
            }
            let plan = self.root(index);
            prepared.push(
                plan.prepare_import(mapping, &self.partition)
                    .map_err(|why| format!("{}: {why}", mapping.collection))?,
            );
            for link in &plan
                .domain
                .as_ref()
                .ok_or("missing import domain")?
                .domain
                .references
            {
                if !mappings
                    .iter()
                    .any(|m| m.subject.id == link.target && m.subject.revision == link.revision)
                {
                    return Err(format!("{}: missing import target", link.target));
                }
            }
        }
        Ok(prepared)
    }

    /// Collect addresses before resolving links. Forward references and cycles
    /// are legal, but every target must exist in this same fresh snapshot.
    pub(crate) fn import_rows(
        &self,
        mappings: &[Prepared],
        bytes: &[u8],
    ) -> Check<Vec<(String, String, Json)>> {
        if mappings.is_empty() {
            return Err("deployment declares no imports".into());
        }
        let Exact(Json::Object(mut data)) =
            serde_json::from_slice(bytes).map_err(|e| e.to_string())?
        else {
            return Err("expected import object".into());
        };
        let mut rows = Vec::new();

        for (index, mapping) in mappings.iter().enumerate() {
            let plan = self.root(index);
            let domain = plan.domain.as_ref().ok_or("missing import domain")?;
            let name = &mapping.collection;
            let Some(Json::Array(items)) = data.remove(name) else {
                return Err(format!("{name}: missing or invalid array"));
            };
            for (i, input) in items.into_iter().enumerate() {
                let row = mapping
                    .project(input)
                    .map_err(|why| format!("{name}[{i}]: {why}"))?;
                if !plan.safe(&row) {
                    return Err(format!("{name}[{i}]: invalid stored key or state"));
                }
                let key = domain.key(&row).1.to_owned();
                rows.push((plan, domain, name, i, key, row));
            }
        }
        if let Some(extra) = data.keys().next() {
            return Err(format!("unexpected collection '{extra}'"));
        }
        let mut keys = BTreeSet::new();
        for (plan, _, name, i, key, _) in &rows {
            if !keys.insert((plan.entity.as_str(), key.as_str())) {
                return Err(format!("{name}[{i}]: duplicate identity"));
            }
        }
        for (_, domain, name, i, _, row) in &rows {
            for (field, address) in domain.addresses(row) {
                if !keys.contains(&(address.entity, address.id)) {
                    return Err(format!("{name}[{i}].{field}: unresolved reference"));
                }
            }
        }
        let rows = rows
            .into_iter()
            .map(|(plan, _, _, _, key, row)| {
                (plan.entity.clone(), key, json!(plan.state.object(&row)))
            })
            .collect();
        Ok(rows)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture() -> (Application, Vec<Prepared>, Json, Vec<Json>) {
        let bytes =
            crate::package_application(include_str!("storage_vectors.json").trim()).unwrap();
        let app = Application::load(bytes.as_bytes()).unwrap();
        let (plans, (input, expected)): (Vec<ImportPlan>, (Json, Vec<Json>)) =
            serde_json::from_str(include_str!("import_vectors.json")).unwrap();
        let prepared = app.prepare_imports(&plans).unwrap();
        (app, prepared, input, expected)
    }

    #[test]
    fn import_matches_lean_mapping_apply() {
        // Includes a fused arithmetic mapping, an enum with different case
        // IDs and tokens, and an overflowing operand skipped by short circuit.
        let (app, mappings, input, expected) = fixture();
        let rows = app
            .import_rows(&mappings, &serde_json::to_vec(&input).unwrap())
            .unwrap();
        assert_eq!(rows.len(), expected.len());
        for ((_, _, mut body), target) in rows.into_iter().zip(expected) {
            assert_eq!(
                body.as_object_mut().unwrap().remove("partition"),
                Some(json!(app.partition))
            );
            assert_eq!(body, target);
        }
    }

    #[test]
    fn reject_invalid_source_expression_and_projected_state() {
        let (app, mappings, input, _) = fixture();
        for (path, value, reason) in [
            (
                "/counts/0/counted",
                json!(i64::MAX),
                "counts[0]: available: signed 64-bit addition overflow",
            ),
            ("/counts/0/held", json!(11), "counts[0]: invalid stored"),
            (
                "/lines/0/marker",
                json!("closed"),
                "unknown test/marker value",
            ),
            (
                "/lines/0/marker",
                json!("A"),
                "lines[0]: released: signed 64-bit addition overflow",
            ),
            (
                "/lines/0/code",
                json!("unknown"),
                "lines[0].sku: unresolved reference",
            ),
            (
                "/counts/1/code",
                json!("X"),
                "counts[1]: duplicate identity",
            ),
        ] {
            let mut changed = input.clone();
            *changed.pointer_mut(path).unwrap() = value;
            let error = app
                .import_rows(&mappings, &serde_json::to_vec(&changed).unwrap())
                .unwrap_err();
            assert!(error.contains(reason), "{error}");
        }
    }
}
