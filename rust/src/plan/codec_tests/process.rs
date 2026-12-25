//! The general scheduler contract is wider than the local executor's
//! instruction set. Verify both using actual linked Lean declarations.
use super::round_trip;
use crate::plan::{
    application::workflow_dependencies,
    codec::{DefinitionKind, Target, process::*},
};
use serde_json::{Value, json};
use std::collections::BTreeSet;

fn vectors() -> Value {
    serde_json::from_str(include_str!("../process_vectors.json")).unwrap()
}

#[test]
fn round_trip_workflows_and_schedule() {
    let data = vectors();
    for name in ["store", "batches"] {
        let workflows: Vec<(Target, Process<Flow>)> = round_trip(&data[name]);
        assert!(!workflows.is_empty());
    }
    let spec: Spec = round_trip(&data["schedule"]);
    // Shipping mixes scheduled effects and local exits. Check the block
    // tags explicitly, without Serde's untagged intermediate representation.
    let (target, shipping): (Target, Process<Value>) = round_trip(&data["shipping"]);
    for block in
        std::iter::once(&shipping.entry).chain(shipping.continuations.iter().map(|(_, b)| b))
    {
        if block.get("return").is_some() || block.get("fail").is_some() {
            let _: Flow = round_trip(block);
        } else {
            let _: Effect = round_trip(block);
        }
    }
    assert_eq!(target, spec.workflow);
    let Some(Effect::CancellationFinalizer { child }) = shipping.finalizer else {
        panic!("missing shipping finalizer")
    };
    assert_eq!(child, spec.cleanup);
    // The parallel shipping join still requires its dedicated scheduler.
    assert!(serde_json::from_value::<Process<Flow>>(data["shipping"][1].clone()).is_err());
    let bytes = crate::plan::package(&data["schedule"].to_string()).unwrap();
    crate::plan::schedule::Schedule::load(bytes.as_bytes()).unwrap();
}

#[test]
fn optional_catalog_preserves_omission_and_rejects_null() {
    let mut body = vectors()["store"][0][1].clone();
    assert!(round_trip::<Process<Flow>>(&body).refinements.is_none());
    body["refinements"] = json!({"schemas":[],"state":[],"command":[]});
    assert!(round_trip::<Process<Flow>>(&body).refinements.is_some());
    body["refinements"] = Value::Null;
    assert!(serde_json::from_value::<Process<Flow>>(body).is_err());
}

#[test]
fn flow_accepts_only_child_waits_and_supported_serial_instructions() {
    let data = vectors();
    let mut tags = BTreeSet::new();
    for wire in data["effects"].as_array().unwrap() {
        let effect: Effect = round_trip(wire);
        let tag = wire.as_object().unwrap().keys().next().unwrap();
        tags.insert(tag);
        let executable = matches!(
            effect,
            Effect::RepeatAcrossActivation(_)
                | Effect::ForEachPartition { .. }
                | Effect::CompleteRecord { .. }
                | Effect::CompensationScope { .. }
                | Effect::Join { .. }
                | Effect::ForkProjected { .. }
                | Effect::ForkOwned { .. }
                | Effect::InvokeOwned { .. }
                | Effect::DurableCut { .. }
                | Effect::Timer { .. }
                | Effect::AwaitMatch { .. }
                | Effect::Request { .. }
                | Effect::Exchange { .. }
                | Effect::EmitEvent { .. }
                | Effect::SendSignal { .. }
                | Effect::Reply { .. }
        );
        assert_eq!(
            serde_json::from_value::<Flow>(wire.clone()).is_ok(),
            executable,
            "{tag}"
        );
    }
    assert_eq!(tags.len(), 21);
}

#[test]
fn dependency_walk_distinguishes_calls_from_payloads() {
    let mut data = vectors();
    let parent = &mut data["batches"][0][1];
    let expected = workflow_dependencies(parent).unwrap();
    assert_eq!(expected.len(), 2);
    assert!(
        expected
            .iter()
            .any(|(k, t)| *k == DefinitionKind::Workflow && t.id == "fulfillment/pack-reservation")
    );
    assert!(
        expected
            .iter()
            .any(|(k, t)| *k == DefinitionKind::Query && t.id == "fulfillment/active-lines")
    );
    // The caller could supply a nested object with a target-like shape.
    parent["entry"]["fetch"][2]["minimum"] =
        json!({"lit":{"invokeProcess":[{"id":"not-a-call","revision":1}]}});
    assert_eq!(workflow_dependencies(parent).unwrap(), expected);
}

#[test]
fn partition_dependency_is_the_pinned_child() {
    let data = vectors();
    let partition = data["effects"]
        .as_array()
        .unwrap()
        .iter()
        .find(|v| v.get("forEachPartition").is_some())
        .unwrap();
    let child: Target = round_trip(&partition["forEachPartition"]["work"]["child"]["process"]);
    let body = json!({"entry":partition,"continuations":[]});
    assert_eq!(
        workflow_dependencies(&body).unwrap(),
        BTreeSet::from([(DefinitionKind::Workflow, child)])
    );
}

#[test]
fn external_finalizer_is_not_a_local_workflow_dependency() {
    let data = vectors();
    let cleanup = data["effects"]
        .as_array()
        .unwrap()
        .iter()
        .find(|v| v.get("cancellationFinalizer").is_some())
        .unwrap();
    let mut body = json!({"entry":{"return":"Done"},"continuations":[],"finalizer":cleanup});
    assert_eq!(workflow_dependencies(&body).unwrap().len(), 1);
    body["finalizerTimeoutMs"] = json!(60000);
    assert!(workflow_dependencies(&body).unwrap().is_empty());
}

#[test]
fn reject_bad_operands_and_missing_wait_members() {
    for bad in [
        json!({"parallel":{"limit":0}}),
        json!({"partitioned":{"limit":4294967296_u64,"key":"sku"}}),
        json!({"partitioned":{"limit":4}}),
        json!({"parallel":{"limit":1,"extra":true}}),
    ] {
        assert!(serde_json::from_value::<Iteration<String>>(bad).is_err());
    }
    let data = vectors();
    let wait = data["effects"]
        .as_array()
        .unwrap()
        .iter()
        .find(|v| v.get("awaitMatch").is_some())
        .unwrap();
    let mut wide = wait.clone();
    wide["awaitMatch"]["clauses"][1]["priority"] = json!(u64::MAX);
    let _: Flow = round_trip(&wide);
    for key in ["guard", "obligation"] {
        let mut bad = wait.clone();
        bad["awaitMatch"]["clauses"][0]["source"]["interaction"]
            .as_object_mut()
            .unwrap()
            .remove(key)
            .unwrap();
        assert!(serde_json::from_value::<Flow>(bad).is_err());
    }
    assert!(
        serde_json::from_value::<Flow>(json!({"durableCut":{"resume":{"target":"ok"}}})).is_err()
    );
    assert!(serde_json::from_value::<Task>(json!({"someRows":[{"id":"q","revision":1}]})).is_err());
}
