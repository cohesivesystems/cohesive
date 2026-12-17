//! Finite DTO mapping. Build each related index once per input snapshot.
//! Iterate only the driver's rows for output and failure precedence.
use super::{
    Artifact, Check, Kind, Object,
    codec::{MappingSource, RootedSpec},
    model::check_target,
    strict::{self, Exact},
};
use serde_json::{Value as Json, json};
use std::collections::{HashMap, HashSet};

/// Rooted snapshot mapping admitted independently of the input data.
pub struct RootedPlan(RootedSpec);

fn unique<'a>(names: &mut HashSet<&'a str>, name: &'a str) -> Check<()> {
    if name.is_empty() || !names.insert(name) {
        return Err(format!("empty or duplicate mapping name '{name}'"));
    }
    Ok(())
}

impl MappingSource {
    fn required(&self, name: &str, kind: Kind) -> Check<()> {
        if self.fields.resolve(name)?.1 != kind || self.nullable.iter().any(|n| n == name) {
            return Err(format!("{}: incompatible key {name}", self.name));
        }
        Ok(())
    }

    fn validate<'a>(
        &'a self,
        inputs: &mut HashSet<&'a str>,
        labels: &mut HashSet<&'a str>,
    ) -> Check<()> {
        unique(inputs, &self.name)?;
        self.fields.validate(&Default::default(), false)?;
        self.required(&self.key, Kind::Text)?;
        let mut nullable = HashSet::new();
        for field in &self.nullable {
            unique(&mut nullable, field)?;
            if self.fields.resolve(field)?.1 != Kind::Text {
                return Err("expected nullable text".into());
            }
        }
        for (name, column) in &self.columns {
            unique(labels, name)?;
            self.fields.resolve(column)?;
        }
        Ok(())
    }

    fn project(&self, row: Option<&Object>, out: &mut Object) {
        for (name, field) in &self.columns {
            out.insert(name.clone(), row.map_or(Json::Null, |r| r[field].clone()));
        }
    }

    // This is an input projection. A consumer may require just a subset of
    // the producer's fields. Missing and explicitly null remain distinct.
    fn rows<'a>(&self, snapshot: &'a Object, references: &HashSet<&str>) -> Check<Vec<&'a Object>> {
        let input = snapshot
            .get(&self.name)
            .and_then(Json::as_array)
            .ok_or_else(|| format!("expected array '{}'", self.name))?;
        input
            .iter()
            .enumerate()
            .map(|(i, value)| {
                let row = value
                    .as_object()
                    .ok_or_else(|| format!("{}[{i}]: expected object", self.name))?;
                for (field, kind) in &self.fields.0 {
                    let valid = row.get(field).is_some_and(|v| match kind {
                        Kind::Text => {
                            v.is_string()
                                || (v.is_null()
                                    && (self.nullable.contains(field)
                                        || references.contains(field.as_str())))
                        }
                        Kind::Integer => v.is_i64(),
                        Kind::Flag => v.is_boolean(),
                        _ => false,
                    });
                    if !valid {
                        return Err(format!("{}[{i}]: invalid or absent {field}", self.name));
                    }
                }
                Ok(row)
            })
            .collect()
    }
}

fn text<'a>(row: &'a Object, column: &str) -> &'a str {
    row[column].as_str().expect("validated required text")
}

