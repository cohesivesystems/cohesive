//! One set of conditions and traces for both stores, run without HTTP,
//! queue deduplication or a process scheduler.
use super::*;
use crate::{Runtime, package, package_application};

const PAYLOAD: &str = include_str!("../../plan/storage_vectors.json");

pub(in crate::host) fn artifact() -> String {
    package_application(PAYLOAD.trim()).unwrap()
}

pub(in crate::host) fn stock() -> Vec<(&'static str, String, Json)> {
    vec![(
        "stock",
        "sku".into(),
        json!({"sku":"sku","partition":"local","available":5}),
    )]
}

#[test]
fn admission_rejects_weaker_or_inconsistent_bindings() {
    let bytes = artifact();
    assert!(Runtime::load(bytes.as_bytes()).is_err());
    let insufficient = Application::for_storage(bytes.as_bytes(), &[Capability::AtomicReceipts]);
    assert!(insufficient.err().unwrap().contains("atomic absence"));
    let original = serde_json::from_str::<Json>(PAYLOAD).unwrap()["model"].take();
    let mut durable = original.clone();
    for module in durable["entities"].as_array_mut().unwrap() {
        module["state"]["repository"] = json!("durableReceipts");
    }
    let durable = package(&durable.to_string()).unwrap();
    assert!(
        MemoryCommands::prepare(durable.as_bytes(), stock())
            .err()
            .unwrap()
            .contains("DurableReceipts")
    );
    let mut wrong_partition = stock();
    wrong_partition[0].2["partition"] = json!("east");
    assert!(MemoryCommands::prepare(bytes.as_bytes(), wrong_partition).is_err());
    for (path, value, reason) in [
        (
            "/entities/2/transitions/0/subject/absent/revision",
            json!(9),
            "unresolved target",
        ),
        (
            "/entities/2/transitions/0/subject/absent/id",
            json!("orders/create"),
            "own root",
        ),
        (
            "/entities/2/transitions/0/subject/absent/id",
            json!("fulfillment/by-id"),
            "own root",
        ),
        (
            "/entities/2/creates/0/1/partition",
            json!("other"),
            "initializer",
        ),
        (
            "/entities/1/state/repository",
            json!("atomicEntity"),
            "repository cannot provide",
        ),
    ] {
        let mut bad = original.clone();
        *bad.pointer_mut(path).unwrap() = value;
        let error = Application::load(package(&bad.to_string()).unwrap().as_bytes())
            .err()
            .unwrap();
        assert!(error.contains(reason), "{path}: {error}");
    }
    let mut missing = original;
    missing["entities"][2]["transitions"][0]
        .as_object_mut()
        .unwrap()
        .remove("subject");
    assert!(Application::load(package(&missing.to_string()).unwrap().as_bytes()).is_err());
}

fn pin(payload: &str, op: &str) -> Json {
    let bytes = package_application(payload.trim()).unwrap();
    let report = Application::inspect(bytes.as_bytes()).unwrap();
    report["manifest"]["definitions"]
        .as_array()
        .unwrap()
        .iter()
        .find(|d| d["reference"]["target"]["id"] == op)
        .unwrap()
        .clone()
}
#[test]
fn event_pins_follow_payload_and_are_dependencies_of_the_producer() {
    let reserved = pin(PAYLOAD, "fulfillment/stock-reserved");
    assert_eq!(reserved["reference"]["kind"], "event");
    let reserve = pin(PAYLOAD, "fulfillment/reserve");
    assert!(
        reserve["dependencies"]
            .as_array()
            .unwrap()
            .contains(&reserved["reference"])
    );
    let mut changed = serde_json::from_str::<Json>(PAYLOAD).unwrap();
    let op = &mut changed["model"]["entities"][1]["transitions"][0];
    op["outputs"]["events"][0][1][1][0] = json!("units");
    op["body"]["set"][2]["emit"][0][1][1][0] = json!("units");
    let changed = changed.to_string();
    assert_ne!(reserved, pin(&changed, "fulfillment/stock-reserved"));
    assert_ne!(reserve, pin(&changed, "fulfillment/reserve"));
    assert_eq!(
        pin(PAYLOAD, "fulfillment/stock-depleted"),
        pin(&changed, "fulfillment/stock-depleted")
    );
}

