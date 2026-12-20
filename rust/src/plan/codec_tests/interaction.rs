//! Each policy runs the same commands and responses through Lean and the native host.
use crate::{
    InteractionPlan, InteractionRuntime, Receiver, RequestTicket, Resolution, Turn, package,
};
use serde_json::{Value as Json, json};

fn sample(mode: &str) -> Json {
    serde_json::from_str::<Json>(include_str!("../interaction_vectors.json")).unwrap()[mode].take()
}

fn load(program: &Json) -> Result<InteractionPlan, String> {
    InteractionPlan::load(package(&program.to_string()).unwrap().as_bytes())
}

fn receiver(plan: &InteractionPlan) -> Receiver {
    Receiver {
        name: "routing".into(),
        contract: plan.requirement().clone(),
    }
}

fn bind(case: &Json, capacity: usize) -> InteractionRuntime {
    let plan = load(&case["program"]).unwrap();
    let adapter = receiver(&plan);
    plan.bind(&[adapter], capacity).unwrap()
}

fn send(runtime: &mut InteractionRuntime, rev: u64) -> (RequestTicket, Option<Json>) {
    let input = json!({"stop":"OLM","routeRevision":rev});
    let Turn::Waiting { request, committed } = runtime.start(input).unwrap() else {
        panic!("expected request")
    };
    (request, committed)
}

fn decision(mut fixture: Json) -> Json {
    for key in ["before", "command"] {
        fixture.as_object_mut().unwrap().remove(key);
    }
    fixture
}

#[test]
fn both_commit_boundaries_match_lean_on_success_and_failure() {
    for mode in ["deferred", "inline"] {
        let case = sample(mode);
        for (branch, reply) in [
            ("success", Ok(json!({"meters":270000}))),
            ("failure", Err(json!({"reason":"closed"}))),
        ] {
            let mut service = bind(&case, 1);
            let before = service.snapshot();
            assert!(matches!(
                service
                    .start(json!({"stop":"X","routeRevision":0}))
                    .unwrap(),
                Turn::Rejected(_)
            ));
            assert_eq!(service.snapshot(), before);
            let (ticket, commit) = send(&mut service, 1);
            assert_eq!(ticket.receiver(), "routing");
            assert_eq!(ticket.payload(), &case["payload"]);
            assert_eq!(
                commit,
                (mode == "deferred").then(|| decision(case["start"].clone()))
            );
            assert_eq!(service.snapshot(), case[branch]["before"]);
            let expected = Resolution::Decision(decision(case[branch].clone()));
            assert_eq!(service.settle(&ticket, reply.clone()).unwrap(), expected);
            assert_eq!(service.settle(&ticket, reply).unwrap(), expected);
            assert!(service.settle(&ticket, Ok(json!({"meters":1}))).is_err());
            assert!(
                service
                    .start(json!({"stop":"X","routeRevision":2}))
                    .is_err()
            );
            assert_eq!(service.snapshot(), case[branch]["after"]);
        }
    }
}

#[test]
fn inline_range_rejection_never_publishes_the_stop() {
    let mut service = bind(&sample("inline"), 2);
    let before = service.snapshot();
    let (ticket, _) = send(&mut service, 1);
    let Resolution::Decision(reply) = service.settle(&ticket, Ok(json!({"meters":-1}))).unwrap()
    else {
        panic!("expected domain reply")
    };
    assert_eq!(reply["applied"], false);
    assert_eq!(reply["emissions"], json!([]));
    assert_eq!(service.snapshot(), before);
    let (ticket, _) = send(&mut service, 1);
    service
        .settle(&ticket, Ok(json!({"meters":270000})))
        .unwrap();
    assert_eq!(service.snapshot()["rateMills"], 420000);
}

#[test]
fn invalid_or_foreign_reply_does_not_consume_a_wait() {
    let case = sample("deferred");
    let mut a = bind(&case, 2);
    let mut b = bind(&case, 2);
    let (ticket, _) = send(&mut a, 1);
    let (foreign, _) = send(&mut b, 1);
    let before = a.snapshot();
    assert!(a.settle(&foreign, Ok(json!({"meters":1}))).is_err());
    for reply in [
        Ok(json!({"meters":"wrong"})),
        Ok(json!({"meters":1,"target":"freight/failed"})),
        Err(json!({"meters":1})),
        Err(Json::Null),
    ] {
        assert!(a.settle(&ticket, reply).is_err());
    }
    assert_eq!(a.snapshot(), before);
    a.settle(&ticket, Ok(json!({"meters":1}))).unwrap();
    assert_eq!(a.snapshot()["meters"], 1);
}

#[test]
fn delayed_replies_cannot_overwrite_newer_routes() {
    for mode in ["deferred", "inline"] {
        for late in [Ok(json!({"meters":50})), Err(json!({"reason":"offline"}))] {
            let mut service = bind(&sample(mode), 2);
            let (old, _) = send(&mut service, 1);
            let (new, _) = send(&mut service, 2);
            service.settle(&new, Ok(json!({"meters":100}))).unwrap();
            let current = service.snapshot();
            let result = service.settle(&old, late.clone()).unwrap();
            assert_eq!(service.settle(&old, late).unwrap(), result);
            if mode == "inline" {
                assert_eq!(result, Resolution::Superseded);
            } else {
                let Resolution::Decision(rejection) = result else {
                    panic!("expected authored guard")
                };
                assert_eq!(rejection["applied"], false);
                assert_eq!(rejection["outcome"], "superseded");
            }
            assert_eq!(service.snapshot(), current);
            assert_eq!(current["meters"], 100);
        }
    }
}

#[test]
fn exact_single_receiver_and_both_handlers_are_required_at_admission() {
    let model = &sample("deferred")["program"];
    let plan = load(model).unwrap();
    assert!(load(model).unwrap().bind(&[], 1).is_err());
    assert!(
        load(model)
            .unwrap()
            .bind(&[receiver(&plan), receiver(&plan)], 1)
            .is_err()
    );
    assert!(load(model).unwrap().bind(&[receiver(&plan)], 0).is_err());
    let mut other = model.clone();
    other["contract"]["output"]
        .as_array_mut()
        .unwrap()
        .push(json!(["confidence", "integer"]));
    let changed = load(&other).unwrap();
    assert_ne!(
        changed.requirement().fingerprint,
        plan.requirement().fingerprint
    );
    assert!(changed.bind(&[receiver(&plan)], 1).is_err());
    for (path, value) in [
        ("/profile", json!("unknown")),
        ("/contract/target/revision", json!(0)),
        ("/failure", json!([])),
        ("/payload/0/1", json!({"entity":"unknown"})),
        ("/success/1/1", json!({"command":"reason"})),
        ("/program/model/endpoints/2/jsonLines/1/revision", json!(9)),
        ("/settlement", json!("inlineReply")),
    ] {
        let mut bad = model.clone();
        *bad.pointer_mut(path).unwrap() = value;
        assert!(load(&bad).is_err(), "{path}");
    }
}
