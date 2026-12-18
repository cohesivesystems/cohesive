//! Cross-language vectors from the portable Lean declarations and interpreter.
//! CI checks the fixture against Lean. Cargo tests need only the checked-in bytes.
use super::{codec::*, model::enum_catalog};
use serde::{Serialize, de::DeserializeOwned};
use serde_json::{Value, json};

#[cfg(feature = "host")]
mod application;
#[cfg(feature = "host")]
mod interaction;
#[cfg(all(feature = "host", unix))]
mod journal;
mod placement;
#[cfg(feature = "host")]
mod process;
mod query;
mod runtime;

fn vectors() -> Value {
    serde_json::from_str(include_str!("codec_vectors.json")).unwrap()
}

fn round_trip<T: DeserializeOwned + Serialize>(wire: &Value) -> T {
    let decoded: T = serde_json::from_value(wire.clone()).unwrap();
    assert_eq!(serde_json::to_value(&decoded).unwrap(), *wire);
    decoded
}

#[test]
fn lean_contracts_round_trip_and_resolve() {
    let data = vectors();
    let schemas: Vec<EnumSchema> = round_trip(&data["enums"]);
    let enums = enum_catalog(schemas).unwrap();
    let phase = &enums["example/phase"];
    assert_eq!(phase.revision, u64::MAX);
    assert_eq!(phase.wire("closedCase").unwrap(), "Fermé");
    assert!(phase.wire("Fermé").is_err());

    let command: Shape = round_trip(&data["command"]);
    command.validate(&enums, true).unwrap();
    assert!(command.validate(&enums, false).is_err());
    let checks: Refinements = round_trip(&data["checks"]);
    checks.validate().unwrap();
    assert_eq!(checks.schemas[0].bounds, Bounds::Range(i64::MIN, i64::MAX));
    assert_eq!(checks.schemas[1].bounds, Bounds::Length(0, u32::MAX));
    assert_eq!(checks.rules(&command, &checks.command).unwrap().len(), 2);

    let domain: Domain = round_trip(&data["domain"]);
    let (row, linked) = domain.prepare("order", &enums).unwrap();
    let read: Read = round_trip(&data["read"]);
    let projection = read.prepare("order", Some(&linked), &row, &enums).unwrap();
    assert_eq!(projection.result, Shape(vec![("item".into(), Kind::Text)]));
}

#[test]
fn inferred_layouts_cannot_be_declared_as_commands_or_state() {
    let data = vectors();
    let command: Shape = round_trip(&data["command"]);
    let Kind::Collection(item) = &command.0[3].1 else {
        panic!("expected row collection")
    };
    let inferred = Shape(vec![
        ("joined".into(), Kind::Optional(item.clone())),
        ("selected".into(), Kind::Object(item.clone())),
    ]);
    assert_eq!(serde_json::to_value(inferred).unwrap(), data["inferred"]);
    for field in data["inferred"].as_array().unwrap() {
        if let Ok(shape) = serde_json::from_value::<Shape>(json!([field])) {
            assert!(shape.validate(&Default::default(), false).is_err());
            assert!(shape.validate(&Default::default(), true).is_err());
        }
    }
}

#[test]
fn malformed_inputs_fail_at_decode_or_admission() {
    let mut data = vectors();
    for invalid in [
        json!({"length":[0,4294967296_u64]}),
        json!({"length":[-1,1]}),
        json!({"range":[0,9223372036854775808_u64]}),
        json!({"range":[0]}),
        json!({"unknown":[1,2]}),
    ] {
        assert!(serde_json::from_value::<Bounds>(invalid).is_err());
    }
    let mut alias = data["read"].clone();
    alias["target_revision"] = json!(3);
    assert!(serde_json::from_value::<Read>(alias).is_err());
    let mut duplicate = data["enums"].clone();
    duplicate[0]["cases"][1][1] = json!("Ouvert");
    assert!(enum_catalog(serde_json::from_value(duplicate).unwrap()).is_err());
    let enums = enum_catalog(round_trip(&data["enums"])).unwrap();
    let mut row: Shape = round_trip(&data["command"]);
    row.0[1].0 = "quantity".into();
    assert!(row.validate(&enums, true).is_err());
    data["domain"]["references"][0]["revision"] = json!(8);
    let domain: Domain = round_trip(&data["domain"]);
    assert!(domain.prepare("order", &enums).is_err());
    let command: Shape = round_trip(&data["command"]);
    data["checks"]["schemas"][0]["bounds"] = json!({"range":[2,1]});
    let checks: Refinements = round_trip(&data["checks"]);
    assert!(checks.rules(&command, &checks.command).is_err());
}

