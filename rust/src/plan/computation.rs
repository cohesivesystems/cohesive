//! Operators with explicit state have no dependency on PostgreSQL, a channel, or even a host.
//! Resolve ordered ports and expressions once, then evaluate on admitted rows.
pub(crate) mod windows;
use super::{
    Artifact, Bindings, Catalog, Check, Expr, Kind, Object, Row, Shape,
    codec::{
        COMPUTATION_PROFILE, ComputationSpec, FRAME_LIMIT, KEYED_PROFILE, KeyedScan,
        ScanCheckpoint, ScanRequest, ScanResult, Target, WINDOW_PROFILE,
    },
    fingerprint,
    model::{check_target, enum_catalog},
    strict,
};
use serde_json::{Value as Json, json};
use windows::{Clock, Window};

// No mutable state in the compiled plan. A consumer supplies the previous
// checkpoint only after identifying the input key and excluding redelivery.
struct Scan {
    clock: Option<Clock>,
    key: usize,
    layout: Shape,
    initial: Row,
    next: Vec<(String, Expr<usize>)>,
}

impl Scan {
    fn bind(spec: KeyedScan, input: &Shape, enums: &Catalog) -> Check<Self> {
        let (key, kind) = input.resolve(&spec.key)?;
        super::expect(kind, Kind::Text)?;
        let layout = spec.layout;
        layout.validate(enums, false)?;
        if layout.0.is_empty() || layout.0.len() != spec.initial.len() {
            return Err("invalid scan seed arity".into());
        }
        // Reuse the scalar reader, including exact enum wire tokens.
        let initial = layout.read(object(&layout, &spec.initial), enums)?;
        let next = Bindings {
            state: &layout,
            command: input,
            enums,
            arithmetic: true,
        }
        .projection("scan step", spec.next, &layout)?;
        Ok(Self {
            clock: spec.window.map(|w| Clock::bind(w, input)).transpose()?,
            key,
            layout,
            initial,
            next,
        })
    }
}

fn object(layout: &Shape, row: &Row) -> Object {
    layout
        .0
        .iter()
        .zip(row)
        .map(|((name, _), v)| (name.clone(), json!(v)))
        .collect()
}

