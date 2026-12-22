//! Use the real coordinator to produce each authenticated test reply.
//! The SQLite coordinator and PostgreSQL participant commit independently.
use super::super::{Admission, WorkflowStatus, tests::load, waits::now_ms};
use super::*;

const ROLE: &str = "stock/inventory";

async fn exchange(db: &PostgresApplication, id: &str, flow: &str, payload: Json) -> Vec<u8> {
    addressed(db, id, flow, payload, None).await
}

async fn addressed(
    db: &PostgresApplication,
    id: &str,
    flow: &str,
    payload: Json,
    address: Option<&WorkflowReplyAddress>,
) -> Vec<u8> {
    let local = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let remote = std::env::var("COHESIVE_TEST_COORDINATOR").unwrap();
    let runtime = &db
        .deployment
        .as_ref()
        .unwrap()
        .participant
        .as_ref()
        .unwrap()
        .runtime;
    runtime.start(&remote, id, 10).await.unwrap();
    let mut message = json!({
        "input":{"message":{"flow":{"id":flow,"revision":1},"id":"reply",
            "sender":{"id":"stock/manager","revision":1},"payload":payload}},
        "ticket":{"instanceId":id,"position":0,"protocol":{"id":"stock/review","revision":1}},
        "timeMs":20});
    if flow == "stock/answer" {
        let mut request = json!({
            "input":{"message":{"flow":{"id":"stock/ask","revision":1},"id":"ask",
                "sender":{"id":ROLE,"revision":1},"payload":{"orderId":"A-1"}}},
            "ticket":message["ticket"],"timeMs":15});
        if let Some(address) = address {
            request["input"]["message"]["replyTo"] = json!(address);
        }
        runtime
            .send(&remote, id, ROLE, request.to_string().as_bytes())
            .await
            .unwrap();
        // The manager has access only to their role's projected request.
        let view = runtime.view(&remote, id, "stock/manager").await.unwrap();
        message["ticket"] = view["ticket"].clone();
        if let Some(route) = view["messages"][0]["input"]["message"].get("replyTo") {
            message["input"]["message"]["inReplyTo"] = route.clone();
        }
    }
    runtime
        .send(&remote, id, "stock/manager", message.to_string().as_bytes())
        .await
        .unwrap();
    let poll = runtime.request(&local, id, ROLE).await.unwrap();
    let reply = runtime
        .exchange(&remote, id, ROLE, 30, poll.to_string().as_bytes())
        .await
        .unwrap();
    serde_json::to_vec(&reply).unwrap()
}

async fn start(db: &PostgresApplication, method: &str, key: &str) -> String {
    let mut tx = db.pool.begin().await.unwrap();
    let due = now_ms(&mut tx).await.unwrap() + 120_000;
    tx.rollback().await.unwrap();
    let Admission::Accepted(id) = db
        .admit_workflow(method, key, json!({"dueAt":due,"orderId":"A-1"}))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    id
}

