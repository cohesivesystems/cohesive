//! Interpret the complete import contract emitted by Lean. Only the application
//! supplies scope, key selectors and references. No endpoint needs to expose a root.
use super::{
    Bindings, Catalog, Check, Expr, Kind, Plan, Row, Shape, Value,
    application::{Action, Application},
    entities::Entity,
    expressions::{Field, Read},
    infra::{ImportField, ImportMode, ImportPlan, ImportScope, ImportUnit},
    model::{Layout, enum_catalog},
    navigation::Path,
    strict::Exact,
    validation::scalar,
};
use serde_json::{Value as Json, json};
use std::collections::{BTreeMap, BTreeSet, HashMap};

impl Plan {
    pub(super) fn root_entity(&self) -> Check<&Entity> {
        self.domain
            .as_ref()
            .and_then(|d| d.domain.entities.iter().find(|e| e.id == self.entity))
            .ok_or_else(|| "missing entity definition".into())
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct BoundCall {
    operation: usize,
    key: Path,
    occurrence: Path,
}

impl Application {
    fn prepare_import(&self, root: usize, mapping: &ImportPlan) -> Check<Prepared> {
        let plan = self.root(root);
        let entity = plan.root_entity()?;
        if mapping.subject.id != plan.entity || mapping.subject.revision != entity.revision {
            return Err(format!("{}: incompatible import contract", plan.entity));
        }
        let input = &mapping.input;
        let enums = enum_catalog(mapping.enums.clone())?;
        input.check_layout(&enums, Layout::Import)?;
        let mut relations = BTreeMap::new();
        for (name, row) in &mapping.relations {
            if name.is_empty() || relations.insert(name, row).is_some() {
                return Err(format!("empty or duplicate relation '{name}'"));
            }
            row.check_layout(&enums, Layout::Import)?;
        }
        let selector = |names: &Vec<String>| {
            let (path, kind) = names.clone().resolve(input)?;
            if kind != Kind::Text {
                return Err("expected required text import selector".to_string());
            }
            Ok(path)
        };
        let mode = match &mapping.mode {
            ImportMode::Invoke(call) => {
                let target = &call.target;
                let operation = self
                    .ops
                    .iter()
                    .position(|op| {
                        op.root == root
                            && op.revision == target.revision
                            && matches!(&op.action, Action::Command(p) if p.operation == target.id)
                    })
                    .ok_or_else(|| {
                        format!(
                            "unknown import transition '{}@{}' on '{}'",
                            target.id, target.revision, plan.entity
                        )
                    })?;
                ImportMode::Invoke(Box::new(BoundCall {
                    operation,
                    key: selector(&call.key)?,
                    occurrence: selector(&call.occurrence)?,
                }))
            }
            ImportMode::Seed => ImportMode::Seed,
            ImportMode::Insert => ImportMode::Insert,
            ImportMode::Upsert => ImportMode::Upsert,
        };
        let (target, partition, catalog) = if let ImportMode::Invoke(call) = &mode {
            let command = self.command(call.operation);
            (command.command.clone(), None, &command.enums)
        } else {
            let (partition, _) = plan.state.resolve(&entity.partition)?;
            let mut state = plan.state.clone();
            state.0.remove(partition);
            (state, Some(partition), &plan.enums)
        };
        target.validate(&enums, false)?;
        for (id, schema) in catalog {
            if enums.get(id).is_some_and(|other| other != schema) {
                return Err(format!("conflicting import enum '{id}'"));
            }
        }
        if input.0.iter().any(|(name, _)| *name == entity.partition) {
            return Err(format!("reserved scope field '{}'", entity.partition));
        }

        // Scope is injected after binding. The right row is unavailable
        // outside a lookup, including when evaluating its fallback.
        let source = Bindings {
            state: input,
            command: &Shape(vec![]),
            enums: &enums,
            arithmetic: true,
        };
        let mut fields = target.bind_fields("import", mapping.fields.clone(), |field, kind| {
            use ImportField::*;
            Ok(match field {
                Value(expr) => Value(source.checked(expr, kind)?),
                Single(name, predicate, selection, fallback) => {
                    let command = relations
                        .get(&name)
                        .ok_or_else(|| format!("unknown lookup '{name}'"))?;
                    let both = Bindings { command, ..source };
                    Single(
                        name,
                        both.checked(predicate, Kind::Flag)?,
                        both.checked(selection, kind.clone())?,
                        fallback.map(|e| source.checked(e, kind)).transpose()?,
                    )
                }
            })
        })?;
        if let Some(partition) = partition {
            let (identity, _) = target.resolve(&entity.identity)?;
            if !matches!(fields[identity].1, ImportField::Value(Expr::Entity(_))) {
                return Err("import identity must come directly from the source".into());
            }
            fields.insert(
                partition,
                (
                    entity.partition.clone(),
                    ImportField::Value(Expr::Lit(Value::Text(self.partition.clone()))),
                ),
            );
        }
        Ok(Prepared {
            root,
            mode,
            scope: mapping.scope.clone(),
            collection: mapping.collection.clone(),
            sources: std::iter::once((mapping.collection.clone(), input.clone()))
                .chain(mapping.relations.clone())
                .collect(),
            enums,
            fields,
        })
    }
}

/// Expressions in command order or entity order including trusted scope.
/// The original declaration remains available for deployment inspection.
#[derive(Clone)]
pub(crate) struct Prepared {
    root: usize,
    pub(crate) mode: ImportMode<Box<BoundCall>>,
    pub(crate) scope: Option<ImportScope>,
    collection: String,
    sources: Vec<(String, Shape)>,
    enums: Catalog,
    fields: Vec<(String, ImportField<Path>)>,
}

/// Unlike a command, an import accounts for every member at every depth.
/// The scalar decoder still owns enum tokens, integer bounds and nulls.
fn decode(shape: &Shape, raw: Json, enums: &Catalog) -> Check<Row> {
    let Json::Object(mut obj) = raw else {
        return Err("expected object".into());
    };
    let mut row = Vec::with_capacity(shape.0.len());
    for (name, kind) in &shape.0 {
        let raw = obj
            .remove(name)
            .ok_or_else(|| format!("missing field '{name}'"))?;
        let value = match kind {
            Kind::Object(child) => decode(child, raw, enums).map(Value::Object),
            _ => scalar(raw, kind, enums).map_err(|(_, why)| why),
        }
        .map_err(|why| format!("{name}: {why}"))?;
        row.push(value);
    }
    if let Some(extra) = obj.keys().next() {
        return Err(format!("unexpected field '{extra}'"));
    }
    Ok(row)
}

/// Cache pure key equalities per document. A present key with no unique
/// row marks ambiguity, which matters only if a source actually selects it.
type Index<'a> = HashMap<&'a Value, Option<&'a Row>>;
struct Snapshot<'a> {
    rows: &'a BTreeMap<&'a str, Vec<Row>>,
    indexes: HashMap<(&'a str, &'a Path), Index<'a>>,
}

impl<'a> Snapshot<'a> {
    fn lookup(
        &mut self,
        name: &'a str,
        pred: &'a Expr<Path>,
        source: &Row,
    ) -> Check<Option<&'a Row>> {
        let rows = &self.rows[name];
        let ambiguous = || format!("ambiguous lookup in '{name}'");
        if let Expr::Eq(a, b) = pred
            && let (Expr::Entity(left), Expr::Command(right))
            | (Expr::Command(right), Expr::Entity(left)) = (&**a, &**b)
        {
            let index = self.indexes.entry((name, right)).or_insert_with(|| {
                let mut index = Index::with_capacity(rows.len());
                for row in rows {
                    index
                        .entry(right.read(row))
                        .and_modify(|entry| *entry = None)
                        .or_insert(Some(row));
                }
                index
            });
            return index
                .get(left.read(source))
                .map(|entry| entry.ok_or_else(ambiguous))
                .transpose();
        }
        // For general predicates keep document order and evaluate only the
        // selected expression after establishing cardinality.
        let mut found = None;
        for row in rows {
            if pred.test(source, row)? && found.replace(row).is_some() {
                return Err(ambiguous());
            }
        }
        Ok(found)
    }

