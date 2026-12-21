//! Pure operators have no dependency on PostgreSQL, a channel, or even a host.
//! Resolve ordered ports and expressions once, then evaluate on admitted rows.
use super::{
    Artifact, Bindings, Catalog, Check, Expr, Kind, Object, Row, Shape,
    codec::{COMPUTATION_PROFILE, ComputationSpec, FRAME_LIMIT, Target},
    fingerprint,
    model::{check_target, enum_catalog},
    strict,
};
use serde_json::{Value as Json, json};

/// An admitted zero-or-one row computation. Reuse this plan across inputs.
/// The semantic fingerprint includes both ports and the exact enum catalog.
pub struct ComputationPlan {
    target: Target,
    digest: String,
    pub(super) input: Shape,
    pub(super) output: Shape,
    pub(super) enums: Catalog,
    predicate: Expr<usize>,
    columns: Vec<Expr<usize>>,
}

impl ComputationPlan {
    /// Check the artifact digest and compile the same body used by a flow.
    /// # Errors
    /// Reject oversized, altered or unsupported artifacts and inconsistent
    /// layouts, field references, expression types or enum definitions.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        if bytes.len() > FRAME_LIMIT {
            return Err("computation artifact too large".into());
        }
        let artifact = Artifact::decode(bytes)?;
        let strict::Exact(value) =
            serde_json::from_str(artifact.model.get()).map_err(|e| format!("computation: {e}"))?;
        let spec =
            serde::Deserialize::deserialize(&value).map_err(|e| format!("computation: {e}"))?;
        // Serde also accepts positional arrays for nested named structs.
        if value != json!(spec) {
            return Err("malformed computation document".into());
        }
        Self::prepare(spec)
    }

    pub(super) fn prepare(spec: ComputationSpec) -> Check<Self> {
        if spec.profile != COMPUTATION_PROFILE {
            return Err(format!(
                "unsupported computation profile '{}'",
                spec.profile
            ));
        }
        check_target(&spec.target)?;
        if spec.target.id.trim().is_empty() || spec.target.id.contains('\0') {
            return Err("invalid computation identity".into());
        }
        // Hash the typed document, so embedding and object key order cannot
        // change the pin. Field order remains part of each port contract.
        let digest = fingerprint(&serde_json::to_string(&spec).map_err(|e| e.to_string())?);
        if !spec.enums.windows(2).all(|p| p[0].id < p[1].id) {
            return Err("expected canonical computation enum catalog".into());
        }
        let enums = enum_catalog(spec.enums)?;
        spec.input.validate(&enums, false)?;
        spec.output.validate(&enums, false)?;
        let scope = Bindings {
            state: &spec.input,
            command: &Shape(Vec::new()),
            enums: &enums,
            arithmetic: false,
        };
        let predicate = scope.checked(spec.body.predicate, Kind::Flag)?;
        let columns = scope
            .projection("computation output", spec.body.columns, &spec.output)?
            .into_iter()
            .map(|(_, expr)| expr)
            .collect();
        Ok(Self {
            target: spec.target,
            digest,
            input: spec.input,
            output: spec.output,
            enums,
            predicate,
            columns,
        })
    }

    /// Describe the admitted operator without any producer, consumer or storage binding.
    pub fn explain(&self) -> Json {
        json!({"profile":COMPUTATION_PROFILE,"target":self.target,"fingerprint":self.digest,
               "input":self.input,"output":self.output,"enums":self.enums.values().collect::<Vec<_>>()})
    }

    /// Evaluate one JSON object. A filtered row returns None.
    /// # Errors
    /// Reject malformed input, duplicate keys and missing or ill-typed fields.
    /// As in Lean record decoding, undeclared input fields are ignored.
    pub fn evaluate(&self, bytes: &[u8]) -> Check<Option<Json>> {
        let input = strict::request_object(bytes).map_err(|e| format!("computation input: {e}"))?;
        Ok(self
            .select(input)?
            .map(|row| json!(self.output.object(&row))))
    }

    pub(super) fn select(&self, input: Object) -> Check<Option<Row>> {
        let row = self.input.read(input, &self.enums)?;
        if !self.predicate.test(&row, &[])? {
            return Ok(None);
        }
        self.columns
            .iter()
            .map(|e| e.eval(&row, &[]))
            .collect::<Check<Row>>()
            .map(Some)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixtures() -> impl Iterator<Item = Json> {
        include_str!("computation_vectors.jsonl")
            .lines()
            .map(|s| serde_json::from_str(s).unwrap())
    }

    fn admit(model: &Json) -> Check<ComputationPlan> {
        ComputationPlan::load(crate::package(&model.to_string())?.as_bytes())
    }

    #[test]
    fn standalone_execution_matches_lean() {
        for fixture in fixtures() {
            let model = &fixture["definition"];
            let plan = admit(model).unwrap();
            let report = plan.explain();
            for field in ["target", "profile", "input", "output", "enums"] {
                assert_eq!(report[field], model[field]);
            }
            for example in fixture["examples"].as_array().unwrap() {
                let result = plan.evaluate(example[0].to_string().as_bytes()).unwrap();
                assert_eq!(json!(result), example[1]);
            }
        }
    }

    #[test]
    fn admission_checks_the_whole_body_and_ports() {
        let model = &fixtures().next().unwrap()["definition"];
        for (path, invalid) in [
            ("/target", json!(["restock/classify", 1])),
            ("/target/revision", json!(0)),
            ("/target/id", json!("  ")),
            ("/profile", json!("unknown")),
            ("/input/1/0", json!("sku")),
            ("/output/0/1", json!("integer")),
            ("/output/1/0", json!("wrong")),
            ("/body/predicate", json!({"lit":1})),
            ("/body/columns/1/1", json!({"command":"quantity"})),
            ("/body/columns/1/1", json!({"add":[{"lit":1},{"lit":2}]})),
        ] {
            let mut bad = model.clone();
            *bad.pointer_mut(path).unwrap() = invalid;
            assert!(admit(&bad).is_err(), "{path}");
        }
        let mut bad = model.clone();
        bad["body"]["predicate"] = json!({"lit":false});
        bad["body"]["columns"][0][1] = json!({"entity":"missing"});
        assert!(admit(&bad).is_err());
        let mut smuggled = model.clone();
        smuggled["connection"] = json!("primary");
        assert!(admit(&smuggled).is_err());
        let tampered = crate::package(&model.to_string())
            .unwrap()
            .replace("NONSTOCK", "OTHER");
        assert!(ComputationPlan::load(tampered.as_bytes()).is_err());
        let plan = admit(model).unwrap();
        for raw in [
            r#"{"sku":"NONSTOCK"}"#,
            r#"{"sku":"X","quantity":2.5}"#,
            r#"{"sku":"X","quantity":2,"sku":"Y"}"#,
        ] {
            assert!(plan.evaluate(raw.as_bytes()).is_err(), "{raw}");
        }
        assert_eq!(
            plan.evaluate(br#"{"sku":"X","quantity":2,"extra":0}"#)
                .unwrap(),
            Some(json!({"sku":"X","units":2,"bulk":false}))
        );
        let states = fixtures().nth(1).unwrap();
        assert!(
            admit(&states["definition"])
                .unwrap()
                .evaluate(br#"{"status":"draft"}"#)
                .is_err()
        );
    }

    #[test]
    fn semantic_pin_includes_body_ports_and_dependency_revisions() {
        for fixture in fixtures() {
            let mut model = fixture["definition"].clone();
            let original = admit(&model).unwrap().digest;
            let pretty = serde_json::to_string_pretty(&model).unwrap();
            let other = ComputationPlan::load(crate::package(&pretty).unwrap().as_bytes()).unwrap();
            assert_eq!(other.digest, original);
            if model["enums"].as_array().unwrap().is_empty() {
                let mut extended = model.clone();
                extended["input"]
                    .as_array_mut()
                    .unwrap()
                    .push(json!(["another", "text"]));
                assert_ne!(admit(&extended).unwrap().digest, original);
                model["body"]["predicate"] = json!({"lit":true});
            } else {
                model["enums"][0]["revision"] = json!(2);
            }
            assert_ne!(admit(&model).unwrap().digest, original);
        }
    }
}
