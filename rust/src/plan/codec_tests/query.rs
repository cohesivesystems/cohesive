//! These fixtures come from actual Lean plans. Exercise both directions of
//! the logical codec and run the re-encoded bytes through normal admission.
use super::round_trip;
use crate::plan::{codec::QuerySpec, package, query::QueryPlan};
use serde_json::{Value, json};

fn vectors() -> Value {
    serde_json::from_str(include_str!("../query_vectors.json")).unwrap()
}

#[test]
fn reencoded_queries_match_the_lean_interpreter() {
    let data = vectors();
    let request = serde_json::to_vec(&data["request"]).unwrap();
    let partition = data["partition"].as_str().unwrap();
    let queries = data["queries"].as_object().unwrap();
    assert!(!queries.is_empty());
    for (name, case) in queries {
        let spec: QuerySpec = round_trip(&case["model"]);
        let bytes = package(&serde_json::to_string(&spec).unwrap()).unwrap();
        let plan = QueryPlan::load(bytes.as_bytes()).unwrap();
        let actual = plan.execute(partition, &request).unwrap();
        assert_eq!(actual, json!({"rows": case["rows"]}), "{name}");
    }
}

#[test]
fn reject_unknown_tags_bad_arities_and_undeclared_members() {
    let data = vectors();
    let model = &data["queries"]["coverage"]["model"];
    // These point at the outer projection, correlated child and join.
    for (path, replacement) in [
        ("/plan", json!({"union": []})),
        (
            "/plan",
            json!({"group": [{"scan": {"id":"r", "revision":1}}, []]}),
        ),
        ("/plan/project/0/bind/5", json!("first")),
        ("/plan/project/0/bind/5", json!(0)),
        ("/plan/project/0/bind/2/leftJoin/3", json!({"eq": []})),
        (
            "/plan/project/0/bind/3",
            json!([["nested", {"optional": []}]]),
        ),
    ] {
        let mut bad = model.clone();
        *bad.pointer_mut(path).unwrap() = replacement;
        assert!(serde_json::from_value::<QuerySpec>(bad).is_err(), "{path}");
    }
    // Read duplicate members from bytes. A JSON value would already have
    // discarded the first revision before the generated decoder saw it.
    let raw = model
        .to_string()
        .replacen("\"revision\":", "\"revision\":1,\"revision\":", 1);
    let error = serde_json::from_str::<QuerySpec>(&raw).unwrap_err();
    assert!(error.to_string().contains("duplicate field"), "{error}");

    let mut bad = model.clone();
    bad["backend"] = json!("sqlite");
    assert!(serde_json::from_value::<QuerySpec>(bad).is_err());

    let mut stats = data["queries"]["stats"]["model"].clone();
    stats["plan"]["group"][2][1][1]["filter"][1] = json!({"median": {"entity": ["quantity"]}});
    assert!(serde_json::from_value::<QuerySpec>(stats).is_err());
}

fn reject_at_admission(model: &Value, reason: &str) {
    let spec: QuerySpec = round_trip(model);
    let bytes = package(&serde_json::to_string(&spec).unwrap()).unwrap();
    let error = QueryPlan::load(bytes.as_bytes())
        .err()
        .expect("invalid query");
    assert!(error.contains(reason), "{error}");
}

#[test]
fn column_order_and_binding_scope_are_checked_after_decode() {
    let data = vectors();
    let model = &data["queries"]["coverage"]["model"];
    let mut bad = model.clone();
    let bind = &mut bad["plan"]["project"][0]["bind"];
    // Reordering the child arguments alone leaves names and types intact
    // but assigns them to the wrong slots.
    bind[4].as_array_mut().unwrap().reverse();
    reject_at_admission(&bad, "argument contract mismatch");

    let mut bad = model.clone();
    let join = &mut bad["plan"]["project"][0]["bind"][2]["leftJoin"];
    // The predicate and matched columns see both inputs. Required fields
    // cannot depend on a match existing.
    join[4][2][1] = json!({"command": ["available"]});
    reject_at_admission(&bad, "unknown field");

    let mut bad = model.clone();
    bad["result"].as_array_mut().unwrap().reverse();
    reject_at_admission(&bad, "inferred shape");

    let mut bad = model.clone();
    bad["requires"] = json!(["catalog-query"]);
    reject_at_admission(&bad, "unsupported capability profile");
}