    fn evaluate(&mut self, field: &'a ImportField<Path>, source: &Row) -> Check<Value> {
        match field {
            ImportField::Value(e) => e.eval(source, &[]),
            ImportField::Single(name, pred, select, fallback) => {
                match self.lookup(name, pred, source)? {
                    Some(row) => select.eval(source, row),
                    None => fallback
                        .as_ref()
                        .ok_or_else(|| format!("missing lookup in '{name}'"))?
                        .eval(source, &[]),
                }
            }
        }
    }
}

/// A validated row. The root index selects the linked entity, physical
/// route and concurrency policy even when the document omits other roots.
#[derive(Debug, PartialEq)]
pub(crate) struct Write {
    pub(crate) root: usize,
    pub(crate) mode: ImportMode<Box<BoundCall>>,
    pub(crate) key: String,
    pub(crate) body: Json,
    /// Targets to verify inside the same commit unit as this write.
    pub(crate) required: BTreeMap<(String, String), String>,
}

/// A fully validated command, kept as typed slots through execution.
#[derive(Debug, PartialEq)]
pub(crate) struct Call {
    pub(crate) root: usize,
    pub(crate) operation: usize,
    pub(crate) key: String,
    pub(crate) occurrence: String,
    pub(crate) args: Row,
    pub(crate) origin: String,
}