impl RootedPlan {
    /// Verify the artifact, exact operation identity, typed lookup keys,
    /// and uniqueness of the declared input bags and public labels.
    /// # Errors
    /// Returns a diagnostic on malformed models or unsupported layouts.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let frame = Artifact::decode(bytes)?;
        let Exact(raw) =
            serde_json::from_str(frame.model.get()).map_err(|e| format!("mapping: {e}"))?;
        let spec: RootedSpec = serde_json::from_value(raw).map_err(|e| format!("mapping: {e}"))?;
        check_target(&spec.target)?;
        if spec.source.is_empty() {
            return Err("missing mapping source".into());
        }
        let mut inputs = HashSet::new();
        let mut labels = HashSet::new();
        let mut names = HashSet::new();
        spec.root.validate(&mut inputs, &mut labels)?;
        for link in &spec.lookups {
            unique(&mut names, &link.relationship)?;
            if spec.root.fields.resolve(&link.foreign_key)?.1 != Kind::Text
                || link.foreign_key == spec.root.key
            {
                return Err("expected a distinct text reference".into());
            }
            link.input.validate(&mut inputs, &mut labels)?;
        }
        for child in &spec.children {
            unique(&mut labels, &child.label)?;
            child.input.validate(&mut inputs, &mut HashSet::new())?;
            child.input.required(&child.owner, Kind::Text)?;
            child.input.required(&child.sequence, Kind::Integer)?;
        }
        Ok(Self(spec))
    }

    /// Map one independent JSON snapshot, preserving root order and all
    /// child occurrences. A failed relation returns no partial result.
    /// # Errors
    /// Invalid JSON, duplicate identities and malformed rows fail the request.
    pub fn execute(&self, bytes: &[u8]) -> Check<Json> {
        let spec = &self.0;
        let snapshot: Object =
            strict::request_object(bytes).map_err(|e| format!("mapping input: {e}"))?;
        if snapshot.len() != 1 + spec.children.len() + spec.lookups.len() {
            return Err("unexpected mapping inputs".into());
        }
        let refs = spec
            .lookups
            .iter()
            .map(|l| l.foreign_key.as_str())
            .collect();
        let roots = spec.root.rows(&snapshot, &refs)?;
        let mut seen = HashSet::new();
        for row in &roots {
            unique(&mut seen, text(row, &spec.root.key))?;
        }
        let mut indexes = Vec::new();
        for link in &spec.lookups {
            let mut index = HashMap::new();
            for item in link.input.rows(&snapshot, &HashSet::new())? {
                let id = text(item, &link.input.key);
                if id.is_empty() || index.insert(id, item).is_some() {
                    return Err(format!("{}: empty or duplicate key", link.input.name));
                }
            }
            indexes.push(index);
        }
        let mut groups = Vec::new();
        for child in &spec.children {
            let mut owners: HashMap<_, Vec<_>> = HashMap::new();
            let mut ids = HashSet::new();
            for item in child.input.rows(&snapshot, &HashSet::new())? {
                let owner = text(item, &child.owner);
                let key = text(item, &child.input.key);
                if key.is_empty() || !ids.insert((owner, key)) {
                    return Err(format!("{}: empty or duplicate child key", child.label));
                }
                if seen.contains(owner) {
                    owners.entry(owner).or_default().push(item);
                }
            }
            for items in owners.values_mut() {
                items.sort_by(|a, b| {
                    a[&child.sequence]
                        .as_i64()
                        .cmp(&b[&child.sequence].as_i64())
                        .then_with(|| {
                            super::ordinal(text(a, &child.input.key), text(b, &child.input.key))
                        })
                });
            }
            groups.push(owners);
        }
        let mut results = Vec::with_capacity(roots.len());
        for root in roots {
            let mut row = Object::new();
            spec.root.project(Some(root), &mut row);
            for (link, index) in spec.lookups.iter().zip(&indexes) {
                let reference = &root[&link.foreign_key];
                let item = reference
                    .as_str()
                    .filter(|k| !k.trim().is_empty())
                    .and_then(|k| index.get(k))
                    .copied();
                if item.is_none()
                    && !(reference.is_null() && spec.root.nullable.contains(&link.foreign_key))
                {
                    return Ok(
                        json!({"missing":{"relationship":link.relationship,"referenceId":reference}}),
                    );
                }
                link.input.project(item, &mut row);
            }
            for (child, owners) in spec.children.iter().zip(&groups) {
                let items = owners
                    .get(text(root, &spec.root.key))
                    .into_iter()
                    .flatten()
                    .map(|item| {
                        let mut out = Object::new();
                        child.input.project(Some(item), &mut out);
                        Json::Object(out)
                    })
                    .collect();
                row.insert(child.label.clone(), Json::Array(items));
            }
            results.push(Json::Object(row));
        }
        Ok(Json::Object(Object::from_iter([(
            "rows".into(),
            Json::Array(results),
        )])))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn model() -> Json {
        serde_json::from_str(include_str!("rooted_vector.json")).unwrap()
    }

    fn load(spec: Json) -> Check<RootedPlan> {
        let artifact = crate::package(&spec.to_string())?;
        RootedPlan::load(artifact.as_bytes())
    }

    #[test]
    fn validate_keys_labels_types_and_input_ownership_at_admission() {
        for (pointer, value) in [
            ("/root/nullable", json!(["id"])),
            ("/lookups/0/foreignKey", json!("id")),
            ("/children/0/label", json!("key")),
            ("/children/0/input/name", json!("links")),
            ("/children/0/input/nullable", json!(["fk"])),
            ("/children/0/sequence", json!("fk")),
        ] {
            let mut spec = model();
            *spec.pointer_mut(pointer).unwrap() = value;
            assert!(load(spec).is_err(), "{pointer}");
        }
    }

    #[test]
    fn nullable_links_do_not_hide_broken_keys_or_publish_partial_rows() {
        let plan = load(model()).unwrap();
        let mut input = json!({"roots":[{"id":"B","ref":null},{"id":"A","ref":"a"}],
            "links":[{"id":"a","value":"ok"}],"children":[
                {"id":"a","fk":"A","n":1},{"id":"a","fk":"B","n":-1},
                {"id":"x","fk":"outside","n":0},
                {"id":"\u{e000}","fk":"B","n":0},{"id":"𐀀","fk":"B","n":0}]});
        let run = |snapshot: &Json| plan.execute(snapshot.to_string().as_bytes());
        assert_eq!(
            run(&input).unwrap(),
            json!({"rows":[
                {"key":"B","label":null,"items":[{"item":"a"},{"item":"𐀀"},{"item":"\u{e000}"}]},
                {"key":"A","label":"ok","items":[{"item":"a"}]}
            ]})
        );
        for key in ["unknown", "", " "] {
            input["roots"][1]["ref"] = json!(key);
            assert_eq!(
                run(&input).unwrap(),
                json!({"missing":{"relationship":"link","referenceId":key}})
            );
        }
        input["roots"][1]["ref"] = json!("a");
        for source in ["roots", "links", "children"] {
            let mut duplicate = input.clone();
            duplicate[source]
                .as_array_mut()
                .unwrap()
                .push(input[source][0].clone());
            assert!(run(&duplicate).is_err());
        }
        input["roots"][0].as_object_mut().unwrap().remove("ref");
        assert!(run(&input).is_err());
    }
}