fn transitions() -> Value {
    serde_json::from_str(include_str!("transition_vectors.json")).unwrap()
}

#[test]
fn generated_programs_match_lean_decisions() {
    let data = transitions();
    for (name, cases) in [("inventory", "stock"), ("label", "labels")] {
        let (state, command): (SharedState, OperationSpec) = round_trip(&data[name]);
        let plan = command.prepare(state, Repository::AtomicEntity).unwrap();
        let decisions = data[cases].as_array().unwrap();
        assert!(!decisions.is_empty());
        for case in decisions {
            let mut expected = case.as_object().unwrap().clone();
            let Value::Object(snapshot) = expected.remove("before").unwrap() else {
                panic!("expected a Lean snapshot")
            };
            let before = plan.snapshot(snapshot).unwrap();
            let cmd = plan
                .command_row(expected.remove("command").unwrap())
                .map_err(|e| e.first())
                .unwrap();
            let decision = plan.decide(&before, &cmd).unwrap();
            assert_eq!(
                serde_json::to_value(decision.response(&plan)).unwrap(),
                Value::Object(expected)
            );
        }
    }
}

#[test]
fn reject_unknown_tags_bad_arities_and_runtime_only_values() {
    for invalid in [
        json!({"mul":[{"lit":1},{"lit":2}]}),
        json!({"choose":[{"lit":true},{"lit":false}]}),
        json!({"case":["inventory/change"]}),
        json!({"lit":null}),
        json!({"lit":9223372036854775808_u64}),
        json!({"lit":true,"command":"other"}),
    ] {
        assert!(serde_json::from_value::<Expr<String>>(invalid).is_err());
    }
    for invalid in [
        json!({"set":["label",{"lit":"missing continuation"}]}),
        json!({"emit":[{"text":{"lit":"nested tag"}},{"ret":"ok"}]}),
        json!({"emit":[[["label"]],{"ret":"ok"}]}),
    ] {
        assert!(serde_json::from_value::<Body<String>>(invalid).is_err());
    }
    assert!(serde_json::from_value::<Test<String>>(json!({"range":[1,2]})).is_err());
    assert!(serde_json::to_value(Test::<usize>::Range(1, 2)).is_err());
    assert!(serde_json::from_value::<Test<String>>(json!({"count":[0,4294967296_u64]})).is_err());
    assert!(serde_json::from_value::<Substitution>(json!(["x", "nullValue", "v"])).is_err());
    assert!(serde_json::from_value::<Substitution>(json!(["x", "null", null])).is_err());
}

#[test]
fn admission_checks_even_unselected_branches_and_boundaries() {
    fn rejects(raw: &Value, reason: &str) {
        let (state, command): (SharedState, OperationSpec) = round_trip(raw);
        let error = command
            .prepare(state, Repository::AtomicEntity)
            .err()
            .unwrap();
        assert!(error.contains(reason), "{error}");
    }
    let data = transitions();
    let mut label = data["label"].clone();
    label[1]["body"] = json!({"branch":[{"lit":true},{"ret":"ok"},{"ret":"other"}]});
    rejects(&label, "undeclared outcome");
    label[1]["body"]["branch"][2] =
        json!({"set":["label",{"add":[{"lit":1},{"lit":2}]},{"ret":"ok"}]});
    rejects(&label, "arithmetic requires");
    let mut inventory = data["inventory"].clone();
    inventory[1]["body"]["emit"][1]["branch"][0]["eq"][1]["case"][1] = json!("Reserve");
    rejects(&inventory, "unknown case");
    let mut inventory = data["inventory"].clone();
    inventory[1]["body"]["emit"][0]
        .as_array_mut()
        .unwrap()
        .swap(0, 1);
    rejects(&inventory, "event: expected field");
}