/// Validated document or one ordered subset that will commit together.
#[derive(Debug, Default, PartialEq)]
pub(crate) struct Batch {
    pub(crate) rows: Vec<Write>,
    pub(crate) calls: Vec<Call>,
}

impl Application {
    /// Recheck untrusted artifacts before opening a connection. Lean emits
    /// mappings in application root order, even for reordered declarations.
    pub(crate) fn prepare_imports(&self, mappings: &[ImportPlan]) -> Check<Vec<Prepared>> {
        if mappings.is_empty() {
            return Ok(Vec::new());
        }
        let fresh = mappings[0].mode == ImportMode::Seed;
        let scope = &mappings[0].scope;
        if mappings.iter().any(|m| m.scope != *scope) {
            return Err("conflicting import transaction scopes".into());
        }
        if let Some(scope) = scope {
            if fresh {
                return Err("seed cannot declare an import transaction scope".into());
            }
            if let ImportUnit::Batch(n) = scope.unit
                && (!(1..1 << 53).contains(&n) || usize::try_from(n).is_err())
            {
                return Err("invalid import batch size".into());
            }
        }
        if mappings
            .iter()
            .any(|m| (m.mode == ImportMode::Seed) != fresh)
        {
            return Err("cannot mix seed with installed imports".into());
        }
        let invokes = matches!(mappings[0].mode, ImportMode::Invoke(_));
        if mappings
            .iter()
            .any(|m| matches!(m.mode, ImportMode::Invoke(_)) != invokes)
        {
            return Err("cannot mix invoke with whole-row writes".into());
        }
        if fresh && mappings.len() != self.roots.len() {
            return Err("expected one import per entity".into());
        }
        let mut names = BTreeSet::new();
        let mut layouts = BTreeMap::new();
        let mut schemas = BTreeMap::new();
        let mut prepared = Vec::with_capacity(mappings.len());
        let mut positions = 0..self.roots.len();
        for mapping in mappings {
            if mapping.collection.is_empty() || !names.insert(&mapping.collection) {
                return Err("empty or duplicate import collection".into());
            }
            let index = positions
                .find(|&i| self.root(i).entity == mapping.subject.id)
                .ok_or("unknown, repeated or out-of-order import root")?;
            let plan = self.root(index);
            prepared.push(
                self.prepare_import(index, mapping)
                    .map_err(|why| format!("{}: {why}", mapping.collection))?,
            );
            for (name, shape) in std::iter::once((&mapping.collection, &mapping.input))
                .chain(mapping.relations.iter().map(|(name, shape)| (name, shape)))
            {
                if layouts
                    .insert(name, shape)
                    .is_some_and(|prior| prior != shape)
                {
                    return Err(format!("{name}: conflicting import layout"));
                }
            }
            for schema in &mapping.enums {
                if schemas
                    .insert(&schema.id, schema)
                    .is_some_and(|prior| prior != schema)
                {
                    return Err(format!("conflicting import enum '{}'", schema.id));
                }
            }
            for link in &plan
                .domain
                .as_ref()
                .ok_or("missing import domain")?
                .domain
                .references
            {
                if !(0..self.roots.len()).any(|i| {
                    let target = self.root(i);
                    target.entity == link.target
                        && target
                            .root_entity()
                            .is_ok_and(|e| e.revision == link.revision)
                }) {
                    return Err(format!("{}: missing import target", link.target));
                }
            }
        }
        Ok(prepared)
    }