#[test]
fn reject_inconsistent_event_declarations_and_projections_before_execution() {
    let original = serde_json::from_str::<Json>(PAYLOAD).unwrap()["model"].take();
    let reject = |bad: Json, reason: &str| {
        let error = Application::load(package(&bad.to_string()).unwrap().as_bytes())
            .err()
            .unwrap();
        assert!(error.contains(reason), "{error}");
    };
    for (path, value, reason) in [
        ("/outputs/events/0/0/revision", json!(0), "invalid identity"),
        (
            "/outputs/events/1/0/id",
            json!("fulfillment/stock-reserved"),
            "duplicate event contract",
        ),
        (
            "/body/set/2/emit/0/0/revision",
            json!(2),
            "undeclared event",
        ),
        ("/body/set/2/emit/0/1/0/0", json!("other"), "expected field"),
        (
            "/body/set/2/emit/0/1/1/1",
            json!({"entity":"sku"}),
            "event.quantity",
        ),
        (
            "/body/set/2/emit/1/branch/1/emit/0/0/id",
            json!("other"),
            "undeclared event",
        ),
        ("/body/set/2/emit/0", json!([]), "expected a named event"),
    ] {
        let mut bad = original.clone();
        *bad["entities"][1]["transitions"][0]
            .pointer_mut(path)
            .unwrap() = value;
        reject(bad, reason);
    }
    let mut mixed = original.clone();
    mixed["entities"][1]["transitions"][0]["outputs"]["event"] = json!([]);
    reject(mixed, "exactly one event contract form");

    let mut conflict = original;
    let ops = &mut conflict["entities"][1]["transitions"];
    ops[1]["outputs"].as_object_mut().unwrap().remove("event");
    ops[1]["outputs"]["events"] = ops[0]["outputs"]["events"].clone();
    ops[1]["outputs"]["events"][0][0]["revision"] = json!(2);
    reject(conflict, "conflicting event contract");
}

#[test]
fn concurrency_requirement_is_pinned_and_cannot_be_silently_downgraded() {
    let mut payload = serde_json::from_str::<Json>(PAYLOAD).unwrap();
    payload["model"]["entities"][1]["concurrency"] = json!("serialized");
    assert!(
        package_application(&payload.to_string())
            .unwrap_err()
            .contains("capability mismatch")
    );
    let tags = payload["requires"].as_array_mut().unwrap();
    let slot = tags.iter().position(|t| t == "transitions").unwrap();
    tags.insert(slot, json!("serialized-commands"));
    let changed = payload.to_string();
    assert_ne!(
        pin(PAYLOAD, "fulfillment/reserve"),
        pin(&changed, "fulfillment/reserve")
    );
    assert_eq!(
        pin(PAYLOAD, "fulfillment/record"),
        pin(&changed, "fulfillment/record")
    );
    let frame = package_application(&changed).unwrap();
    assert!(
        MemoryCommands::prepare(frame.as_bytes(), stock())
            .err()
            .unwrap()
            .contains("SerializedCommands")
    );
    // Even without a capability manifest, the typed loader must reject
    // the previous field name instead of silently selecting optimistic mode.
    let mut legacy = serde_json::from_str::<Json>(PAYLOAD).unwrap()["model"].take();
    legacy["entities"][1]["turns"] = json!("serialized");
    let bytes = package(&legacy.to_string()).unwrap();
    let error = Application::load(bytes.as_bytes()).err().unwrap();
    assert!(error.contains("unknown field `turns`"), "{error}");

    // Explicit optimistic declarations lower to omission.
    for bad in [json!("optimistic"), json!("mystery"), json!(null)] {
        payload["model"]["entities"][1]["concurrency"] = bad;
        assert!(package_application(&payload.to_string()).is_err());
    }
}