#[tokio::test]
#[ignore = "requires StockReview, disposable PostgreSQL and a fresh SQLite file"]
async fn live_participant_wait() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let model = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    for (field, value, reason) in [
        (
            "resume",
            json!({"exact":{"instanceId":"approved", "registration":"registration"}}),
            "invalidAddress",
        ),
        (
            "resume",
            json!({"exact":{"instanceId":"workflowId", "registration":"workflowId"}}),
            "invalidAddress",
        ),
        (
            "resume",
            json!({"correlate":{"key":"dueAt","value":"workflowId"}}),
            "invalidAddress",
        ),
        (
            "resume",
            json!({"correlate":{"key":"orderId","value":"approved"}}),
            "invalidAddress",
        ),
        ("key", json!("workflowId"), "invalidAddress"),
        (
            "operation",
            json!({"id":"stock/receipt","revision":1}),
            "incompatibleWait",
        ),
        (
            "operation",
            json!({"id":"stock/approval","revision":2}),
            "unknown operation",
        ),
    ] {
        let mut edited = model.clone();
        edited["participant"]["reactions"][0][field] = value;
        assert!(load(&edited).err().unwrap().contains(reason));
    }
    let mut edited = model.clone();
    edited["participant"]["reactions"][0]["message"] = json!({"id":"stock/answer","revision":1});
    edited["participant"]["reactions"][0]["resume"] = json!("reply");
    edited["participant"]["reactions"][2]["operation"] = json!({"id":"stock/receipt","revision":1});
    assert!(
        load(&edited)
            .err()
            .unwrap()
            .contains("participant.ambiguousReply")
    );
    let open = || load(&model).unwrap().connect(&url).unwrap();
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let id = start(&db, "review", "one").await;
    let endpoints = db.workflow_destinations(&id).await.unwrap();
    assert_eq!(endpoints.len(), 3);
    assert_eq!(endpoints[0].contract, "stock/decision");
    assert!(!endpoints[0].requires_reply);
    let reg = endpoints[0].registration.clone();
    let other = start(&db, "receipt", "two").await;
    let notice = db
        .signal_registration(&other)
        .await
        .unwrap()
        .unwrap()
        .registration;
    let decision = |instance: &str, registration: &str, valid: bool| json!({"workflowId":instance,"registration":registration,"valid":valid,"approved":false});
    for (key, body, error) in [
        (
            "crossed",
            decision(&other, &reg, true),
            "participant.inactiveWait",
        ),
        (
            "wrong",
            decision(&other, &notice, true),
            "participant.wrongWorkflow",
        ),
        (
            "guard",
            decision(&id, &reg, false),
            "participant.signalRejected",
        ),
    ] {
        let reply = exchange(&db, key, "stock/decision", body).await;
        assert_eq!(
            db.confirm_participant(key, &reply).await.unwrap_err(),
            error
        );
    }
    let msg = exchange(&db, "first", "stock/decision", decision(&id, &reg, true)).await;
    let ack = exchange(
        &db,
        "second",
        "stock/ack",
        json!({"workflowId":other,"registration":notice}),
    )
    .await;
    sqlx::query(
        "ALTER TABLE public.cohesive_sync_publications ADD CONSTRAINT fault CHECK(false) NOT VALID",
    )
    .execute(&db.pool)
    .await
    .unwrap();
    for (key, body) in [("first", &msg), ("second", &ack)] {
        assert!(
            db.confirm_participant(key, body)
                .await
                .unwrap_err()
                .contains("23514")
        );
    }
    sqlx::query("ALTER TABLE public.cohesive_sync_publications DROP CONSTRAINT fault")
        .execute(&db.pool)
        .await
        .unwrap();
    let untouched: i64 = sqlx::query_scalar(
        "SELECT count(*) FROM cohesive.effect_outbox WHERE NOT done AND resolution IS NULL",
    )
    .fetch_one(&db.pool)
    .await
    .unwrap();
    assert_eq!(untouched, 2);
    assert!(!db.dispatch_pending().await.unwrap());
    let (a, b) = tokio::join!(
        db.confirm_participant("first", &msg),
        db.confirm_participant("first", &msg)
    );
    let receipt = a.unwrap();
    assert_eq!(receipt, b.unwrap());
    let result = &receipt["settlements"][0][0];
    assert_eq!(result["workflow"], id);
    assert_eq!(result["registration"], reg);
    assert_eq!(result["disposition"], "buffered");
    let direct = db.confirm_participant("second", &ack).await.unwrap();
    assert_eq!(direct["settlements"][0][0]["disposition"], "received");
    db.pool.close().await;
    let db = open();
    for _ in 0..2 {
        assert!(db.dispatch_pending().await.unwrap());
    }
    assert!(!db.dispatch_pending().await.unwrap());
    for (instance, expected) in [(&id, "declined"), (&other, "received")] {
        assert!(
            matches!(db.workflow_status(instance).await.unwrap(),Some(WorkflowStatus::Completed(value)) if value==expected)
        );
    }
    assert_eq!(
        db.confirm_participant("first", &msg).await.unwrap(),
        receipt
    );
    assert_eq!(
        db.confirm_participant("second", &ack).await.unwrap(),
        direct
    );
    let stale = exchange(&db, "late", "stock/decision", decision(&id, &reg, true)).await;
    assert_eq!(
        db.confirm_participant("late", &stale).await.unwrap_err(),
        "participant.inactiveWait"
    );
    let count: i64 = sqlx::query_scalar("SELECT count(*) FROM cohesive.invocations")
        .fetch_one(&db.pool)
        .await
        .unwrap();
    assert_eq!(count, 2);

    // Same order and workflow, two active waits. Never select an arbitrary
    // registration. An exact return address disambiguates the first one.
    let first = start(&db, "review", "alpha").await;
    let second = start(&db, "review", "beta").await;
    let addresses = db.workflow_reply_addresses(&first).await.unwrap();
    let [address] = &addresses[..] else {
        panic!("one response contract")
    };
    assert_eq!(address.contract(), ("stock/answer", 1));
    assert_eq!(
        open().workflow_reply_addresses(&first).await.unwrap(),
        addresses
    );
    assert_ne!(
        db.workflow_reply_addresses(&second).await.unwrap(),
        addresses
    );
    assert!(
        db.workflow_reply_addresses(&other)
            .await
            .unwrap()
            .is_empty()
    );
    let release = |order: &str| json!({"order": order});
    for (key, order, reason) in [
        ("ambiguous", "A-1", "participant.ambiguousWait"),
        ("absent", "A-2", "participant.inactiveWait"),
        ("empty", "", "participant.invalidAddress"),
    ] {
        let msg = exchange(&db, key, "stock/released", release(order)).await;
        assert_eq!(db.confirm_participant(key, &msg).await.unwrap_err(), reason);
    }
    let body = json!({"approved":false});
    let no_route = exchange(&db, "unaddressed", "stock/answer", body.clone()).await;
    assert_eq!(
        db.confirm_participant("unaddressed", &no_route)
            .await
            .unwrap_err(),
        "participant.invalidAddress"
    );
    let answer = addressed(&db, "response", "stock/answer", body.clone(), Some(address)).await;
    // Even a structurally well-formed registration from the same operation
    // cannot replace the address offered on this projected request.
    let mut tampered: Json = serde_json::from_slice(&answer).unwrap();
    tampered["view"]["messages"][1]["input"]["message"]["inReplyTo"] =
        json!(db.workflow_reply_addresses(&second).await.unwrap()[0]);
    assert_eq!(
        db.confirm_participant("response", tampered.to_string().as_bytes())
            .await
            .unwrap_err(),
        "protocol.invalidProjection"
    );
    let receipt = db.confirm_participant("response", &answer).await.unwrap();
    assert_eq!(receipt["settlements"][1][0]["workflow"], first);
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(db.workflow_status(&first).await.unwrap(),
        Some(WorkflowStatus::Completed(status)) if status=="declined"));
    assert!(
        db.workflow_reply_addresses(&first)
            .await
            .unwrap()
            .is_empty()
    );
    let stale = addressed(&db, "old", "stock/answer", body, Some(address)).await;
    assert_eq!(
        db.confirm_participant("old", &stale).await.unwrap_err(),
        "participant.inactiveWait"
    );

    let released = exchange(&db, "release", "stock/released", release("A-1")).await;
    let (left, right) = tokio::join!(
        db.confirm_participant("release", &released),
        db.confirm_participant("release", &released)
    );
    let matched = left.unwrap();
    assert_eq!(right.unwrap(), matched);
    assert_eq!(matched["settlements"][0][0]["workflow"], second);
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(db.workflow_status(&second).await.unwrap(),
        Some(WorkflowStatus::Completed(status)) if status=="approved"));
    // Redelivery must consult the mailbox before evaluating a now different join.
    let third = start(&db, "review", "gamma").await;
    assert_eq!(
        open()
            .confirm_participant("release", &released)
            .await
            .unwrap(),
        matched
    );
    assert_eq!(
        db.confirm_participant("response", &answer).await.unwrap(),
        receipt
    );
    assert!(
        !db.workflow_reply_addresses(&third)
            .await
            .unwrap()
            .is_empty()
    );
    assert!(!db.dispatch_pending().await.unwrap());

    // The authority's timestamp is early. The local database nevertheless
    // rejects a notice after its own deadline, leaving the timer runnable.
    let mut tx = db.pool.begin().await.unwrap();
    let due = now_ms(&mut tx).await.unwrap() - 1;
    tx.rollback().await.unwrap();
    let Admission::Accepted(expired) = db
        .admit_workflow("receipt", "expired", json!({"dueAt":due,"orderId":"A-1"}))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let address = db
        .signal_registration(&expired)
        .await
        .unwrap()
        .unwrap()
        .registration;
    let late = exchange(
        &db,
        "past",
        "stock/ack",
        json!({"workflowId":expired,"registration":address}),
    )
    .await;
    assert_eq!(
        db.confirm_participant("past", &late).await.unwrap_err(),
        "late signal"
    );
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(
        db.workflow_status(&expired).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
}