    /// Collect addresses before resolving links. Forward references and cycles
    /// are legal. Only installed-store writes can defer a target to storage.
    pub(crate) fn import_rows(&self, mappings: &[Prepared], bytes: &[u8]) -> Check<Batch> {
        if mappings.is_empty() {
            return Err("deployment declares no imports".into());
        }
        let Exact(Json::Object(mut data)) =
            serde_json::from_slice(bytes).map_err(|e| e.to_string())?
        else {
            return Err("expected import object".into());
        };
        // Decode each named extent exactly once, including unused rows.
        // Admission established that every consumer agrees on its layout.
        let mut inputs = BTreeMap::new();
        for mapping in mappings {
            for (name, shape) in &mapping.sources {
                if inputs.contains_key(name.as_str()) {
                    continue;
                }
                let Some(Json::Array(items)) = data.remove(name) else {
                    return Err(format!("{name}: missing or invalid array"));
                };
                let decoded = items
                    .into_iter()
                    .enumerate()
                    .map(|(i, raw)| {
                        decode(shape, raw, &mapping.enums)
                            .map_err(|why| format!("{name}[{i}]: {why}"))
                    })
                    .collect::<Check<Vec<_>>>()?;
                inputs.insert(name.as_str(), decoded);
            }
        }
        if let Some(extra) = data.keys().next() {
            return Err(format!("unexpected collection '{extra}'"));
        }
        let mut snapshot = Snapshot {
            rows: &inputs,
            indexes: HashMap::new(),
        };
        let mut rows = Vec::new();
        let mut calls = Vec::new();
        let mut occurrences = BTreeSet::new();
        for mapping in mappings {
            let plan = self.root(mapping.root);
            let domain = plan.domain.as_ref().ok_or("missing import domain")?;
            let name = &mapping.collection;
            for (i, source) in inputs[name.as_str()].iter().enumerate() {
                let row = mapping
                    .fields
                    .iter()
                    .map(|(field, expr)| {
                        snapshot
                            .evaluate(expr, source)
                            .map_err(|why| format!("{name}[{i}]: {field}: {why}"))
                    })
                    .collect::<Check<Row>>()?;
                if let ImportMode::Invoke(call) = &mapping.mode {
                    let origin = format!("{name}[{i}]");
                    let select = |path: &Path| match path.read(source) {
                        Value::Text(value) if (plan.valid_key)(value) => Ok(value),
                        _ => Err(format!("{origin}: invalid subject or occurrence")),
                    };
                    let key = select(&call.key)?;
                    let occurrence = select(&call.occurrence)?;
                    if !occurrences.insert(occurrence) {
                        return Err(format!("{origin}: duplicate import occurrence"));
                    }
                    let command = self.command(call.operation);
                    command
                        .check_projected_command(&row)
                        .map_err(|why| format!("{origin}: {}: {why}", command.operation))?;
                    calls.push(Call {
                        root: mapping.root,
                        operation: call.operation,
                        key: key.clone(),
                        occurrence: occurrence.clone(),
                        args: row,
                        origin,
                    });
                    continue;
                }
                if !plan.safe(&row) {
                    return Err(format!("{name}[{i}]: invalid stored key or state"));
                }
                let key = domain.key(&row).1.to_owned();
                rows.push((mapping, plan, domain, name, i, key, row));
            }
        }
        let mut keys = BTreeSet::new();
        for (_, plan, _, name, i, key, _) in &rows {
            if !keys.insert((plan.entity.as_str(), key.as_str())) {
                return Err(format!("{name}[{i}]: duplicate identity"));
            }
        }
        // Only a whole-document transaction can assume that all of its
        // referenced rows will be published together. For smaller units,
        // check even in-file references against the provisional store.
        let mut writes = Vec::with_capacity(rows.len());
        for (mapping, plan, domain, name, i, key, row) in &rows {
            let whole = mapping
                .scope
                .as_ref()
                .is_none_or(|s| s.unit == ImportUnit::Document);
            let mut required = BTreeMap::new();
            for (field, address) in domain.addresses(row) {
                if whole && keys.contains(&(address.entity, address.id)) {
                    continue;
                }
                let origin = format!("{name}[{i}].{field}");
                if mapping.mode == ImportMode::Seed {
                    return Err(format!("{origin}: unresolved reference"));
                }
                required
                    .entry((address.entity.to_owned(), address.id.to_owned()))
                    .or_insert(origin);
            }
            writes.push(Write {
                root: mapping.root,
                mode: mapping.mode.clone(),
                key: key.clone(),
                body: json!(plan.state.object(row)),
                required,
            });
        }
        Ok(Batch {
            rows: writes,
            calls,
        })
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
        assert!(rows.rows.iter().all(|w| w.required.is_empty()));
        assert_eq!(rows.rows.len(), expected.len());
        for (Write { mut body, .. }, target) in rows.rows.into_iter().zip(expected) {
            assert_eq!(
                body.as_object_mut().unwrap().remove("partition"),
                Some(json!(app.partition))
            );
            assert_eq!(body, target);
        }
    }