#[test]
fn initializer_is_a_pinned_dependency_of_the_creation_command_only() {
    let mut changed = serde_json::from_str::<Json>(PAYLOAD).unwrap();
    changed["model"]["entities"][2]["creates"][0][1]["quantity"] = json!(2);
    let changed = changed.to_string();
    let record = pin(PAYLOAD, "fulfillment/record");
    assert!(
        record["dependencies"]
            .as_array()
            .unwrap()
            .iter()
            .any(|d| d["target"]["id"] == "fulfillment/initial")
    );
    assert_ne!(record, pin(&changed, "fulfillment/record"));
    assert_eq!(
        pin(PAYLOAD, "fulfillment/reserve"),
        pin(&changed, "fulfillment/reserve")
    );
}

pub(in crate::host) async fn exercise<S: Store>(app: &Application, session: impl Fn() -> S) {
    let mut store = session();
    let (take, two) = app.direct("take", json!({"quantity":2})).unwrap();
    let (release, _) = app.direct("release", json!({"quantity":2})).unwrap();
    let (_, one) = app.direct("take", json!({"quantity":1})).unwrap();
    let op = |id, method, key, cmd| {
        app.operation(Occurrence::direct(id), method, key, cmd)
            .unwrap()
    };
    let missing = op("missing", take, "other", &two);
    assert!(missing.execute(session()).await.unwrap().is_none());

    let stale = op("stale", take, "sku", &one);
    let first = op("first", take, "sku", &two);
    let snapshot = store.read(&stale.request).await.unwrap();
    let candidate = stale.decide(snapshot).unwrap().unwrap();
    let (a, b) = tokio::join!(first.execute(session()), first.execute(session()));
    assert_eq!(a, b);
    let result = a.unwrap().unwrap();
    assert_eq!(result["after"]["available"], 3);
    assert!(!store.publish(&stale.request, &candidate).await.unwrap());
    assert!(
        store
            .lookup(stale.request.occurrence)
            .await
            .unwrap()
            .is_none()
    );
    for changed in [
        op("first", take, "sku", &one),
        op("first", take, "other", &two),
        op("first", release, "sku", &two),
    ] {
        assert!(
            changed
                .execute(session())
                .await
                .unwrap_err()
                .contains("different intent")
        );
    }
    // Later state is different. Replaying the original must retain its old result.
    let next = op("next", take, "sku", &one);
    next.execute(session()).await.unwrap();
    assert_eq!(first.execute(session()).await.unwrap().unwrap(), result);
    assert_eq!(
        store.read(&first.request).await.unwrap().unwrap().1["available"],
        2
    );

    let args = |n| json!({"orderId":"order","sku":"sku","quantity":n});
    let (record, valid) = app.direct("record", args(2)).unwrap();
    let (_, invalid) = app.direct("record", args(0)).unwrap();
    let rejected = op("invalid", record, "order", &invalid);
    let refusal = rejected.execute(session()).await.unwrap().unwrap();
    assert_eq!(refusal["applied"], false);
    assert!(store.read(&rejected.request).await.unwrap().is_none());

    // Prepare both against absence before either publisher can win.
    let a = op("left", record, "order", &valid);
    let b = op("right", record, "order", &valid);
    let change = a.decide(None).unwrap().unwrap();
    let mut other = session();
    let (left, right) = tokio::join!(
        store.publish(&a.request, &change),
        other.publish(&b.request, &change)
    );
    assert_ne!(left.as_ref().unwrap(), right.as_ref().unwrap());
    let (winner, loser) = if left.unwrap() { (a, b) } else { (b, a) };
    assert_eq!(
        winner.execute(session()).await.unwrap().unwrap(),
        change.decision
    );
    assert!(
        loser
            .execute(session())
            .await
            .unwrap_err()
            .contains("absent subject")
    );
    assert!(
        store
            .lookup(loser.request.occurrence)
            .await
            .unwrap()
            .is_none()
    );
    assert_eq!(rejected.execute(session()).await.unwrap().unwrap(), refusal);
}

#[tokio::test]
async fn volatile_commands() {
    let bytes = artifact();
    let memory = MemoryCommands::prepare(bytes.as_bytes(), stock()).unwrap();
    let app = Application::load(bytes.as_bytes()).unwrap();
    exercise(&app, || &memory).await;
    let replay = memory
        .command_once("first", "take", "sku", json!({"quantity":2}))
        .await
        .unwrap()
        .unwrap();
    assert_eq!(replay["after"]["available"], 3);
}