/// An admitted zero-or-one row computation. Reuse this plan across inputs.
/// The semantic fingerprint includes both ports and the exact enum catalog.
pub struct ComputationPlan {
    target: Target,
    digest: String,
    pub(super) input: Shape,
    pub(super) output: Shape,
    pub(super) enums: Catalog,
    scan: Option<Scan>,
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
        let profile = if spec.scan.as_ref().is_some_and(|s| s.window.is_some()) {
            WINDOW_PROFILE
        } else if spec.scan.is_some() {
            KEYED_PROFILE
        } else {
            COMPUTATION_PROFILE
        };
        if spec.profile != profile {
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
        let scan = spec
            .scan
            .map(|s| Scan::bind(s, &spec.input, &enums))
            .transpose()?;
        let scope = Bindings {
            state: scan.as_ref().map_or(&spec.input, |s| &s.layout),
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
            scan,
            predicate,
            columns,
        })
    }

    /// Describe the admitted operator without any producer, consumer or storage binding.
    pub fn explain(&self) -> Json {
        let mut report = json!({"profile":COMPUTATION_PROFILE,"target":self.target,"fingerprint":self.digest,
               "input":self.input,"output":self.output,"enums":self.enums.values().collect::<Vec<_>>()});
        if let Some(scan) = &self.scan {
            report["profile"] = json!(KEYED_PROFILE);
            report["scan"] =
                json!({"key":self.input.0[scan.key].0,"layout":scan.layout,"initial":scan.initial});
        }
        if let Some(clock) = self.clock() {
            report["profile"] = json!(WINDOW_PROFILE);
            report["scan"]["window"] = json!(clock.policy);
        }
        report
    }

    /// Evaluate a keyed step without writing any state. Supply an input and,
    /// after first use, the checkpoint returned for that key. A null output
    /// still carries a new checkpoint. The caller owns ordering and deduplication.
    /// # Errors
    /// Reject stateless plans, foreign or malformed checkpoints and overflow.
    pub fn step(&self, bytes: &[u8]) -> Check<Json> {
        if self.clock().is_some() {
            return Err("windowed scan requires a timeline".into());
        }
        let strict::Exact(value) = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
        let request: ScanRequest =
            serde::Deserialize::deserialize(&value).map_err(|e| e.to_string())?;
        if json!(request) != value {
            return Err("malformed scan request".into());
        }
        let row = self.input.read(request.input, &self.enums)?;
        let (checkpoint, selected) = self.advance(&row, request.checkpoint, None)?;
        Ok(json!(ScanResult {
            checkpoint,
            output: selected.map(|r| object(&self.output, &r))
        }))
    }

    pub(super) fn cell<'a>(&self, row: &'a Row) -> Check<Option<&'a str>> {
        let Some(s) = &self.scan else { return Ok(None) };
        match &row[s.key] {
            super::Value::Text(key) => Ok(Some(key)),
            _ => Err("expected text scan key".into()),
        }
    }

    pub(super) fn advance(
        &self,
        row: &Row,
        prior: Option<ScanCheckpoint>,
        window: Option<Window>,
    ) -> Check<(ScanCheckpoint, Option<Row>)> {
        let scan = self
            .scan
            .as_ref()
            .ok_or("step requires a keyed computation")?;
        let key = self.cell(row)?.ok_or("missing scan key")?;
        if window.is_some() != scan.clock.is_some() {
            return Err("scan window mismatch".into());
        }
        let start_ms = window.map(|w| w.start as u64);
        let restored;
        let before = if let Some(saved) = prior {
            if saved.fingerprint != self.digest
                || saved.start_ms != start_ms
                || saved.key != key
                || saved.state.len() != scan.layout.0.len()
            {
                return Err("incompatible computation checkpoint".into());
            }
            restored = scan.layout.read(saved.state, &self.enums)?;
            &restored
        } else {
            &scan.initial
        };
        let next = scan
            .next
            .iter()
            .map(|(_, expr)| expr.eval(before, row))
            .collect::<Check<Row>>()?;
        let selected = self.project(&next)?;
        Ok((
            ScanCheckpoint {
                fingerprint: self.digest.clone(),
                key: key.to_owned(),
                start_ms,
                state: object(&scan.layout, &next),
            },
            selected,
        ))
    }

    /// Evaluate one JSON object. A filtered row returns None.
    /// # Errors
    /// Reject malformed input, duplicate keys and missing or ill-typed fields.
    /// As in Lean record decoding, undeclared input fields are ignored.
    pub fn evaluate(&self, bytes: &[u8]) -> Check<Option<Json>> {
        let input = strict::request_object(bytes).map_err(|e| format!("computation input: {e}"))?;
        if self.scan.is_some() {
            return Err("keyed computation requires step".into());
        }
        Ok(self
            .project(&self.input.read(input, &self.enums)?)?
            .map(|row| json!(self.output.object(&row))))
    }

    pub(super) fn project(&self, row: &Row) -> Check<Option<Row>> {
        if !self.predicate.test(row, &[])? {
            return Ok(None);
        }
        self.columns
            .iter()
            .map(|e| e.eval(row, &[]))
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

    fn scans() -> impl Iterator<Item = Json> {
        include_str!("scan_vectors.jsonl")
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
    }

    #[test]
    fn checked_keyed_steps_match_lean_across_restores() {
        for fixture in scans() {
            let plan = admit(&fixture["definition"]).unwrap();
            let mut cells = Object::new();
            for case in fixture["examples"].as_array().unwrap() {
                let mut request = json!({"input":case["input"]});
                let key = case["input"]["sku"].as_str().unwrap();
                if let Some(saved) = cells.get(key) {
                    request["checkpoint"] = saved.clone();
                }
                let step = plan.step(request.to_string().as_bytes());
                if case["failed"] == true {
                    assert!(step.unwrap_err().contains("overflow"));
                    continue;
                }
                let result = step.unwrap();
                let saved = &result["checkpoint"];
                assert_eq!(saved["key"], case["key"]);
                assert_eq!(saved["fingerprint"], plan.explain()["fingerprint"]);
                assert_eq!(saved["state"], case["state"]);
                assert_eq!(result["output"], case["output"]);
                cells.insert(key.into(), saved.clone());
            }
        }
    }

    #[test]
    fn reject_profile_drift_and_invalid_checkpoints_before_advancing() {
        let mut model = scans().next().unwrap()["definition"].take();
        for (path, invalid) in [
            ("/profile", json!(COMPUTATION_PROFILE)),
            ("/scan/key", json!("quantity")),
            ("/scan/initial", json!(["a"])),
            ("/scan/initial/1", json!(false)),
            ("/scan/layout/1/0", json!("sku")),
            ("/scan/next/0/1", json!({"entity":"units"})),
            ("/scan/next/1/1", json!({"command":"units"})),
            ("/body/columns/1/1", json!({"entity":"quantity"})),
        ] {
            let mut bad = model.clone();
            *bad.pointer_mut(path).unwrap() = invalid;
            assert!(admit(&bad).is_err(), "{path}");
        }
        let plan = admit(&model).unwrap();
        assert!(plan.evaluate(br#"{"sku":"A","quantity":1}"#).is_err());
        let mut req = json!({"input":{"sku":"A","quantity":6}});
        req["checkpoint"] = plan.step(req.to_string().as_bytes()).unwrap()["checkpoint"].take();
        for (path, invalid) in [
            ("/input/sku", json!("B")),
            ("/checkpoint", Json::Null),
            ("/checkpoint/fingerprint", json!("other")),
            ("/checkpoint/state", json!({"sku":"A"})),
            ("/checkpoint/state/units", json!("6")),
            (
                "/checkpoint/state",
                json!({"sku":"A","units":6,"unknown":1}),
            ),
        ] {
            let mut bad = req.clone();
            *bad.pointer_mut(path).unwrap() = invalid;
            assert!(plan.step(bad.to_string().as_bytes()).is_err(), "{path}");
        }
        model["scan"]["initial"][1] = json!(1);
        assert!(
            admit(&model)
                .unwrap()
                .step(req.to_string().as_bytes())
                .is_err()
        );
        model.as_object_mut().unwrap().remove("scan");
        assert!(admit(&model).is_err());
    }
}
