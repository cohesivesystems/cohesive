//! Cross-language contract vectors emitted by lean/Tests/SchemaCodecs.lean.
//! CI checks the fixture against Lean. Cargo tests need only the checked-in bytes.
use super::{codec::*, model::enum_catalog};
use serde::{Serialize, de::DeserializeOwned};
use serde_json::{Value, json};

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
fn inferred_layouts_serialize_but_cannot_be_declared_as_inputs() {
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
        assert!(serde_json::from_value::<Shape>(json!([field])).is_err());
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
