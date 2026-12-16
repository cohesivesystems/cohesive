//! Interpret the complete import contract emitted by Lean. Only the application
//! supplies scope, key selectors and references. No endpoint needs to expose a root.
use super::{
    Check, Object, Plan, Row,
    application::Application,
    entities::Entity,
    infra::{ImportPlan, ImportSource},
    strict::Exact,
    validation,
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

    fn check_mapping(&self, mapping: &ImportPlan) -> Check<()> {
        let entity = self.root_entity()?;
        let fields = self
            .state
            .0
            .iter()
            .filter(|(name, _)| name != &entity.partition);
        if mapping.subject.id != self.entity
            || mapping.subject.revision != entity.revision
            || !fields
                .clone()
                .map(|(name, _)| name)
                .eq(mapping.fields.iter().map(|(name, _)| name))
        {
            return Err(format!("{}: incompatible import contract", self.entity));
        }
        let mut keys = BTreeSet::new();
        for ((_, kind), (name, source)) in fields.zip(&mapping.fields) {
            match source {
                ImportSource::Field(key) => {
                    if key.is_empty() || *key == entity.partition || !keys.insert(key) {
                        return Err(format!("{name}: invalid or duplicate import key"));
                    }
                }
                ImportSource::Constant(value) => {
                    if *name == entity.identity {
                        return Err("import requires input identity".into());
                    }
                    validation::check_scalar(value.clone(), kind, &self.enums)
                        .map_err(|(_, why)| format!("{name}: invalid import constant: {why}"))?;
                }
            }
        }
        Ok(())
    }

    fn import_row(&self, mapping: &ImportPlan, scope: &str, input: Json) -> Check<(String, Row)> {
        let Json::Object(mut input) = input else {
            return Err("expected object".into());
        };
        let entity = self.root_entity()?;
        let mut body = Object::new();
        body.insert(entity.partition.clone(), json!(scope));
        for (name, source) in &mapping.fields {
            let value = match source {
                ImportSource::Field(key) => input
                    .remove(key)
                    .ok_or_else(|| format!("missing '{key}'"))?,
                ImportSource::Constant(value) => json!(value),
            };
            body.insert(name.clone(), value);
        }
        if let Some(extra) = input.keys().next() {
            return Err(format!("unexpected field '{extra}'"));
        }
        let key = body
            .get(&entity.identity)
            .and_then(Json::as_str)
            .ok_or("expected text identity")?
            .to_owned();
        let row = self.stored(scope, &key, body)?;
        Ok((key, row))
    }
}

impl Application {
    /// Recheck untrusted artifacts before opening a connection. Lean emits
    /// mappings in application root order, even for reordered declarations.
    pub(crate) fn check_imports(&self, mappings: &[ImportPlan]) -> Check<()> {
        if mappings.is_empty() {
            return Ok(());
        }
        if mappings.len() != self.roots.len() {
            return Err("expected one import per entity".into());
        }
        let mut names = BTreeSet::new();
        for (index, mapping) in mappings.iter().enumerate() {
            if mapping.collection.is_empty() || !names.insert(&mapping.collection) {
                return Err("empty or duplicate import collection".into());
            }
            let plan = self.root(index);
            plan.check_mapping(mapping)?;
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
        Ok(())
    }

    /// Collect addresses before resolving links. Forward references and cycles
    /// are legal, but every target must exist in this same fresh snapshot.
    pub(crate) fn import_rows(
        &self,
        mappings: &[ImportPlan],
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
                let (key, row) = plan
                    .import_row(mapping, &self.partition, input)
                    .map_err(|why| format!("{name}[{i}]: {why}"))?;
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
