//! Exercise the generated profile independently of the privileged planner.
use super::round_trip;
use crate::plan::{codec::placement::*, package, query::QueryPlan};
use serde_json::{Value, json};

fn vectors() -> Value {
    serde_json::from_str(include_str!("../placement_vectors.json")).unwrap()
}

#[test]
fn lean_placement_evidence_round_trips() {
    let data = vectors();
    let deployment: Deployment = round_trip(&data["deployment"]);
    let manifest: Manifest = round_trip(&data["manifest"]);
    assert_eq!(manifest.planner, VERSION);
    assert_eq!(manifest.rejected[0].code, RejectionCode::CrossSourceJoin);
    assert_eq!(manifest.policy, deployment.policy);
    assert_eq!(manifest.bindings["store/item"], deployment.bindings[0]);
    let scan = &manifest.requirements[0];
    assert!(matches!(scan.demand, Demand::Scan { .. }));
    assert!(matches!(
        manifest.stages[scan.stage.unwrap()].action,
        Action::PartitionBatch { batch_size: 4, .. }
    ));
}

#[test]
fn reject_malformed_deployments_and_cross_profile_fields() {
    let data = vectors();
    let deployment = &data["deployment"];
    for (path, value) in [
        ("/policy/boundedMixed/batchSize", json!(-1)),
        ("/consistency", json!({"independent":null})),
        ("/bindings/0/adapter/profile", json!("partitionBatchV3")),
        ("/bindings/0/adapter/maxKeyBytes", Value::Null),
        ("/bindings/0/guarantees/1", json!({"complete":null})),
        ("/bindings/0/transfer", Value::Null),
    ] {
        let mut bad = deployment.clone();
        *bad.pointer_mut(path).unwrap() = value;
        assert!(serde_json::from_value::<Deployment>(bad).is_err(), "{path}");
    }
    let mut sql: Value = serde_json::from_str(include_str!(
        "../../../../lean/Examples/Placement/postgres.json"
    ))
    .unwrap();
    sql["bindings"][0]["adapter"]["maxAggregateRows"] = Value::Null;
    assert!(serde_json::from_value::<Deployment>(sql).is_err());
    let mut bad = deployment.clone();
    bad["bindings"][0]["adapter"]["columns"] = json!([]);
    assert!(serde_json::from_value::<Deployment>(bad).is_err());
    let duplicate = deployment.to_string().replace(
        r#""profile":"#,
        r#""profi\u006ce":"partitionBatchV2","profile":"#,
    );
    assert!(serde_json::from_str::<Deployment>(&duplicate).is_err());
    assert!(serde_json::from_value::<Deployment>(data["manifest"].clone()).is_err());
}

#[test]
fn reject_unknown_or_inconsistent_evidence_shapes() {
    let data = vectors();
    for (path, value) in [
        ("/stages/0/operation", json!("unknown")),
        ("/stages/0/parameters/0", json!("untrusted")),
        ("/stages/0/aggregate", Value::Null),
        ("/stages/1/statement", json!("unexpected")),
        ("/requirements/0/op", json!("collect")),
        ("/requirements/1/requires/0", json!("unknown")),
        ("/requirements/1/stage", Value::Null),
        ("/methods/store~1item/0", json!("unknown")),
        ("/decision", json!("unqualified")),
        ("/rejected/0/candidate", json!("unknown")),
        ("/rejected/0/code", json!("unknown")),
        ("/rejected/0/code", json!({"crossSourceJoin":null})),
    ] {
        let mut bad = data["manifest"].clone();
        if let Some(slot) = bad.pointer_mut(path) {
            *slot = value;
        } else {
            let (parent, key) = path.rsplit_once('/').unwrap();
            bad.pointer_mut(parent).unwrap()[key] = value;
        }
        assert!(serde_json::from_value::<Manifest>(bad).is_err(), "{path}");
    }
}

#[test]
fn generated_reader_consumes_real_aggregate_and_rejected_reports() {
    let fixtures: Value = serde_json::from_str(include_str!("../query_vectors.json")).unwrap();
    let model = &fixtures["queries"]["coverage"]["model"];
    let bytes = package(&model.to_string()).unwrap();
    let query = QueryPlan::load(bytes.as_bytes()).unwrap();
    let deploy = |s: &'static [u8]| Some(s);
    for (config, location) in [
        (None, Location::Memory),
        (
            deploy(include_bytes!(
                "../../../../lean/Examples/Placement/postgres.json"
            )),
            Location::Database,
        ),
        (
            deploy(include_bytes!(
                "../../../../lean/Examples/Placement/sqlite.json"
            )),
            Location::Database,
        ),
        (
            deploy(include_bytes!(
                "../../../../lean/Examples/Placement/split.json"
            )),
            Location::Unavailable,
        ),
    ] {
        let plan = query.place(config).unwrap();
        let manifest: Manifest = round_trip(plan.explain());
        assert_eq!(manifest.location, location);
        assert_eq!(manifest.physical, plan.fingerprint());
        if location == Location::Database {
            assert!(matches!(
                manifest.stages.as_slice(),
                [Stage {
                    action: Action::Statement(Statement {
                        aggregate: Some(_),
                        ..
                    }),
                    ..
                }]
            ));
        }
    }
}

#[cfg(feature = "host")]
#[test]
fn approvals_require_unique_query_identities() {
    let pins = crate::Runtime::decode_query_pins;
    assert_eq!(pins(br#"{"a/b":"approved"}"#).unwrap()["a/b"], "approved");
    assert!(pins(br#"{"a/b":"stale","a\u002fb":"approved"}"#).is_err());
    assert!(pins(br#"{"a/b":null}"#).is_err());
}
