//! Exercise the same application through both publication profiles. The
//! digest belongs to the original model bytes, even for nested queries.
use super::round_trip;
use crate::plan::{
    application::{Application, Projection},
    codec::{
        ApplicationPayload, ApplicationSpec, Endpoint, OperationSpec, QuerySpec,
        process::{Flow, Process},
    },
    fingerprint, frame, package,
};
use serde_json::{Value, json, value::RawValue};
use std::collections::BTreeMap;

type Catalog = ApplicationSpec<QuerySpec, Process<Flow>>;

fn payload(name: &str) -> String {
    if name == "storage" {
        return include_str!("../storage_vectors.json").trim().into();
    }
    let mut fixtures: BTreeMap<String, String> =
        serde_json::from_str(include_str!("../application_vectors.json")).unwrap();
    fixtures.remove(name).unwrap()
}

fn model(name: &str) -> Value {
    serde_json::from_str::<Value>(&payload(name)).unwrap()["model"].take()
}

#[test]
fn verified_catalog_round_trips_and_loads_in_both_profiles() {
    for name in ["store", "protocols", "queryOnly", "storage"] {
        let raw = payload(name);
        let value = serde_json::from_str(&raw).unwrap();
        let _: ApplicationPayload<Catalog> = round_trip(&value);
        let borrowed: ApplicationPayload<&RawValue> = serde_json::from_str(&raw).unwrap();
        let legacy = package(borrowed.model.get()).unwrap();
        let framed = frame::package_application(&raw).unwrap();
        let a = Application::load(legacy.as_bytes()).unwrap();
        let b = Application::load(framed.as_bytes()).unwrap();
        assert_eq!(a.revision, fingerprint(borrowed.model.get()));
        assert_eq!(b.revision, fingerprint(&framed));
        assert_eq!(a.lines, b.lines);
        assert_eq!(a.routes.len(), b.routes.len());
        assert_eq!(a.ops.len(), b.ops.len());
    }
}

#[test]
fn same_command_has_independent_protocol_bindings() {
    let raw = model("protocols");
    let app = Application::load(package(&raw.to_string()).unwrap().as_bytes()).unwrap();
    let submit = app.lines["submit"];
    let [read, projected, direct, full] = app.routes.as_slice() else {
        panic!("expected four routes")
    };
    assert!(read.get && !projected.get);
    assert_eq!(read.path, projected.path);
    assert_eq!(projected.operation, submit);
    assert_eq!(direct.operation, submit);
    assert_eq!(full.operation, submit);
    assert!(projected.projection == Projection::Row(read.operation));
    assert!(direct.projection == Projection::Standard);
    assert!(full.projection == Projection::Decision);
    assert_eq!(projected.statuses, [200, 409]);
    assert_eq!(direct.statuses, [202, 422]);
    assert_eq!(full.statuses, [201, 403]);
}

#[test]
fn service_membership_includes_result_authority_and_unbound_members() {
    let original = model("protocols");
    let load = |m: &Value| Application::load(package(&m.to_string()).unwrap().as_bytes());
    let mut unbound = original.clone();
    unbound["endpoints"] = json!([]);
    let interface = load(&unbound).unwrap();
    assert!(interface.routes.is_empty() && interface.lines.is_empty());
    let reject = |m: &Value, reason: &str| {
        let error = load(m).err().expect("invalid service accepted");
        assert!(error.contains(reason), "{error}");
    };

    let mut changed = unbound.clone();
    changed["service"]["operations"][0][1]["decision"]["revision"] = json!(99);
    reject(&changed, "unresolved target");
    let mut changed = unbound.clone();
    changed["service"]["operations"][1][1]["action"][1] =
        json!({"id": "inventory/summary", "revision": 1});
    reject(&changed, "incompatible service operation");
    let mut changed = original.clone();
    changed["service"]["operations"]
        .as_array_mut()
        .unwrap()
        .swap(0, 1);
    reject(&changed, "noncanonical");
    changed["service"]["operations"] = json!([]);
    reject(&changed, "expected a named service");
    let mut changed = original.clone();
    changed["service"]["operations"][1][0] = json!("inspect");
    reject(&changed, "noncanonical");
    let mut changed = original.clone();
    changed["service"]["operations"][1][1] = changed["service"]["operations"][0][1].clone();
    reject(&changed, "ambiguous");
    for i in 0..4 {
        let mut missing = original.clone();
        missing["service"]["operations"]
            .as_array_mut()
            .unwrap()
            .remove(i);
        reject(&missing, "undeclared service operation");
    }
    // A perfectly valid direct read still needs its own public declaration.
    let mut leaked = original.clone();
    leaked["endpoints"].as_array_mut().unwrap().push(json!({
        "jsonLines": ["stock", {"id": "inventory/summary", "revision": 1}]
    }));
    reject(&leaked, "undeclared service operation");
    leaked["service"] = Value::Null;
    assert!(load(&leaked).is_err());
}

#[test]
fn service_membership_is_manifested_and_inspectable() {
    let mut raw: Value = serde_json::from_str(&payload("protocols")).unwrap();
    let frame = frame::package_application(&raw.to_string()).unwrap();
    let report = Application::inspect(frame.as_bytes()).unwrap();
    assert_eq!(report["service"], raw["model"]["service"]);
    raw["requires"]
        .as_array_mut()
        .unwrap()
        .retain(|c| c != "service-operations");
    assert!(frame::package_application(&raw.to_string()).is_err());
}