    #[test]
    fn validate_complete_snapshot_and_require_unique_matches() {
        let (app, mappings, input, _) = fixture();
        let sale = &input["sales"][0];
        let rate = &input["rates"][0];
        for (key, value, reason) in [
            (
                "sales",
                json!([]),
                "lines[0]: orderId: missing lookup in 'sales'",
            ),
            ("sales", json!([sale, sale]), "orderId: ambiguous lookup"),
            ("rates", json!([rate, rate]), "quantity: ambiguous lookup"),
            (
                "sales",
                json!([{"key":null}]),
                "sales[0]: key: expected object",
            ),
            (
                "sales",
                json!([{"key":{"number":"O","typo":0}}]),
                "key: unexpected field 'typo'",
            ),
            ("sales", json!([{"key":{}}]), "key: missing field 'number'"),
            (
                "rates",
                json!([rate, {"code":"unused","extra":null}]),
                "rates[1]: extra: Null",
            ),
            (
                "rates",
                json!([{"code":"X","extra":i64::MAX}]),
                "quantity: signed 64-bit addition overflow",
            ),
        ] {
            let mut changed = input.clone();
            changed[key] = value;
            let error = app
                .import_rows(&mappings, &serde_json::to_vec(&changed).unwrap())
                .unwrap_err();
            assert!(error.contains(reason), "{error}");
        }
        let mut empty = input;
        empty["lines"] = json!([]);
        empty.as_object_mut().unwrap().remove("rates");
        assert!(
            app.import_rows(&mappings, &serde_json::to_vec(&empty).unwrap())
                .unwrap_err()
                .contains("rates: missing or invalid array")
        );
    }

    #[test]
    fn invoke_binds_exact_command_and_reuses_row_lookups() {
        let (app, _, mut input, _) = fixture();
        let original: Json = serde_json::from_str(include_str!("import_vectors.json")).unwrap();
        // Retarget the line fixture's quantity lookup to the stock command.
        // The subject and occurrence remain independent source selectors.
        let mut plan = original[0][2].clone();
        plan["subject"] = original[0][1]["subject"].clone();
        plan["fields"] = json!([plan["fields"][3]]);
        plan["mode"] = json!({"invoke":{
            "target":{"id":"fulfillment/reserve","revision":2},
            "key":["code"],"occurrence":["lineId"]
        }});
        let bind = |p| app.prepare_imports(&[serde_json::from_value(p).unwrap()]);
        let prepared = bind(plan.clone()).unwrap();
        input.as_object_mut().unwrap().remove("counts");
        let batch = app
            .import_rows(&prepared, &serde_json::to_vec(&input).unwrap())
            .unwrap();
        assert!(batch.rows.is_empty());
        assert_eq!(batch.calls.len(), 2);
        assert_eq!(batch.calls[0].key, "X");
        assert_eq!(batch.calls[0].occurrence, "L1");
        assert_eq!(batch.calls[0].args, vec![Value::Integer(3)]);
        for (pointer, replacement, reason) in [
            (
                "/mode/invoke/target/revision",
                json!(1),
                "unknown import transition",
            ),
            (
                "/mode/invoke/target",
                json!({"id":"inventory/summary","revision":1}),
                "unknown import transition",
            ),
            (
                "/subject",
                original[0][0]["subject"].clone(),
                "unknown import transition",
            ),
            ("/mode/invoke/key", json!(["units"]), "required text"),
            ("/mode/invoke/occurrence", json!([]), "empty path"),
            ("/fields/0/0", json!("available"), "expected field"),
        ] {
            let mut forged = plan.clone();
            *forged.pointer_mut(pointer).unwrap() = replacement;
            let error = bind(forged).err().expect("invalid invocation admitted");
            assert!(error.contains(reason), "{error}");
        }
    }