#[test]
fn embedded_query_retains_original_bytes() {
    let mut raw = model("queryOnly");
    let query = raw["queries"][0].take();
    let pretty = serde_json::to_string_pretty(&query).unwrap();
    let compact = query.to_string();
    raw["queries"][0] = query;
    let changed = raw.to_string().replacen(&compact, &pretty, 1);
    let app = Application::load(package(&changed).unwrap().as_bytes()).unwrap();
    let (_, plan) = app.queries().next().unwrap();
    assert_eq!(plan.revision(), fingerprint(&pretty));
    assert_ne!(plan.revision(), fingerprint(&compact));
}

#[test]
fn reject_operation_overrides_missing_evidence_and_malformed_routes() {
    let original = model("protocols");
    let command = &original["entities"][0]["transitions"][0];
    for key in [
        "entity",
        "domain",
        "state",
        "invariant",
        "repository",
        "seeds",
    ] {
        let mut bad = command.clone();
        bad[key] = json!([]);
        assert!(
            serde_json::from_value::<OperationSpec>(bad).is_err(),
            "{key}"
        );
    }
    for key in ["revision", "verification"] {
        let mut bad = original.clone();
        bad["entities"][0]["transitions"][0]
            .as_object_mut()
            .unwrap()
            .remove(key)
            .unwrap();
        assert!(serde_json::from_value::<Catalog>(bad).is_err(), "{key}");
    }
    let target = json!({"id": "op", "revision": 1});
    for bad in [
        json!({"decision": ["apply", "/apply/{id}", target, []]}),
        json!({"http": ["read", "/read", target, [["ok", 65536]]]}),
        json!({"jsonLines": ["method", target, []]}),
        json!({"unknown": ["method", target]}),
    ] {
        assert!(serde_json::from_value::<Endpoint>(bad).is_err());
    }
    let duplicate = command.to_string().replacen(
        "\"verification\":",
        "\"verification\":\"pending\",\"verification\":",
        1,
    );
    let err = serde_json::from_str::<OperationSpec>(&duplicate).unwrap_err();
    assert!(err.to_string().contains("duplicate field"), "{err}");
}

#[test]
fn decoded_operations_still_require_semantic_admission() {
    let original = model("protocols");
    for (path, replacement, reason) in [
        (
            "/entities/0/transitions/0/verification",
            json!("pending"),
            "unsupported verification",
        ),
        (
            "/endpoints/2/jsonLines/1/revision",
            json!(99),
            "unresolved target",
        ),
        (
            "/endpoints/1/decision/3/0/1",
            json!(204),
            "invalid or duplicate response",
        ),
        (
            "/endpoints/1/decision/3/0/0",
            json!("notDraft"),
            "declaration order",
        ),
        (
            "/entities/1/state/repository",
            json!("durableAtomicEntity"),
            "cannot provide",
        ),
    ] {
        let mut bad = original.clone();
        *bad.pointer_mut(path).unwrap() = replacement;
        let _: Catalog = round_trip(&bad);
        let err = Application::load(package(&bad.to_string()).unwrap().as_bytes())
            .err()
            .expect("invalid application");
        assert!(err.contains(reason), "{path}: {err}");
    }
    let mut legacy = original;
    legacy.as_object_mut().unwrap().remove("queries").unwrap();
    let _: Catalog = round_trip(&legacy);
    Application::load(package(&legacy.to_string()).unwrap().as_bytes()).unwrap();
    legacy["queries"] = Value::Null;
    assert!(serde_json::from_value::<Catalog>(legacy).is_err());
}

#[test]
fn query_profile_order_is_independent_of_manifest_order() {
    let mut body: Value = serde_json::from_str(&payload("queryOnly")).unwrap();
    let query = &mut body["model"]["queries"][0]["requires"];
    assert_eq!(
        query,
        &json!(["catalog-query", "ordered-bags", "checked-i64"])
    );
    query.as_array_mut().unwrap().swap(1, 2);
    // The same set in manifest order still violates the query profile.
    let err = frame::package_application(&body.to_string()).unwrap_err();
    assert!(err.contains("query capability profile"), "{err}");
}

#[test]
fn point_expressions_check_both_branches_before_execution() {
    let mut body = model("store");
    let query = &mut body["entities"][0]["queries"][0];
    query["columns"] = json!([]);
    query["computed"] = json!([
        ["id", {"entity": "id"}],
        ["phase", {"choose": [{"lit":true}, {"entity":"status"}, {"entity":"status"}]}]
    ]);
    let _: Catalog = round_trip(&body);
    let load = |m: &Value| Application::load(package(&m.to_string()).unwrap().as_bytes());
    load(&body).unwrap();
    for (field, reason) in [
        (json!({"lit":"Draft"}), "expected Enum"),
        (json!({"entity":"unknown"}), "unknown field"),
        (json!({"command":"id"}), "unknown field"),
    ] {
        let mut invalid = body.clone();
        invalid["entities"][0]["queries"][0]["computed"][1][1]["choose"][2] = field;
        let err = load(&invalid).err().expect("invalid projection");
        assert!(err.contains(reason), "{err}");
    }
    body["entities"][0]["queries"][0]["columns"] = json!([["id", "id"]]);
    assert!(load(&body).err().unwrap().contains("exactly one"));
}