    #[test]
    fn split_import_cannot_assume_a_target_in_another_unit_will_commit() {
        let (app, _, input, _) = fixture();
        let (mut plans, _): (Vec<ImportPlan>, Json) =
            serde_json::from_str(include_str!("import_vectors.json")).unwrap();
        for plan in &mut plans {
            plan.mode = ImportMode::Insert;
            plan.scope = Some(ImportScope {
                unit: ImportUnit::Row,
                isolation: super::super::infra::Isolation::ReadCommitted,
            });
        }
        let mappings = app.prepare_imports(&plans).unwrap();
        let batch = app
            .import_rows(&mappings, &serde_json::to_vec(&input).unwrap())
            .unwrap();
        let line = batch.rows.iter().find(|w| w.key == "L1").unwrap();
        assert_eq!(line.required.len(), 2);
        plans[0].scope = None;
        assert!(app.prepare_imports(&plans).is_err());
    }

    #[test]
    fn reject_forged_lookup_bindings_before_execution() {
        let (app, _, _, _) = fixture();
        let original: Json = serde_json::from_str(include_str!("import_vectors.json")).unwrap();
        let lookup = &original[0][2]["fields"][1][1];
        for (pointer, replacement, reason) in [
            ("/fields/0/1", lookup.clone(), "identity must come directly"),
            ("/fields/1/1/single/0", json!("other"), "unknown lookup"),
            ("/fields/1/1/single/1", json!({"lit":1}), "expected Flag"),
            (
                "/fields/1/1/single/2",
                json!({"command":["key","missing"]}),
                "unknown field",
            ),
            (
                "/fields/3/1/single/3",
                json!({"command":["extra"]}),
                "unknown field",
            ),
            (
                "/relations/0/1",
                json!([["key",{"object":[["number","text"],["extra","flag"]]}]]),
                "conflicting import layout",
            ),
            ("/relations/1/0", json!("sales"), "duplicate relation"),
        ] {
            let mut plans = original[0].clone();
            *plans[2].pointer_mut(pointer).unwrap() = replacement;
            let plans: Vec<ImportPlan> = serde_json::from_value(plans).unwrap();
            let error = app
                .prepare_imports(&plans)
                .err()
                .expect("bad import admitted");
            assert!(error.contains(reason), "{error}");
        }
    }

    #[test]
    fn general_predicate_and_key_index_agree_on_matches_and_ambiguity() {
        let (app, indexed, input, _) = fixture();
        let (mut plans, _): (Vec<ImportPlan>, Json) =
            serde_json::from_str(include_str!("import_vectors.json")).unwrap();
        for (_, field) in &mut plans[2].fields {
            if let ImportField::Single(_, pred, _, _) = field {
                *pred = Expr::Both(
                    Box::new(pred.clone()),
                    Box::new(Expr::Lit(Value::Flag(true))),
                );
            }
        }
        let scanned = app.prepare_imports(&plans).unwrap();
        let mut duplicate = input.clone();
        duplicate["rates"] = json!([input["rates"][0], input["rates"][0]]);
        let mut missing = input.clone();
        missing["sales"] = json!([]);
        for document in [input, duplicate, missing] {
            let bytes = serde_json::to_vec(&document).unwrap();
            assert_eq!(
                app.import_rows(&indexed, &bytes),
                app.import_rows(&scanned, &bytes)
            );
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
