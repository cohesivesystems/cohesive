//! Exercise the deployment boundary separately from the public crash suite.
use super::{
    tests::{load, storage_with_serialized_roots},
    *,
};

#[test]
fn automatic_recovery_rejects_ephemeral_receipts() {
    let mut spec = storage_with_serialized_roots(&[]);
    spec["infrastructure"]["processes"] = json!({"postgresJournal":"primary"});
    spec["infrastructure"]["admission"] = json!({"capacity":2});
    spec["infrastructure"]["resources"][0]["postgres"]["durability"] = json!("synchronous");
    assert!(load(&spec).err().unwrap().contains("schedulerUnavailable"));
}

#[test]
fn required_workflows_cannot_use_a_host_local_queue_or_a_bare_store() {
    // Include a private workflow. Admission must cover the whole linked catalog.
    let mut spec = storage_with_serialized_roots(&[]);
    let target = json!({"id":"test/retain","revision":7});
    spec["program"]["workflows"] = json!([[target, {
        "input":[], "entry":{"return":"Done"}, "outcomes":["Done"], "source":"test",
        "continuations":[], "finalizer":null, "recovery":"continueAttempt","durability":"required"
    }]]);
    assert_eq!(
        load(&spec).err().unwrap(),
        format!(
            "deployment blocked {}",
            json!([{"workflowDurabilityUnavailable":target}])
        )
    );
    let program = crate::package(&spec["program"].to_string()).unwrap();
    let bytes = program.as_bytes();
    for reason in [
        PostgresApplication::prepare(bytes, "invalid")
            .err()
            .unwrap(),
        crate::Runtime::load(bytes).err().unwrap(),
        crate::MemoryCommands::prepare(bytes, vec![]).err().unwrap(),
    ] {
        assert!(
            reason.contains("test/retain@7 requires a durable workflow deployment"),
            "{reason}"
        );
    }
    spec["program"]["workflows"][0][1]["recovery"] = json!("restartAttempt");
    assert!(
        load(&spec)
            .err()
            .unwrap()
            .contains("expected continueAttempt")
    );
}

#[tokio::test]
#[ignore = "requires disposable PostgreSQL from fulfillment/check.py"]
async fn live_durable_admission() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let mut spec = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    spec["infrastructure"]["admission"] = json!({"capacity":2});
    let mut wrong = spec.clone();
    wrong["infrastructure"]["processes"] = json!({"postgresJournal":"wrong"});
    assert!(load(&wrong).err().unwrap().contains("schedulerUnavailable"));
    let mut local = spec.clone();
    local["infrastructure"]["processes"] = json!("hostLocal");
    local["infrastructure"]["admission"]["acceptLoss"] = json!({"owner":"ops","reason":"test"});
    assert_eq!(
        load(&local).err().unwrap(),
        format!(
            "deployment blocked {}",
            json!([{"workflowDurabilityUnavailable":spec["program"]["workflows"][0][0]}])
        )
    );
    // Exercise a real engine failure exit instead of a completed business rejection.
    let no_order = &mut spec["program"]["workflows"][0][1]["entry"]["perform"][2];
    assert_eq!(no_order, &json!({"return":"OrderMissing"}));
    *no_order = json!({"fail":"OrderMissing"});
    let mut waived = spec.clone();
    waived["infrastructure"]["admission"]["acceptLoss"] = json!({"owner":"ops","reason":"test"});
    assert!(
        load(&waived)
            .err()
            .unwrap()
            .contains("schedulerUnavailable")
    );

    let open = || load(&spec).unwrap().connect(&url).unwrap();
    let args = |id| json!({"orderId":id, "sku":"unknown", "quantity":1});
    {
        let pg = open();
        pg.initialize(vec![(
            "order",
            "B".into(),
            json!({"id":"B","partition":"local","status":"Draft"}),
        )])
        .await
        .unwrap();
        pg.verify().await.unwrap();
        assert!(pg.workflow("fulfill", "raw", args("A")).await.is_err());
        // Lose the acknowledgment of a committed admission before dispatch.
        pg.admit_workflow("fulfill", "a", args("A")).await.unwrap();
    }
    let pg = open();
    let Admission::Accepted(id) = pg.admit_workflow("fulfill", "a", args("A")).await.unwrap()
    else {
        panic!()
    };
    let Admission::Accepted(next) = pg.admit_workflow("fulfill", "b", args("B")).await.unwrap()
    else {
        panic!()
    };
    assert!(matches!(
        pg.admit_workflow("fulfill", "c", args("B")).await.unwrap(),
        Admission::Full
    ));
    assert!(matches!(
        pg.admit_workflow("fulfill", "a", args("B")).await.unwrap(),
        Admission::Conflict
    ));

    // An alien slot or trailing observation cannot authorize new effects or completion.
    for (history, error) in [
        (json!([{"slot":999,"passed":false}]), "diverged"),
        (
            json!([{"slot":0,"passed":false},{"slot":1,"passed":true}]),
            "past exit",
        ),
    ] {
        sqlx::query("UPDATE cohesive.invocations SET history=$1 WHERE request_id='a'")
            .bind(history)
            .execute(&pg.pool)
            .await
            .unwrap();
        assert!(pg.dispatch_pending().await.unwrap_err().contains(error));
        assert!(matches!(
            pg.workflow_status(&id).await.unwrap(),
            Some(WorkflowStatus::Pending)
        ));
    }
    sqlx::query("UPDATE cohesive.invocations SET history='[]' WHERE request_id='a'")
        .execute(&pg.pool)
        .await
        .unwrap();
    assert!(pg.dispatch_pending().await.unwrap());
    assert!(pg.dispatch_pending().await.unwrap());
    assert!(!pg.dispatch_pending().await.unwrap());
    drop(pg);
    let pg = open();
    assert!(matches!(
        pg.workflow_status(&id).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert!(
        matches!(pg.workflow_status(&next).await.unwrap(), Some(WorkflowStatus::Completed(s)) if s == "InventoryMissing")
    );
    #[cfg(unix)]
    {
        assert!(pg.cancel_workflow(&id, "late", "closed").await.is_err());
        assert!(pg.cancel_workflow(&next, "late", "closed").await.is_err());
    }
    // Claim before a send, then reconnect without having received any
    // provider response. The claim alone fences both route and intent.
    let mut tx = pg.pool.begin().await.unwrap();
    recovery::install_intents(&mut tx).await.unwrap();
    tx.commit().await.unwrap();
    let mut request = Request {
        occurrence: Occurrence {
            instance: &id,
            step: 3,
        },
        root: "example/inventory",
        key: "stock",
        operation: "fulfillment/reserve",
        payload: json!({"quantity":3}),
    };
    pg.claim_intent(&request).await.unwrap();
    let reopened = open();
    reopened.claim_intent(&request).await.unwrap();
    request.key = "sibling";
    assert!(
        reopened
            .claim_intent(&request)
            .await
            .unwrap_err()
            .contains("different authority")
    );
    request.key = "stock";
    request.payload = json!({"quantity":4});
    assert!(
        reopened
            .claim_intent(&request)
            .await
            .unwrap_err()
            .contains("different intent")
    );
    request.occurrence.step += 1;
    reopened.claim_intent(&request).await.unwrap();

    // A pre-cancellation journal must fail verification until migrated.
    sqlx::query(
        "ALTER TABLE cohesive.invocations DROP COLUMN cancel_state, DROP COLUMN cancellation",
    )
    .execute(&pg.pool)
    .await
    .unwrap();
    assert!(
        pg.verify()
            .await
            .unwrap_err()
            .contains("recoveryStorageMismatch")
    );
    for _ in 0..2 {
        sqlx::query(include_str!("recovery/cancellation.sql"))
            .execute(&pg.pool)
            .await
            .unwrap();
    }
    pg.verify().await.unwrap();
    assert!(
        matches!(pg.workflow_status(&next).await.unwrap(),Some(WorkflowStatus::Completed(s)) if s=="InventoryMissing")
    );
    sqlx::query("ALTER TABLE cohesive.invocations DROP COLUMN history")
        .execute(&pg.pool)
        .await
        .unwrap();
    assert!(
        pg.verify()
            .await
            .unwrap_err()
            .contains("recoveryStorageMismatch")
    );
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires the DurableEffects deployment and isolated PostgreSQL"]
async fn live_serial_effects() {
    use crate::{Effect, EffectResult::*};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let mut spec = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    let original = spec["program"]["workflows"][0][1].clone();
    for fault in [
        "cycle",
        "missing",
        "binding",
        "budget",
        "unreachable",
        "refusal",
        "ephemeral",
    ] {
        let mut program = original.clone();
        let edges = &mut program["continuations"];
        match fault {
            "cycle" => edges[0][1]["emitEvent"]["next"]["target"] = edges[0][0].clone(),
            "missing" => edges[0][1]["emitEvent"]["next"]["target"] = json!("missing"),
            "binding" => edges[0][1]["emitEvent"]["payload"]["binding"] = json!("input"),
            "budget" => {
                for n in 0..65 {
                    edges
                        .as_array_mut()
                        .unwrap()
                        .push(json!([format!("block{n}"),{"return":"OrderMissing"}]))
                }
            }
            "unreachable" => edges
                .as_array_mut()
                .unwrap()
                .push(json!(["orphan",{"return":"OrderMissing"}])),
            "refusal" => edges[2][1] = json!({"return":"ExecutionFailed"}),
            _ => {
                program.as_object_mut().unwrap().remove("durability");
            }
        }
        spec["program"]["workflows"][0][1] = program;
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[{"id":"A","status":"Draft"},{"id":"B","status":"Draft"},{"id":"C","status":"Draft"}],"inventory":[{"sku":"sku","available":9}],"reservations":[]}"#).await.unwrap();
    let args = |id| json!({"orderId":id,"sku":"sku","quantity":1});
    assert!(db.admit_workflow("fulfill", "A", args("A")).await.is_err());
    db.install_effects(
        br#"{"maxAttempts":2,"initialDelayMs":1,"maxDelayMs":5,"retryable":["timeout"]}"#,
    )
    .await
    .unwrap();
    let Admission::Accepted(id) = db.admit_workflow("fulfill", "A", args("A")).await.unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(!db.dispatch_pending().await.unwrap());
    let lease = db.claim_effect(30000).await.unwrap().unwrap();
    assert!(
        matches!(lease.effect(),Effect::Request{contract:("carrier/quote",1),input,..} if input["orderId"]=="A")
    );
    assert!(db.complete_effect(&lease, Published).await.is_err());
    assert!(
        db.complete_effect(&lease, Accepted("x".repeat(4097)))
            .await
            .is_err()
    );
    assert!(db.claim_effect(60001).await.is_err());
    // A suspended invocation must release the dispatcher to handle later work.
    let Admission::Accepted(second) = db.admit_workflow("fulfill", "B", args("B")).await.unwrap()
    else {
        panic!()
    };
    db.dispatch_pending().await.unwrap();
    let denied = db.claim_effect(30000).await.unwrap().unwrap();
    db.complete_effect(&denied, Refused).await.unwrap();
    db.dispatch_pending().await.unwrap();
    assert!(matches!(
        db.workflow_status(&second).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert!(matches!(
        db.workflow_status(&id).await.unwrap(),
        Some(WorkflowStatus::Pending)
    ));
    db.complete_effect(&lease, Accepted("ticket".into()))
        .await
        .unwrap();
    db.pool.close().await;
    let db = open();
    db.complete_effect(&lease, Accepted("ticket".into()))
        .await
        .unwrap();
    assert!(
        db.complete_effect(&lease, Accepted("changed".into()))
            .await
            .is_err()
    );
    // A valid outcome from a different task prefix cannot authorize a publication.
    sqlx::query("UPDATE cohesive.effect_outbox SET history_index=history_index+1 WHERE effect=$1")
        .bind(lease.key())
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(
        db.dispatch_pending()
            .await
            .unwrap_err()
            .contains("divergent effect history")
    );
    assert!(db.claim_effect(30000).await.unwrap().is_none());
    sqlx::query("UPDATE cohesive.effect_outbox SET history_index=history_index-1 WHERE effect=$1")
        .bind(lease.key())
        .execute(&db.pool)
        .await
        .unwrap();
    db.dispatch_pending().await.unwrap();
    let publication = db.claim_effect(30000).await.unwrap().unwrap();
    assert!(matches!(
        publication.effect(),
        Effect::Publish {
            contract: ("carrier/quoted", 1),
            receipt: "ticket"
        }
    ));
    assert_ne!(publication.key(), lease.key());
    db.complete_effect(&publication, Published).await.unwrap();
    db.pool.close().await;
    let db = open();
    db.dispatch_pending().await.unwrap();
    assert!(
        matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="ReservedAndSubmitted")
    );
    assert!(!db.dispatch_pending().await.unwrap());
    let Admission::Accepted(expired) = db.admit_workflow("fulfill", "C", args("C")).await.unwrap()
    else {
        panic!()
    };
    db.dispatch_pending().await.unwrap();
    sqlx::query(
        "UPDATE cohesive.effect_outbox SET expires_at=now() WHERE instance=$1 AND ordinal=0",
    )
    .bind(&expired)
    .execute(&db.pool)
    .await
    .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(
        db.workflow_status(&expired).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableWaits and disposable PostgreSQL"]
async fn live_serial_waits() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    for fault in [
        "deadline",
        "guard",
        "retention",
        "duplicate",
        "priority",
        "cycle",
        "timeout",
    ] {
        let mut spec = original.clone();
        let clauses = &mut spec["program"]["workflows"][0][1]["continuations"][0][1]["awaitMatch"];
        match fault {
            "deadline" => clauses["clauses"].as_array_mut().unwrap().truncate(1),
            "guard" => {
                clauses["clauses"][0]["source"]["interaction"]["guard"]["fields"] = json!(["dueAt"])
            }
            "retention" => clauses["policy"]["retentionMs"] = json!(86_400_001),
            "duplicate" => clauses["policy"]["duplicate"] = json!("reject"),
            "priority" => clauses["clauses"][1]["priority"] = json!(0),
            "cycle" => clauses["clauses"][0]["next"]["target"] = json!("entry_next"),
            _ => {
                spec["program"]["workflows"][0][1]["continuations"][1][1] =
                    json!({"return":"Expired"})
            }
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    let args = |opens: i64, due: i64, eligible: bool| json!({"opensAt":opens,"dueAt":due,"eligible":eligible});
    for bad in [
        args(0, now, true),
        args(now + 1, now, true),
        args(now, now + 90_000_000, true),
    ] {
        assert!(db.admit_workflow("approve", "invalid", bad).await.is_err());
    }
    let Admission::Accepted(later) = db
        .admit_workflow("approve", "later", args(now + 60000, now + 120000, true))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(!db.dispatch_pending().await.unwrap());
    assert!(db.signal_registration(&later).await.unwrap().is_none());
    assert!(db.claim_effect(5000).await.unwrap().is_none());
    assert!(db.parked_keys("", 10).await.unwrap().is_empty());
    let Admission::Accepted(id) = db
        .admit_workflow("approve", "ready", args(now - 100, now + 60000, true))
        .await
        .unwrap()
    else {
        panic!()
    };
    db.dispatch_pending().await.unwrap();
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    let reg = db.signal_registration(&id).await.unwrap().unwrap();
    assert_eq!(reg.contract, "approval/confirmed");
    assert!(reg.enabled);
    let contract = ("approval/confirmed", 1);
    let key = &reg.registration;
    assert!(
        db.deliver_signal(&later, key, contract, "msg")
            .await
            .is_err()
    );
    assert!(
        db.deliver_signal(&id, "stale", contract, "msg")
            .await
            .is_err()
    );
    assert!(
        db.deliver_signal(&id, key, ("approval/confirmed", 2), "msg")
            .await
            .is_err()
    );
    let (a, b) = tokio::join!(
        db.deliver_signal(&id, key, contract, "first"),
        db.deliver_signal(&id, key, contract, "second")
    );
    assert_ne!(a.is_ok(), b.is_ok(), "{a:?} {b:?}");
    let winner = if a.is_ok() { "first" } else { "second" };
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(
        matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Approved")
    );
    db.deliver_signal(&id, key, contract, winner).await.unwrap();
    assert!(db.signal_registration(&id).await.unwrap().is_none());
    // Model a retry outside retention without sleeping through the window.
    sqlx::query("UPDATE cohesive.effect_outbox SET resolution=jsonb_set(resolution,'{delivered,at}',to_jsonb($2::bigint)) WHERE effect=$1")
        .bind(key).bind(now-61000).execute(&db.pool).await.unwrap();
    assert!(db.deliver_signal(&id, key, contract, winner).await.is_err());
    for (request, due, eligible) in [
        ("disabled", now + 60000, false),
        ("late", now - 1, true),
        ("disabled-expired", now - 1, false),
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow("approve", request, args(now - 100, due, eligible))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        assert!(db.dispatch_pending().await.unwrap());
        let reg = db.signal_registration(&id).await.unwrap().unwrap();
        assert_eq!(reg.enabled, eligible);
        assert!(
            db.deliver_signal(&id, &reg.registration, contract, "msg")
                .await
                .is_err()
        );
        if due < now {
            assert!(db.dispatch_pending().await.unwrap());
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
        }
    }
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires the DurableJoins deployment and isolated PostgreSQL"]
async fn live_durable_joins() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    for fault in [
        "width",
        "starts",
        "quorum",
        "identity",
        "detached",
        "cancelWrites",
        "failure",
    ] {
        let mut spec = original.clone();
        let programs = spec["program"]["workflows"].as_array_mut().unwrap();
        let name = if fault == "cancelWrites" {
            "checks/reserve"
        } else {
            "checks/quorum"
        };
        let fork =
            &mut programs.iter_mut().find(|w| w[0]["id"] == name).unwrap()[1]["entry"]["fork"];
        match fault {
            "width" => fork["limits"]["maximumParallelism"] = json!(9),
            "starts" => fork["limits"]["maximumStartsPerActivation"] = json!(1),
            "quorum" => fork["join"]["policy"]["mode"] = json!({"requiredCount":{"count":4}}),
            "identity" => fork["branches"][1]["id"] = json!("a"),
            "detached" => fork["join"]["policy"]["cancellation"] = json!("continueRemaining"),
            "cancelWrites" => fork["join"]["policy"]["cancellation"] = json!("cancelRemaining"),
            _ => fork["join"]["policy"]["failure"] = json!("failFast"),
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[{"sku":"A","available":5},{"sku":"B","available":3}],"reservations":[]}"#).await.unwrap();
    db.install_effects(
        br#"{"maxAttempts":2,"initialDelayMs":1,"maxDelayMs":5,"retryable":["timeout"]}"#,
    )
    .await
    .unwrap();
    let writes = |second| json!({"first":"A","second":second,"quantity":1});
    assert!(
        db.admit_workflow("reserveBoth", "collision", writes("A"))
            .await
            .err()
            .unwrap()
            .contains("conflict")
    );
    let checks = |first, second, third| json!({"first":first,"second":second,"third":third});
    // The first join gates a durable request. The next join is reachable
    // only from its acceptance continuation, even after a host restart.
    let Admission::Accepted(id) = db
        .admit_workflow("inspect", "approval", checks("A", "X", "B"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(!db.dispatch_pending().await.unwrap());
    let lease = db.claim_effect(30000).await.unwrap().unwrap();
    assert!(matches!(
        lease.effect(),
        crate::Effect::Request {
            contract: ("checks/inspect", 1),
            ..
        }
    ));
    db.complete_effect(&lease, crate::EffectResult::Accepted("ticket".into()))
        .await
        .unwrap();
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Ready").await;
    assert_eq!(
        history(&db, &id).await,
        json!([{"slot":0,"passed":true},{"slot":1,"passed":false},{"slot":2,"passed":true},{"slot":3,"passed":true}])
    );
    assert!(db.claim_effect(30000).await.unwrap().is_none());
    for (key, method, args, expected, slots) in [
        ("early", "quorum", checks("A", "B", "X"), "Ready", 2),
        ("last", "quorum", checks("A", "X", "B"), "Ready", 3),
        ("miss", "quorum", checks("A", "X", "Y"), "Unavailable", 3),
        ("drain", "anyStock", checks("A", "X", "Y"), "Ready", 3),
        ("none", "anyStock", checks("X", "X", "Y"), "Unavailable", 3),
        (
            "failed",
            "checkAll",
            checks("X", "A", "B"),
            "Unavailable",
            2,
        ),
        ("all", "checkAll", checks("A", "B", "B"), "Ready", 3),
    ] {
        let Admission::Accepted(id) = db.admit_workflow(method, key, args).await.unwrap() else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        result(&db, &id, expected).await;
        assert_eq!(
            history(&db, &id).await.as_array().unwrap().len(),
            slots,
            "{key}"
        );
    }
    let Admission::Accepted(id) = db
        .admit_workflow("quorum", "retry", checks("A", "X", "B"))
        .await
        .unwrap()
    else {
        panic!()
    };
    stop_after(&db, &id, 2).await;
    assert_eq!(
        history(&db, &id).await,
        json!([{"slot":0,"passed":true},{"slot":1,"passed":false}])
    );
    // A later read would now miss A. The accepted first round must survive.
    sqlx::query("UPDATE cohesive.entities SET key='hidden' WHERE key='A'")
        .execute(&db.pool)
        .await
        .unwrap();
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Ready").await;
    sqlx::query("UPDATE cohesive.entities SET key='A' WHERE key='hidden'")
        .execute(&db.pool)
        .await
        .unwrap();
    let Admission::Accepted(id) = db
        .admit_workflow("reserveBoth", "reserve", writes("B"))
        .await
        .unwrap()
    else {
        panic!()
    };
    // Hold the receipt table so the test can observe two independent
    // connections in flight, without inferring concurrency from elapsed time.
    let mut barrier = db.pool.begin().await.unwrap();
    sqlx::query("LOCK TABLE cohesive.receipts IN ACCESS EXCLUSIVE MODE")
        .execute(&mut *barrier)
        .await
        .unwrap();
    let observe = async {
        let count = "SELECT count(DISTINCT pid) FROM pg_locks WHERE relation='cohesive.receipts'::regclass AND NOT granted";
        tokio::time::timeout(std::time::Duration::from_secs(5), async {
            while sqlx::query_scalar::<_, i64>(count)
                .fetch_one(&mut *barrier)
                .await
                .unwrap()
                < 2
            {
                tokio::time::sleep(std::time::Duration::from_millis(5)).await;
            }
        })
        .await
        .expect("two concurrent branches");
        barrier.rollback().await.unwrap();
    };
    tokio::join!(observe, stop_after(&db, &id, 2));
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Ready").await;
    let rows: Vec<(String, Json)> =
        sqlx::query_as("SELECT key,body->'available' FROM cohesive.entities ORDER BY key")
            .fetch_all(&db.pool)
            .await
            .unwrap();
    assert_eq!(rows, vec![("A".into(), json!(4)), ("B".into(), json!(2))]);
    assert_eq!(
        history(&db, &id).await,
        json!([{"slot":0,"passed":true},{"slot":2,"passed":true},{"slot":1,"passed":true},{"slot":3,"passed":true}])
    );
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires the DurableRetries deployment and isolated PostgreSQL"]
async fn live_bounded_retries() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":1}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    let args = |first, last| json!({"sku":"A","quantity":1,"retryAt":first,"lastAt":last});
    for bad in [
        args(0, now),
        args(now, now - 1),
        args(now, now + 90_000_000),
    ] {
        assert!(db.admit_workflow("reserve", "invalid", bad).await.is_err());
    }
    // Success on the first try must not schedule a future activation.
    let Admission::Accepted(first) = db
        .admit_workflow("reserve", "first", args(now + 60000, now + 120000))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &first, "Reserved").await;
    assert_eq!(
        history(&db, &first).await,
        json!([{"slot":0,"passed":true},{"slot":1,"passed":true}])
    );

    // Due timers still require separate activations. Never spin inside one dispatch.
    let Admission::Accepted(miss) = db
        .admit_workflow("reserve", "miss", args(now - 1, now))
        .await
        .unwrap()
    else {
        panic!()
    };
    for count in 2..=4 {
        assert!(db.dispatch_pending().await.unwrap());
        assert_eq!(history(&db, &miss).await.as_array().unwrap().len(), count);
    }
    result(&db, &miss, "Exhausted").await;
    assert!(!db.dispatch_pending().await.unwrap());

    let Admission::Accepted(id) = db
        .admit_workflow("reserve", "resume", args(now - 1, now))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    db.pool.close().await;
    let db = open();
    // Restore inventory after the first rejection. Interrupt persistence
    // immediately after the second command commits, then replay its receipt.
    sqlx::query("UPDATE cohesive.entities SET body=jsonb_set(body,'{available}','3'),version=version+1 WHERE key='A'").execute(&db.pool).await.unwrap();
    stop_after(&db, &id, 2).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Reserved").await;
    assert_eq!(
        history(&db, &id).await,
        json!([{"slot":0,"passed":true},{"slot":1,"passed":false},{"slot":2,"passed":true}])
    );
    let remaining: Json =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities WHERE key='A'")
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(remaining, json!(2));

    // The first two polls miss. Only the last successful guard may enter
    // its continuation, even if the host restarts before the last timer.
    sqlx::query("UPDATE cohesive.entities SET key='hidden' WHERE key='A'")
        .execute(&db.pool)
        .await
        .unwrap();
    let Admission::Accepted(poll) = db
        .admit_workflow("poll", "poll", args(now - 1, now))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(db.dispatch_pending().await.unwrap());
    db.pool.close().await;
    let db = open();
    sqlx::query("UPDATE cohesive.entities SET key='A' WHERE key='hidden'")
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &poll, "Reserved").await;
    assert_eq!(
        history(&db, &poll).await,
        json!([
            {"slot":0,"passed":false},{"slot":2,"passed":false},
            {"slot":4,"passed":true},{"slot":5,"passed":true}
        ])
    );
    // A missing item with a future deadline parks instead of spinning.
    let mut input = args(now + 60000, now + 120000);
    input["sku"] = json!("absent");
    let Admission::Accepted(waiting) = db.admit_workflow("poll", "later", input).await.unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert_eq!(
        history(&db, &waiting).await,
        json!([{"slot":0,"passed":false}])
    );
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires the DurableIteration deployment and isolated PostgreSQL"]
async fn live_bounded_iteration() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[{"sku":"A","available":10},{"sku":"B","available":1}],"reservations":[]}"#)
        .await.unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    // A past deadline still creates a distinct activation on the second pass.
    let args = |sku, quantity| json!({"sku":sku,"quantity":quantity,"resumeAt":1});
    for (key, sku, quantity, expected, steps) in [
        ("negative", "A", -1, "Invalid", 0),
        ("zero", "missing", 0, "Reserved", 0),
        ("missing", "missing", 1, "Unknown", 1),
        ("early", "A", 1, "Reserved", 2),
        ("last", "A", 3, "Reserved", 6),
        ("limit", "A", 4, "Exhausted", 6),
        ("decline", "B", 3, "Insufficient", 4),
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow("reserveUnits", key, args(sku, quantity))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        if steps > 2 {
            assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 3);
            assert!(db.dispatch_pending().await.unwrap());
        }
        result(&db, &id, expected).await;
        let decisions = history(&db, &id).await;
        assert_eq!(decisions.as_array().unwrap().len(), steps, "{key}");
        if key == "decline" {
            assert_eq!(decisions[3]["passed"], false);
        }
        assert!(!db.dispatch_pending().await.unwrap());
    }
    let Admission::Accepted(id) = db
        .admit_workflow("reserveUnits", "recover", args("A", 3))
        .await
        .unwrap()
    else {
        panic!()
    };
    // Interrupt the next pass before its read is recorded.
    stop_after(&db, &id, 2).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 3);
    db.pool.close().await;
    let db = open();
    // Replay the timer, commit unit two, then fail its journal append.
    stop_after(&db, &id, 3).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Reserved").await;
    let expected: Vec<_> = (0..6)
        .map(|slot| json!({"slot":slot,"passed":true}))
        .collect();
    assert_eq!(history(&db, &id).await, json!(expected));
    // The exhausted run kept its three writes. Across restarts the last
    // run consumed exactly the remaining three units.
    let remaining: Vec<(String, Json)> =
        sqlx::query_as("SELECT key,body->'available' FROM cohesive.entities ORDER BY key")
            .fetch_all(&db.pool)
            .await
            .unwrap();
    assert_eq!(
        remaining,
        vec![("A".into(), json!(0)), ("B".into(), json!(0))]
    );
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableRecurrence and isolated PostgreSQL"]
async fn live_native_recurrence() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    for fault in [
        "zero",
        "large",
        "unchanged",
        "type",
        "guard",
        "contract",
        "edge",
        "back",
    ] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let head = &mut w["entry"]["repeatAcrossActivation"];
        match fault {
            "zero" => head["policy"]["maxOccurrences"] = json!(0),
            "large" => head["policy"]["maxOccurrences"] = json!(65),
            "unchanged" => head["policy"]["maxUnchanged"] = json!(2),
            "type" => head["policy"]["state"]["next"]["fields"] = json!(["sku"]),
            "guard" => head["policy"]["continueWhen"] = json!({"binding":"input","fields":["sku"]}),
            "contract" => head["policy"]["progressContract"]["revision"] = json!(2),
            "edge" => head["stalled"]["target"] = json!("entry_again"),
            _ => {
                w["continuations"][0][1]["perform"][1]["perform"][1]["repeatAcrossActivation"]["policy"]
                    ["maxOccurrences"] = json!(7)
            }
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":12}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let args = |enabled, after| json!({"sku":"A","enabled":enabled,"afterFirst":after});
    // Without state the initial guard runs before the body. The first
    // unchanged sample stalls immediately when the allowance is zero.
    for (key, enabled, expected) in [("skip", false, "Complete"), ("strict", true, "Stalled")] {
        let Admission::Accepted(id) = db
            .admit_workflow("watch", key, args(enabled, true))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        assert_eq!(history(&db, &id).await, json!([]));
        if enabled {
            assert!(db.dispatch_pending().await.unwrap());
            assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 1);
        }
        result(&db, &id, expected).await;
    }
    // The reference enters once to initialize state. Equal progress is
    // permitted through the threshold. Only the next equal sample stalls.
    for (key, method, enabled, after, passes, expected) in [
        ("initial", "bounded", false, true, 1, "Complete"),
        ("changed", "bounded", true, false, 2, "Complete"),
        ("limit", "bounded", true, true, 3, "Exhausted"),
        ("stall", "guarded", true, true, 3, "Stalled"),
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow(method, key, args(enabled, after))
            .await
            .unwrap()
        else {
            panic!()
        };
        for pass in 1..=passes {
            assert!(db.dispatch_pending().await.unwrap());
            assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 2 * pass);
        }
        result(&db, &id, expected).await;
        assert!(!db.dispatch_pending().await.unwrap());
    }
    let Admission::Accepted(id) = db
        .admit_workflow("bounded", "restart", args(true, true))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    db.pool.close().await;
    let db = open();
    let row: Json = sqlx::query_scalar(
        "SELECT resolution FROM cohesive.effect_outbox WHERE instance=$1 AND ordinal=0 AND done",
    )
    .bind(&id)
    .fetch_one(&db.pool)
    .await
    .unwrap();
    assert_eq!(
        row,
        json!({"repeats":1,"unchanged":0,"progress":true,"state":true})
    );
    let update = "UPDATE cohesive.effect_outbox SET resolution=$2 WHERE instance=$1 AND ordinal=0";
    sqlx::query(update)
        .bind(&id)
        .bind(json!({}))
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(
        db.dispatch_pending()
            .await
            .unwrap_err()
            .contains("divergent recurrence")
    );
    assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 2);
    sqlx::query(update)
        .bind(&id)
        .bind(row)
        .execute(&db.pool)
        .await
        .unwrap();
    // Interrupt after command two commits and before its observation lands.
    stop_after(&db, &id, 3).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Exhausted").await;
    assert_eq!(
        history(&db, &id).await,
        json!(
            (0..6)
                .map(|slot| json!({"slot":slot,"passed":true}))
                .collect::<Vec<_>>()
        )
    );
    let remaining: Json =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities WHERE key='A'")
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(remaining, json!(0));
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableResults and isolated PostgreSQL"]
async fn live_typed_results() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    // Neither a newly accepted receipt nor one carried from the last
    // activation may be reinterpreted as ordinary text.
    for name in ["ticket", "lastTicket"] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let mut policy = w["entry"]["repeatAcrossActivation"]["policy"].clone();
        policy["progress"] = json!({"binding":"input","fields":[],"computed":{"entity":[name]}});
        policy["progressContract"] = json!({"id":"scalar/text","revision":1});
        w["entry"]["repeatAcrossActivation"]["policy"] = policy.clone();
        let blocks = &mut w["continuations"];
        let decision = if blocks[0][1].get("performInto").is_some() {
            &mut blocks[3][1]
        } else {
            &mut blocks[1][1]["perform"][1]
        };
        decision["repeatAcrossActivation"]["policy"] = policy;
        assert!(load(&spec).is_err(), "exposed {name} as text");
    }
    for fault in [
        "field", "guard", "shadow", "unbound", "receipt", "budget", "path",
    ] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let blocks = &mut w["continuations"];
        if blocks[0][1].get("performInto").is_some() {
            match fault {
                "field" => blocks[0][1]["performInto"][1] = json!("unknown"),
                "guard" => {
                    blocks[2][1]["performInto"][1] = json!("outcome");
                    blocks[2][1]["performInto"][2]["output"]["schema"]["id"] = json!("scalar/text");
                }
                "shadow" => blocks[2][1]["performInto"][2]["output"]["name"] = json!("remaining"),
                "unbound" => blocks[0][1]["performInto"][2]["output"]["name"] = json!("renamed"),
                "receipt" => blocks[1][1]["request"]["settled"]["schema"]["revision"] = json!(2),
                "budget" => {
                    blocks[3][1]["repeatAcrossActivation"]["policy"]["maxOccurrences"] = json!(32);
                    w["entry"]["repeatAcrossActivation"]["policy"]["maxOccurrences"] = json!(32);
                }
                _ => blocks[2][1]["performInto"][2]["target"] = json!("entry_again"),
            }
        } else {
            // Exercise pinned deployments with inline capture decisions too.
            match fault {
                "field" => blocks[0][1]["perform"][0]["capture"][1] = json!("unknown"),
                "guard" => blocks[1][1]["perform"][0]["capture"][1] = json!("outcome"),
                "shadow" => blocks[1][1]["perform"][0]["capture"][0] = json!("remaining"),
                "unbound" => blocks[0][1]["perform"][0]["capture"][0] = json!("renamed"),
                "receipt" => {
                    blocks[0][1]["perform"][1]["request"]["settled"]["schema"]["revision"] =
                        json!(2)
                }
                "budget" => {
                    blocks[1][1]["perform"][1]["repeatAcrossActivation"]["policy"]["maxOccurrences"] =
                        json!(32);
                    w["entry"]["repeatAcrossActivation"]["policy"]["maxOccurrences"] = json!(32);
                }
                _ => blocks[1][1]["perform"].as_array_mut().unwrap().swap(1, 2),
            }
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":3}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let args = |sku| json!({"sku":sku,"priorTicket":"initial"});
    let Admission::Accepted(missing) = db
        .admit_workflow("inspectStock", "none", args("B"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &missing, "Missing").await;
    assert!(db.claim_effect(30000).await.unwrap().is_none());

    let Admission::Accepted(id) = db
        .admit_workflow("inspectStock", "check", args("A"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let first = db.claim_effect(30000).await.unwrap().unwrap();
    assert_eq!(
        history(&db, &id).await,
        json!([{"slot":0,"passed":true,"value":3}])
    );
    // The stock changes while the external inspector has the request.
    sqlx::query("UPDATE cohesive.entities SET body=jsonb_set(body,'{available}','1'),version=version+1 WHERE key='A'").execute(&db.pool).await.unwrap();
    db.complete_effect(&first, crate::EffectResult::Accepted("ticket-1".into()))
        .await
        .unwrap();
    db.pool.close().await;
    let db = open();
    // Interrupt the command after committing its last unit. A fresh invocation
    // would decline, whereas the recorded receipt proves it succeeded.
    stop_after(&db, &id, 1).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    let checkpoint: Json = sqlx::query_scalar(
        "SELECT resolution FROM cohesive.effect_outbox WHERE instance=$1 AND ordinal=0 AND step=1",
    )
    .bind(&id)
    .fetch_one(&db.pool)
    .await
    .unwrap();
    assert_eq!(
        checkpoint,
        json!({"repeats":1,"unchanged":0,"progress":3,"state":"ticket-1"})
    );
    assert!(db.dispatch_pending().await.unwrap());
    // Drain transition emissions before the second inspection.
    let second = loop {
        let lease = db.claim_effect(30000).await.unwrap().unwrap();
        if matches!(lease.effect(), crate::Effect::Request { .. }) {
            break lease;
        }
        db.complete_effect(&lease, crate::EffectResult::Published)
            .await
            .unwrap();
    };
    assert_ne!(first.key(), second.key());
    db.complete_effect(&second, crate::EffectResult::Accepted("ticket-2".into()))
        .await
        .unwrap();
    let corrupt = "UPDATE cohesive.invocations SET history=jsonb_set(history,'{0,value}',$2) WHERE instance=$1";
    sqlx::query(corrupt)
        .bind(&id)
        .bind(json!("3"))
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(db.dispatch_pending().await.unwrap_err().contains("Integer"));
    sqlx::query(corrupt)
        .bind(&id)
        .bind(json!(3))
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Complete").await;
    assert_eq!(
        history(&db, &id).await,
        json!([
            {"slot":0,"passed":true,"value":3},{"slot":1,"passed":true,"value":true},
            {"slot":2,"passed":true,"value":0},{"slot":3,"passed":true,"value":false}
        ])
    );
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableBindings and isolated PostgreSQL"]
async fn live_continuation_bindings() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&original).unwrap();
    for fault in [
        "missing", "revision", "type", "reserved", "unknown", "nested", "cycle", "operand",
    ] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let edge = &mut w["entry"]["performInto"][2];
        match fault {
            "missing" => edge["output"] = Json::Null,
            "revision" => edge["output"]["schema"]["revision"] = json!(2),
            "type" => edge["output"]["schema"]["id"] = json!("scalar/text"),
            "reserved" => edge["output"]["name"] = json!("input"),
            "unknown" => edge["output"]["name"] = json!("renamed"),
            "cycle" => edge["target"] = json!("entry_next_next"),
            "nested" => {
                w["continuations"][1][1]["perform"][0]["invokeTransition"][2]["quantity"]["bound"]
                    ["fields"] = json!(["nested"])
            }
            _ => {
                // A legitimate text projection still cannot supply an integer argument.
                edge["output"]["schema"]["id"] = json!("scalar/text");
                w["entry"]["performInto"][1] = json!("sku");
            }
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }

    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":3},{"sku":"C","available":0}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let args = |sku| json!({"sku":sku,"dueAt":1});
    let Admission::Accepted(missing) = db
        .admit_workflow("reserveStock", "missing", args("B"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &missing, "Missing").await;
    // A present zero is forwarded. The business rule declines this command.
    let Admission::Accepted(zero) = db
        .admit_workflow("reserveStock", "zero", args("C"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &zero, "Declined").await;
    // The integer representation is valid, but the command only accepts i32.
    // A permanent refinement error must not leave the queue retrying forever.
    let Admission::Accepted(bad) = db
        .admit_workflow("reserveStock", "range", args("A"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    sqlx::query("UPDATE cohesive.invocations SET history=jsonb_set(history,'{0,value}','2147483648') WHERE instance=$1")
        .bind(&bad).execute(&db.pool).await.unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(
        db.workflow_status(&bad).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert!(!db.dispatch_pending().await.unwrap());

    let Admission::Accepted(id) = db
        .admit_workflow("reserveStock", "record", args("A"))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert_eq!(
        history(&db, &id).await,
        json!([{"slot":0,"passed":true,"value":3}])
    );
    sqlx::query("UPDATE cohesive.entities SET body=jsonb_set(body,'{available}','5'),version=version+1 WHERE key='A'").execute(&db.pool).await.unwrap();
    db.pool.close().await;
    let db = open();
    // Lose the command observation after its commit, then replay its receipt.
    stop_after(&db, &id, 1).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Complete").await;
    let remaining: Json =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities WHERE key='A'")
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(remaining, json!(2));
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableStructured and isolated PostgreSQL"]
async fn live_structured_results() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&original).unwrap();
    for fault in [
        "revision", "field", "source", "type", "guard", "private", "object", "future",
    ] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let guard = &mut w["continuations"][1][1]["boundChoice"];
        let step = &mut guard[1]["performInto"];
        let future = step[2]["output"]["name"].clone();
        let expr = &mut step[0]["invokeTransition"][2]["quantity"]["computed"];
        match fault {
            "revision" => w["entry"]["performInto"][2]["output"]["schema"]["revision"] = json!(2),
            "field" => expr["sub"][0]["entity"][1] = json!("private"),
            "source" => expr["sub"][0]["entity"][0] = json!("unknown"),
            "type" => expr["sub"][0]["entity"][1] = json!("sku"),
            "guard" => guard[0] = json!({"lit":0}),
            "private" => {
                w["continuations"][3][1]["boundChoice"][0]["both"][0]["entity"][1] = json!("state")
            }
            "object" => *expr = json!({"entity":["entry_result"]}),
            _ => guard[0] = json!({"entity":[future,"applied"]}),
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":5}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let args = |sku: &str, keep: i64| json!({"sku":sku,"keep":keep,"dueAt":1,"verifyAt":2});
    for (key, sku, keep, passes, expected) in [
        ("absent", "B", 1, 1, "Missing"),
        ("guard", "A", 6, 2, "Declined"),
        ("rejected", "A", 5, 3, "Declined"),
        ("overflow", "A", i64::MIN, 2, "Failed"),
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow("reserveStock", key, args(sku, keep))
            .await
            .unwrap()
        else {
            panic!()
        };
        for _ in 0..passes {
            assert!(db.dispatch_pending().await.unwrap());
        }
        if expected == "Failed" {
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
        } else {
            result(&db, &id, expected).await;
        }
        if key == "rejected" {
            assert_eq!(
                history(&db, &id).await[1]["value"],
                json!({"applied":false,"outcome":"Insufficient"})
            );
        } else {
            assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 1);
        }
    }
    let Admission::Accepted(id) = db
        .admit_workflow("reserveStock", "success", args("A", 2))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let saved = history(&db, &id).await;
    assert_eq!(
        saved,
        json!([{"slot":0,"passed":true,"value":{"sku":"A","available":5}}])
    );
    sqlx::query("UPDATE cohesive.entities SET body=jsonb_set(body,'{available}','8'),version=version+1 WHERE key='A'").execute(&db.pool).await.unwrap();
    db.pool.close().await;
    let db = open();
    // Even an unused extra field or a bad primitive must fail before a write.
    let update = "UPDATE cohesive.invocations SET history=$2 WHERE instance=$1";
    for value in [
        json!({"sku":"A","available":5,"other":0}),
        json!({"sku":"A","available":"5"}),
        json!({"sku":"A"}),
    ] {
        let mut corrupt = saved.clone();
        corrupt[0]["value"] = value;
        sqlx::query(update)
            .bind(&id)
            .bind(corrupt)
            .execute(&db.pool)
            .await
            .unwrap();
        assert!(db.dispatch_pending().await.is_err());
    }
    sqlx::query(update)
        .bind(&id)
        .bind(saved)
        .execute(&db.pool)
        .await
        .unwrap();
    stop_after(&db, &id, 1).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    assert_eq!(
        history(&db, &id).await[1],
        json!({"slot":1,"passed":true,"value":{"applied":true,"outcome":"Reserved"}})
    );
    let decisions = history(&db, &id).await;
    let mut invalid_decision = decisions.clone();
    invalid_decision[1]["value"]["outcome"] = json!("Invented");
    sqlx::query(update)
        .bind(&id)
        .bind(invalid_decision)
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(
        db.dispatch_pending()
            .await
            .unwrap_err()
            .contains("undeclared recorded transition outcome")
    );
    sqlx::query(update)
        .bind(&id)
        .bind(decisions)
        .execute(&db.pool)
        .await
        .unwrap();
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Complete").await;
    let remaining: Json =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities WHERE key='A'")
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(remaining, json!(5));
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurablePolicy and isolated PostgreSQL"]
async fn live_policy_expressions() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&original).unwrap();
    // Change both occurrences so policy equality cannot mask a typing error.
    for fault in [
        "guard",
        "initial",
        "next",
        "progress",
        "unbound",
        "ambiguous",
        "revision",
    ] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let mut policy = w["entry"]["repeatAcrossActivation"]["policy"].clone();
        match fault {
            "guard" => policy["continueWhen"]["computed"] = json!({"lit":1}),
            "initial" => policy["state"]["initial"]["computed"] = json!({"entity":["remaining"]}),
            "next" => policy["state"]["next"]["computed"] = json!({"lit":"bad"}),
            "progress" => policy["progress"]["computed"] = json!({"lit":false}),
            "unbound" => policy["progress"]["computed"] = json!({"entity":["missing"]}),
            "ambiguous" => policy["continueWhen"]["fields"] = json!(["ceiling"]),
            _ => policy["state"]["output"]["schema"]["revision"] = json!(2),
        }
        w["entry"]["repeatAcrossActivation"]["policy"] = policy.clone();
        w["continuations"][1][1]["boundChoice"][1]["perform"][1]["repeatAcrossActivation"]["policy"] =
            policy;
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":20}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let args = |offset: i64, ceiling: i64| json!({"sku":"A","offset":offset,"ceiling":ceiling});
    let Admission::Accepted(bad) = db
        .admit_workflow("reserveStock", "overflow", args(i64::MAX, 3))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(
        db.workflow_status(&bad).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert_eq!(history(&db, &bad).await, json!([]));
    let Admission::Accepted(id) = db
        .admit_workflow("reserveStock", "recover", args(0, 3))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let checkpoint = "SELECT resolution FROM cohesive.effect_outbox WHERE instance=$1 AND ordinal=0 ORDER BY step";
    let first: Json = sqlx::query_scalar(checkpoint)
        .bind(&id)
        .fetch_one(&db.pool)
        .await
        .unwrap();
    assert_eq!(
        first,
        json!({"repeats":1,"unchanged":0,"progress":19,"state":2})
    );
    // Lose the second task decision after committing two units.
    stop_after(&db, &id, 3).await;
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    let checkpoints: Vec<Json> = sqlx::query_scalar(checkpoint)
        .bind(&id)
        .fetch_all(&db.pool)
        .await
        .unwrap();
    assert_eq!(
        checkpoints,
        vec![
            first,
            json!({"repeats":2,"unchanged":0,"progress":17,"state":3})
        ]
    );
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "Complete").await;
    let remaining: Json =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities WHERE key='A'")
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(remaining, json!(14));
    let Admission::Accepted(limit) = db
        .admit_workflow("reserveStock", "limit", args(0, 9))
        .await
        .unwrap()
    else {
        panic!()
    };
    for _ in 0..3 {
        assert!(db.dispatch_pending().await.unwrap());
    }
    result(&db, &limit, "Exhausted").await;
    assert!(!db.dispatch_pending().await.unwrap());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableReply and isolated PostgreSQL"]
async fn live_structured_reply() {
    use super::saga_tests::{result, stop_after};
    use crate::EffectResult::{Accepted, Refused, Replied};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    // The first revision required only one row. Revision two also
    // checks the SKU and quoted quantity before reserving.
    let legacy = match original["program"]["workflows"][0][0]["revision"].as_u64() {
        Some(1) => true,
        Some(2) => false,
        _ => panic!("unexpected quote workflow revision"),
    };
    for fault in [
        "revision", "shadow", "missing", "element", "kind", "refusal",
    ] {
        let mut spec = original.clone();
        let w = &mut spec["program"]["workflows"][0][1];
        let outcomes = &mut w["entry"]["request"]["outcomes"];
        match fault {
            "revision" => outcomes[0]["next"]["output"]["schema"]["revision"] = json!(2),
            "shadow" => outcomes[0]["next"]["output"]["name"] = json!("entry_receipt"),
            "missing" => {
                outcomes[0]
                    .as_object_mut()
                    .unwrap()
                    .remove("reply")
                    .unwrap();
            }
            "kind" => outcomes[0]["reply"][0][1]["object"][0][1] = json!("text"),
            "refusal" => outcomes[1]["reply"] = outcomes[0]["reply"].clone(),
            _ => {
                w["continuations"][0][1]["boundChoice"][0]["both"][1]["both"][0]["eq"][0]["entity"] =
                    json!(["entry_result", "lines", "units"])
            }
        }
        assert!(load(&spec).is_err(), "admitted {fault}");
    }
    assert!(
        crate::effect_types(&bytes, "rust")
            .unwrap()
            .contains("pub field_lines: Vec<Reply")
    );
    assert!(
        crate::effect_types(&bytes, "typescript")
            .unwrap()
            .contains("ReadonlyArray<")
    );
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let mut db = open();
    db.initialize_json(
        br#"{"orders":[],"inventory":[{"sku":"A","available":5}],"reservations":[]}"#,
    )
    .await
    .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    // Service revision three adds a filtered multi-line check. Replay the
    // accepted reply from a new pool before evaluating the pipeline.
    if original["program"]["application"]["revision"] == 3 {
        for (key, units, quantity, expected) in [
            ("positive", vec![2, -1, 0, 2], 4, "Complete"),
            ("unfiltered", vec![2, -1, 0, 2], 3, "Declined"),
            ("excluded", vec![0, -2], 2, "Declined"),
        ] {
            let Admission::Accepted(id) = db
                .admit_workflow("validateQuote", key, json!({"sku":"A"}))
                .await
                .unwrap()
            else {
                panic!()
            };
            assert!(db.dispatch_pending().await.unwrap());
            let lease = db.claim_effect(30000).await.unwrap().unwrap();
            let lines: Vec<_> = units
                .into_iter()
                .map(|n| json!({"sku":"A","units":n}))
                .collect();
            db.complete_effect(
                &lease,
                Replied {
                    receipt: key.into(),
                    value: json!({"quote":{"approved":true,"quantity":quantity},"lines":lines}),
                },
            )
            .await
            .unwrap();
            db.pool.close().await;
            db = open();
            assert!(db.dispatch_pending().await.unwrap());
            result(&db, &id, expected).await;
        }
    }
    let line = json!({"sku":"A","units":3});
    let reply = |lines: Json| Replied {
        receipt: "ticket".into(),
        value: json!({"quote":{"approved":true,"quantity":3},"lines":lines}),
    };
    for (key, answer, expected) in [
        ("empty", reply(json!([])), "Declined"),
        ("refused", Refused, "Refused"),
        ("many", reply(json!([line, line])), "Declined"),
        (
            "wrongSku",
            reply(json!([{"sku":"B","units":3}])),
            "Declined",
        ),
        (
            "wrongTotal",
            reply(json!([{"sku":"A","units":2}])),
            "Declined",
        ),
        ("zero", reply(json!([{"sku":"A","units":0}])), "Declined"),
        ("ok", reply(json!([line])), "Complete"),
    ] {
        if legacy && matches!(key, "wrongSku" | "wrongTotal" | "zero") {
            continue;
        }
        let Admission::Accepted(id) = db
            .admit_workflow("reserveQuote", key, json!({"sku":"A"}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let lease = db.claim_effect(30000).await.unwrap().unwrap();
        if key == "ok" {
            for invalid in [
                Accepted("ticket".into()),
                reply(json!([{"sku":"A","units":"3"}])),
                reply(json!([{"sku":"A","units":3,"extra":false}])),
                reply(json!(vec![line.clone(); 65])),
                reply(json!([{"sku":"a".repeat(65536),"units":3}])),
                Replied {
                    receipt: "ticket".into(),
                    value: json!({"quote":{"approved":true},"lines":[]}),
                },
            ] {
                assert!(db.complete_effect(&lease, invalid).await.is_err());
            }
        }
        db.complete_effect(&lease, answer.clone()).await.unwrap();
        db.complete_effect(&lease, answer).await.unwrap();
        db.pool.close().await;
        db = open();
        if key == "ok" {
            assert!(db.complete_effect(&lease, reply(json!([]))).await.is_err());
            // Replay validates each collection member before evaluating selectors.
            let change = "UPDATE cohesive.effect_outbox SET resolution=jsonb_set(resolution,'{replied,value,lines,0,units}',$2) WHERE effect=$1";
            sqlx::query(change)
                .bind(lease.key())
                .bind(json!("3"))
                .execute(&db.pool)
                .await
                .unwrap();
            assert!(db.dispatch_pending().await.unwrap_err().contains("units"));
            sqlx::query(change)
                .bind(lease.key())
                .bind(json!(3))
                .execute(&db.pool)
                .await
                .unwrap();
            stop_after(&db, &id, 1).await;
            db.pool.close().await;
            db = open();
        }
        assert!(db.dispatch_pending().await.unwrap());
        if key == "refused" {
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
        } else {
            result(&db, &id, expected).await;
        }
    }
    let remaining: Json =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities WHERE key='A'")
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(remaining, json!(2));
}

#[tokio::test]
#[ignore = "requires DurablePartitions and isolated PostgreSQL"]
async fn live_captured_partitions() {
    use super::saga_tests::{history, result, stop_after};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&original).unwrap();
    let mut reversed = original.clone();
    reversed["program"]["workflows"]
        .as_array_mut()
        .unwrap()
        .reverse();
    load(&reversed).unwrap();
    let mut independent = original.clone();
    let workflows = &mut independent["program"]["workflows"];
    workflows[0][1]["durability"] = workflows[1][1]["durability"].clone();
    workflows[0][1]["recovery"] = workflows[1][1]["recovery"].clone();
    assert!(load(&independent).is_err());
    for (path, bad) in [
        ("/progress/fields", json!(["line", "units"])),
        ("/payload/fields", json!(["warehouse"])),
        ("/items/binding", json!("missing")),
        ("/child/returned", json!("Wrong")),
        ("/child/cancellation", json!("detach")),
        ("/limits/maximumItems", json!(65)),
        ("/limits/maximumParallelism", json!(9)),
        ("/limits/maximumStartsPerActivation", json!(9)),
        ("/limits/minimumParallelism", json!(2)),
        ("/capacity", Json::Null),
        ("/limits/maximumStartsPerActivation", json!(0)),
        ("/limits/capacityDomains", json!([["east", 1], ["east", 2]])),
    ] {
        let mut spec = original.clone();
        let work = &mut spec["program"]["workflows"][1][1]["continuations"][0][1]["forEachPartition"]
            ["work"];
        *work.pointer_mut(path).unwrap() = bad;
        assert!(load(&spec).is_err(), "admitted {path}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let mut db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[{"sku":"A","available":5},{"sku":"B","available":5},{"sku":"C","available":5}],"reservations":[]}"#).await.unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let line = |id: &str, warehouse: &str, sku: &str, units: i64| json!({"id":id,"warehouse":warehouse,"line":{"sku":sku,"units":units}});
    let a = line("a", "east", "A", 1);
    let b = line("b", "east", "B", 1);
    let c = line("c", "west", "C", 1);
    let rejected = line("a", "east", "A", 100);
    for (key, lines) in [
        ("empty", json!([])),
        ("duplicate", json!([a, a])),
        ("blank", json!([a, line(" ", "west", "B", 1)])),
        ("unknown", json!([a, line("b", "other", "B", 1)])),
        (
            "large",
            json!(
                (0..9)
                    .map(|i| line(&i.to_string(), "east", "A", 1))
                    .collect::<Vec<_>>()
            ),
        ),
        ("fast", json!([b, rejected, c])),
        ("all", json!([b, rejected, c])),
        ("recover", json!([c, b, a])),
        ("conflict", json!([line("b", "west", "A", 1), a])),
    ] {
        // The stock command publishes events on the same outbox.
        while let Some(event) = db.claim_effect(30000).await.unwrap() {
            db.complete_effect(&event, crate::EffectResult::Published)
                .await
                .unwrap();
        }
        let endpoint = if key == "fast" {
            "reserveFast"
        } else {
            "reserveQuote"
        };
        let Admission::Accepted(id) = db
            .admit_workflow(endpoint, key, json!({"sku":"A"}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let lease = db.claim_effect(30000).await.unwrap().unwrap();
        db.complete_effect(
            &lease,
            crate::EffectResult::Replied {
                receipt: key.into(),
                value: json!({"lines":lines}),
            },
        )
        .await
        .unwrap();
        assert!(db.dispatch_pending().await.unwrap());
        let first = history(&db, &id).await;
        match key {
            "empty" => {
                result(&db, &id, "Complete").await;
                assert_eq!(first, json!([]));
            }
            "conflict" => {
                assert_eq!(first, json!([{"slot":0,"passed":true}]));
                assert!(db.dispatch_pending().await.unwrap());
                result(&db, &id, "Complete").await;
                assert_eq!(history(&db, &id).await[1], json!({"slot":1,"passed":true}));
            }
            "all" | "fast" | "recover" => {
                // b shares a domain with a. c starts first despite source order.
                assert_eq!(
                    first,
                    json!([{"slot":0,"passed":key=="recover"},{"slot":2,"passed":true}])
                );
                if key == "fast" {
                    result(&db, &id, "Declined").await;
                    continue;
                }
                if key == "recover" {
                    // Corrupt a recorded slot before resuming. The scheduler
                    // must reject it without issuing the next command.
                    sqlx::query("UPDATE cohesive.invocations SET history=jsonb_set(history,'{1,slot}','1') WHERE instance=$1")
                        .bind(&id).execute(&db.pool).await.unwrap();
                    assert!(
                        db.dispatch_pending()
                            .await
                            .unwrap_err()
                            .contains("diverged")
                    );
                    sqlx::query("UPDATE cohesive.invocations SET history=$2 WHERE instance=$1")
                        .bind(&id)
                        .bind(&first)
                        .execute(&db.pool)
                        .await
                        .unwrap();
                    stop_after(&db, &id, 2).await;
                }
                db.pool.close().await;
                db = open();
                assert!(db.dispatch_pending().await.unwrap());
                result(
                    &db,
                    &id,
                    if key == "recover" {
                        "Complete"
                    } else {
                        "Declined"
                    },
                )
                .await;
                assert_eq!(history(&db, &id).await[2], json!({"slot":1,"passed":true}));
            }
            _ => {
                assert!(matches!(
                    db.workflow_status(&id).await.unwrap(),
                    Some(WorkflowStatus::Failed)
                ));
                assert_eq!(first, json!([]));
            }
        }
    }
    let stock: Vec<Json> =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities ORDER BY key")
            .fetch_all(&db.pool)
            .await
            .unwrap();
    assert_eq!(stock, vec![json!(2), json!(3), json!(2)]);
}

#[tokio::test]
#[ignore = "requires DurablePartitions and isolated PostgreSQL"]
async fn live_owned_partitions() {
    use super::saga_tests::{history, result};
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let mut db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[{"sku":"A","available":5},{"sku":"B","available":5},{"sku":"C","available":5}],"reservations":[]}"#).await.unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    let contract = ("partitions/confirmed", 1);
    for key in ["invalid", "timeout", "fast", "all", "ok"] {
        while let Some(event) = db.claim_effect(30000).await.unwrap() {
            db.complete_effect(&event, crate::EffectResult::Published)
                .await
                .unwrap();
        }
        let endpoint = if matches!(key, "fast" | "timeout") {
            "reviewFast"
        } else {
            "reviewAll"
        };
        let Admission::Accepted(id) = db
            .admit_workflow(endpoint, key, json!({"sku":"A"}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let lease = db.claim_effect(30000).await.unwrap().unwrap();
        let lines = ["C", "A", "B"].map(|sku| {
            let due = if key == "timeout" && sku == "A" {
                now - 1
            } else if key == "invalid" && sku == "C" {
                now + 90_000_000
            } else {
                now + 120_000
            };
            let units = if sku == "A" && key != "ok" { 100 } else { 1 };
            json!({"id":sku,"line":{"sku":sku,"units":units,"dueAt":due}})
        });
        db.complete_effect(
            &lease,
            crate::EffectResult::Replied {
                receipt: key.into(),
                value: json!({"lines":lines}),
            },
        )
        .await
        .unwrap();
        assert!(db.dispatch_pending().await.unwrap());
        let jobs = db.partition_children(&id).await.unwrap();
        if key == "invalid" {
            assert!(jobs.is_empty());
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
            continue;
        }
        assert_eq!(
            jobs.iter().map(|j| j.0.as_str()).collect::<Vec<_>>(),
            ["A", "B"]
        );
        if key == "timeout" {
            assert!(db.dispatch_pending().await.unwrap());
            assert!(db.partition_children(&id).await.unwrap().is_empty());
            assert!(db.dispatch_pending().await.unwrap());
            result(&db, &id, "Declined").await;
            continue;
        }
        assert!(!db.dispatch_pending().await.unwrap());
        let a = &jobs[0].1;
        let b = &jobs[1].1;
        let first = db.signal_registration(a).await.unwrap().unwrap();
        let second = db.signal_registration(b).await.unwrap().unwrap();
        assert!(
            db.deliver_signal(a, &second.registration, contract, "wrong")
                .await
                .is_err()
        );
        db.pool.close().await;
        db = open();
        assert_eq!(db.partition_children(&id).await.unwrap(), jobs);
        db.deliver_signal(a, &first.registration, contract, "first")
            .await
            .unwrap();
        // Interrupt after the child command, first before its exit and then
        // before the parent's fail-fast closure. Neither can rerun the write.
        if key == "ok" || key == "fast" {
            let guard = if key == "ok" {
                "ALTER TABLE cohesive.invocations ADD CONSTRAINT interrupted CHECK (request_id<>'' OR outcome IS NULL) NOT VALID"
            } else {
                "ALTER TABLE cohesive.invocations ADD CONSTRAINT interrupted CHECK (request_id='' OR jsonb_array_length(history)=0) NOT VALID"
            };
            sqlx::query(guard).execute(&db.pool).await.unwrap();
            assert!(db.dispatch_pending().await.unwrap_err().contains("23514"));
            assert_eq!(history(&db, a).await.as_array().unwrap().len(), 1);
            assert_eq!(history(&db, &id).await, json!([]));
            sqlx::query("ALTER TABLE cohesive.invocations DROP CONSTRAINT interrupted")
                .execute(&db.pool)
                .await
                .unwrap();
            db.pool.close().await;
            db = open();
        }
        assert!(db.dispatch_pending().await.unwrap());
        if key == "fast" {
            assert!(db.partition_children(&id).await.unwrap().is_empty());
            assert!(
                db.deliver_signal(b, &second.registration, contract, "late")
                    .await
                    .is_err()
            );
            let cancelled: i64 = sqlx::query_scalar(
                "SELECT count(*) FROM cohesive.partition_children WHERE owner=$1 AND cancelled",
            )
            .bind(&id)
            .fetch_one(&db.pool)
            .await
            .unwrap();
            assert_eq!(cancelled, 1);
        } else {
            assert_eq!(history(&db, &id).await, json!([]));
            assert!(!db.dispatch_pending().await.unwrap());
            db.pool.close().await;
            db = open();
            db.deliver_signal(b, &second.registration, contract, "second")
                .await
                .unwrap();
            assert!(db.dispatch_pending().await.unwrap());
            assert_eq!(history(&db, &id).await.as_array().unwrap().len(), 2);
            assert!(db.dispatch_pending().await.unwrap());
            let rest = db.partition_children(&id).await.unwrap();
            assert_eq!(rest.len(), 1);
            assert_eq!(rest[0].0, "C");
            let c = &rest[0].1;
            let last = db.signal_registration(c).await.unwrap().unwrap();
            db.deliver_signal(c, &last.registration, contract, "third")
                .await
                .unwrap();
            assert!(db.dispatch_pending().await.unwrap());
        }
        assert!(db.dispatch_pending().await.unwrap());
        result(&db, &id, if key == "ok" { "Complete" } else { "Declined" }).await;
        assert!(!db.dispatch_pending().await.unwrap());
    }
    let stock: Vec<Json> =
        sqlx::query_scalar("SELECT body->'available' FROM cohesive.entities ORDER BY key")
            .fetch_all(&db.pool)
            .await
            .unwrap();
    assert_eq!(stock, vec![json!(4), json!(3), json!(3)]);
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurablePartitions and isolated PostgreSQL"]
async fn live_parent_cancellation() {
    use crate::{
        Effect,
        EffectResult::{Refused, Replied},
    };
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&original).unwrap();
    for budget in [0, 86400001] {
        let mut spec = original.clone();
        spec["program"]["workflows"][3][1]["finalizerTimeoutMs"] = json!(budget);
        assert!(load(&spec).is_err());
    }
    let mut missing = original.clone();
    missing["program"]["workflows"][3][1]
        .as_object_mut()
        .unwrap()
        .remove("finalizerTimeoutMs");
    assert!(load(&missing).is_err());
    for lang in ["rust", "typescript"] {
        let api = crate::effect_types(&bytes, lang).unwrap();
        assert!(
            api.contains("attemptId")
                && api.contains("processInstanceId")
                && api.contains("reasonCode")
        );
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let mut db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[{"sku":"A","available":5},{"sku":"B","available":5}],"reservations":[]}"#).await.unwrap();
    db.install_effects(br#"{"maxAttempts":2,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let due = super::waits::now_ms(&mut tx).await.unwrap() + 120000;
    tx.rollback().await.unwrap();
    for key in ["plain", "wrong", "refuse", "expire", "children", "early"] {
        let endpoint = if key == "plain" {
            "reviewFast"
        } else {
            "reviewAll"
        };
        let Admission::Accepted(id) = db
            .admit_workflow(endpoint, key, json!({"sku":"A"}))
            .await
            .unwrap()
        else {
            panic!()
        };
        let mut late = None;
        let mut old = None;
        if key != "early" {
            assert!(db.dispatch_pending().await.unwrap());
            let lease = db.claim_effect(30000).await.unwrap().unwrap();
            if key == "children" {
                let lines = ["A", "B"]
                    .map(|sku| json!({"id":sku,"line":{"sku":sku,"units":1,"dueAt":due}}));
                db.complete_effect(
                    &lease,
                    Replied {
                        receipt: "ticket".into(),
                        value: json!({"lines":lines}),
                    },
                )
                .await
                .unwrap();
                assert!(db.dispatch_pending().await.unwrap());
                let children = db.partition_children(&id).await.unwrap();
                assert_eq!(children.len(), 2);
                let child = children[0].1.clone();
                assert!(
                    db.cancel_workflow(&child, "stop", "withdrawn")
                        .await
                        .is_err()
                );
                let reg = db.signal_registration(&child).await.unwrap().unwrap();
                late = Some((child, reg));
            } else {
                old = Some(lease);
            }
        }
        assert!(db.cancel_workflow(&id, "", "withdrawn").await.is_err());
        db.cancel_workflow(&id, "stop", "withdrawn").await.unwrap();
        db.cancel_workflow(&id, "stop", "withdrawn").await.unwrap();
        assert!(db.cancel_workflow(&id, "other", "withdrawn").await.is_err());
        assert!(db.cancel_workflow(&id, "stop", "changed").await.is_err());
        assert!(matches!(
            db.workflow_status(&id).await.unwrap(),
            Some(WorkflowStatus::Cancelling)
        ));
        db.pool.close().await;
        db = open();
        if key == "children" {
            // Force a crash between closing the children and publishing
            // cleanup. Both changes must roll back as a unit.
            sqlx::query("ALTER TABLE cohesive.effect_outbox ADD CONSTRAINT interrupt_cleanup CHECK(step<>-1) NOT VALID")
                .execute(&db.pool).await.unwrap();
            assert!(db.dispatch_pending().await.unwrap_err().contains("23514"));
            assert_eq!(db.partition_children(&id).await.unwrap().len(), 2);
            sqlx::query("ALTER TABLE cohesive.effect_outbox DROP CONSTRAINT interrupt_cleanup")
                .execute(&db.pool)
                .await
                .unwrap();
        }
        assert!(db.dispatch_pending().await.unwrap());
        if let Some(lease) = old {
            assert!(db.complete_effect(&lease, Refused).await.is_err());
        }
        if let Some((child, reg)) = late {
            assert!(db.partition_children(&id).await.unwrap().is_empty());
            assert!(
                db.deliver_signal(
                    &child,
                    &reg.registration,
                    ("partitions/confirmed", 1),
                    "late"
                )
                .await
                .is_err()
            );
        }
        if key != "plain" {
            assert!(!db.dispatch_pending().await.unwrap());
            let mut lease = db.claim_effect(30000).await.unwrap().unwrap();
            let Effect::Request {
                contract,
                input,
                scope,
                receipt_schema,
            } = lease.effect()
            else {
                panic!()
            };
            assert_eq!(contract, ("partitions/cancel", 1));
            assert_eq!(scope, "cancellation");
            assert_eq!(receipt_schema, ("partitions/cleanup", 1));
            assert_eq!(input["input"], json!({"sku":"A"}));
            assert_eq!(
                input["cancellation"],
                json!({"attemptId":id,"processInstanceId":id,"commandId":"stop","reasonCode":"withdrawn"})
            );
            let reply = |attempt: &str| Replied {
                receipt: "ack".into(),
                value: json!({"attemptId":attempt}),
            };
            db.cancel_workflow(&id, "stop", "withdrawn").await.unwrap();
            if key == "children" {
                sqlx::query("UPDATE cohesive.effect_outbox SET ready_at=now(),leased_until=now() WHERE effect=$1").bind(lease.key()).execute(&db.pool).await.unwrap();
                let retry = db.claim_effect(30000).await.unwrap().unwrap();
                assert_eq!(retry.key(), lease.key());
                assert!(db.complete_effect(&lease, reply(&id)).await.is_err());
                lease = retry;
            }
            if key == "expire" {
                sqlx::query("UPDATE cohesive.effect_outbox SET expires_at=now() WHERE effect=$1")
                    .bind(lease.key())
                    .execute(&db.pool)
                    .await
                    .unwrap();
                assert!(db.complete_effect(&lease, reply(&id)).await.is_err());
            } else {
                let response = match key {
                    "wrong" => reply("different"),
                    "refuse" => Refused,
                    _ => reply(&id),
                };
                db.complete_effect(&lease, response).await.unwrap();
            }
            db.pool.close().await;
            db = open();
            assert!(db.dispatch_pending().await.unwrap());
        }
        let status = db.workflow_status(&id).await.unwrap().unwrap();
        if matches!(key, "refuse" | "wrong" | "expire") {
            assert!(matches!(status, WorkflowStatus::Failed));
        } else {
            assert!(matches!(status, WorkflowStatus::Cancelled));
        }
        db.cancel_workflow(&id, "stop", "withdrawn").await.unwrap();
        assert!(db.cancel_workflow(&id, "new", "withdrawn").await.is_err());
        assert!(!db.dispatch_pending().await.unwrap());
        assert!(db.claim_effect(1000).await.unwrap().is_none());
    }
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableMatch and disposable PostgreSQL"]
async fn live_await_match() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    for fault in ["timer", "identity", "guard", "shape", "policy", "limit"] {
        let mut spec = original.clone();
        let wait = &mut spec["program"]["workflows"][0][1]["entry"]["awaitMatch"];
        let c = &mut wait["clauses"];
        match fault {
            "timer" => c.as_array_mut().unwrap().truncate(2),
            "identity" => c[1]["id"] = json!("approve"),
            "guard" => c[0]["source"]["signal"]["guard"]["binding"] = json!("unbound"),
            "shape" => c[0]["source"]["signal"]["payload"][0][1] = json!("integer"),
            "limit" => *c = json!(vec![c[0].clone(); 17]),
            _ => wait["policy"]["retentionMs"] = json!(0),
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    let args = |due: i64, eligible: bool| json!({"opensAt":now-10,"dueAt":due,"eligible":eligible});
    for bad in [0, now + 90_000_000] {
        assert!(
            db.admit_workflow("approve", "invalid", args(bad, true))
                .await
                .is_err()
        );
    }
    let Admission::Accepted(id) = db
        .admit_workflow("approve", "race", args(now + 120_000, true))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let reg = db.await_registration(&id).await.unwrap().unwrap();
    assert!(db.signal_registration(&id).await.unwrap().is_none());
    let yes = ("approval/confirmed", 1);
    let no = ("approval/denied", 1);
    let payload = |approved: bool| json!({"valid":true,"approved":approved});
    for bad in [
        json!({"valid":false,"approved":true}),
        json!({"valid":true}),
        json!({"valid":true,"approved":0}),
    ] {
        assert!(
            db.deliver_interaction(&id, &reg, yes, "bad", bad)
                .await
                .is_err()
        );
    }
    assert!(
        db.deliver_interaction(&id, "wrong", yes, "a", payload(true))
            .await
            .is_err()
    );
    assert!(
        db.deliver_interaction(&id, &reg, (yes.0, 2), "a", payload(true))
            .await
            .is_err()
    );
    let (a, b) = tokio::join!(
        db.deliver_interaction(&id, &reg, no, "a", payload(false)),
        db.deliver_interaction(&id, &reg, yes, "z", payload(false))
    );
    assert_eq!(a.unwrap(), "buffered");
    assert_eq!(b.unwrap(), "buffered");
    for _ in 0..2 {
        assert_eq!(
            db.deliver_interaction(&id, &reg, yes, "b", payload(true))
                .await
                .unwrap(),
            "buffered"
        );
    }
    assert!(
        db.deliver_interaction(&id, &reg, yes, "b", payload(false))
            .await
            .is_err()
    );
    db.pool.close().await;
    let db = open();
    db.wake_due().await.unwrap();
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(
        matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Approved")
    );
    assert_eq!(
        db.deliver_interaction(&id, &reg, yes, "b", payload(true))
            .await
            .unwrap(),
        "consumed"
    );
    assert_eq!(
        db.deliver_interaction(&id, &reg, no, "a", payload(false))
            .await
            .unwrap(),
        "superseded"
    );
    assert!(
        db.deliver_interaction(&id, &reg, yes, "late", payload(true))
            .await
            .is_err()
    );
    let Admission::Accepted(id) = db
        .admit_workflow("approve", "timeout", args(now, false))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let reg = db.await_registration(&id).await.unwrap().unwrap();
    assert!(
        db.deliver_interaction(&id, &reg, no, "disabled", payload(true))
            .await
            .is_err()
    );
    db.deliver_interaction(&id, &reg, yes, "signal", payload(true))
        .await
        .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(
        matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Expired")
    );
    assert_eq!(
        db.deliver_interaction(&id, &reg, yes, "signal", payload(true))
            .await
            .unwrap(),
        "superseded"
    );
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableInbound and disposable PostgreSQL"]
async fn live_inbound_requests() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&original).unwrap();
    for fault in [
        "success",
        "failure",
        "duplicate",
        "wrong ticket",
        "contract",
        "shape",
        "missing",
        "outside",
    ] {
        let mut spec = original.clone();
        let flow = &mut spec["program"]["workflows"][0][1];
        let blocks = &mut flow["continuations"];
        let reply = blocks[0][1]["boundChoice"][1].clone();
        match fault {
            "success" | "failure" => {
                let (arm, index) = if fault == "success" { (1, 2) } else { (2, 1) };
                let exit = blocks.as_array_mut().unwrap().remove(index);
                blocks[0][1]["boundChoice"][arm] = exit[1].clone();
            }
            "duplicate" | "outside" => {
                let index = if fault == "duplicate" { 2 } else { 3 };
                let old = blocks[index][1].take();
                blocks[index][1] = reply;
                blocks[index][1]["reply"]["next"]["target"] = json!("after");
                blocks.as_array_mut().unwrap().push(json!(["after", old]));
            }
            "wrong ticket" => {
                blocks[0][1]["boundChoice"][1]["reply"]["obligation"] = json!("missing")
            }
            "contract" => {
                blocks[0][1]["boundChoice"][1]["reply"]["contract"]["revision"] = json!(2)
            }
            "shape" => {
                flow["entry"]["awaitMatch"]["clauses"][0]["source"]["inbound"]["responses"][0]["payload"]
                    [0][1] = json!("integer")
            }
            _ => {
                flow["entry"]["awaitMatch"]["clauses"][0]["source"]["inbound"]["responses"] =
                    json!([])
            }
        }
        assert!(load(&spec).is_err(), "accepted {fault}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    let contract = ("approval/check", 1);
    for (case, approved) in [("accepted", true), ("refused", false), ("timeout", false)] {
        let due = if case == "timeout" {
            now
        } else {
            now + 120_000
        };
        let Admission::Accepted(id) = db
            .admit_workflow("approve", case, json!({"dueAt":due,"eligible":true}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let reg = db.await_registration(&id).await.unwrap().unwrap();
        let body = json!({"approved":approved});
        db.deliver_interaction(&id, &reg, contract, "z", json!({"approved":!approved}))
            .await
            .unwrap();
        db.deliver_interaction(&id, &reg, contract, "a", body.clone())
            .await
            .unwrap();
        db.wake_due().await.unwrap();
        assert!(db.request_reply(&id, &reg, "a").await.unwrap().is_none());
        if case == "timeout" {
            assert!(db.dispatch_pending().await.unwrap());
            assert!(db.request_reply(&id, &reg, "a").await.unwrap().is_none());
            assert!(
                matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Expired")
            );
            continue;
        }
        assert!(db.cancel_workflow(&id, "cancel", "operator").await.is_err());
        let restarted = open();
        assert!(restarted.dispatch_pending().await.unwrap());
        restarted.pool.close().await;
        let response = db.request_reply(&id, &reg, "a").await.unwrap().unwrap();
        assert_eq!(response["requestEmission"], "a");
        assert_eq!(
            response["requestContract"],
            json!({"id":contract.0,"revision":1})
        );
        assert_eq!(
            response["contract"],
            json!({"id":format!("approval/{case}"),"revision":1})
        );
        assert_eq!(response["outcome"], case);
        assert_eq!(response["payload"], body);
        assert!(response["emissionId"].as_str().is_some_and(opaque));
        assert!(db.request_reply(&id, &reg, "z").await.unwrap().is_none());
        assert!(db.request_reply(&id, "wrong", "a").await.unwrap().is_none());
        assert_eq!(
            db.deliver_interaction(&id, &reg, contract, "a", body)
                .await
                .unwrap(),
            "consumed"
        );
        assert!(db.dispatch_pending().await.unwrap());
        let status = db.workflow_status(&id).await.unwrap();
        if approved {
            assert!(matches!(status,Some(WorkflowStatus::Completed(v)) if v=="Approved"))
        } else {
            assert!(matches!(status, Some(WorkflowStatus::Failed)))
        }
        assert_eq!(
            db.request_reply(&id, &reg, "a").await.unwrap(),
            Some(response)
        );
        assert!(db.claim_effect(5000).await.unwrap().is_none());
        assert!(!db.dispatch_pending().await.unwrap());
    }
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "requires DurableSignals and disposable PostgreSQL"]
async fn live_workflow_channel() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let due = super::waits::now_ms(&mut tx).await.unwrap() + 120_000;
    tx.rollback().await.unwrap();
    let Admission::Accepted(receiver) = db
        .admit_workflow(
            "approve",
            "receiver",
            json!({"opensAt":due,"dueAt":due,"eligible":true}),
        )
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let ports = db.workflow_destinations(&receiver).await.unwrap();
    let port = ports.iter().find(|p| p.clause == "approve").unwrap();
    assert!(!port.requires_reply);
    assert_eq!(port.contract, "approval/confirmed");
    assert_eq!(
        port.payload,
        json!([["valid", "flag"], ["approved", "flag"]])
    );
    let args = json!({"destination":port.registration,"dueAt":due});
    let Admission::Accepted(sender) = db
        .admit_workflow("relay", "sender", args.clone())
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let address = db.await_registration(&sender).await.unwrap().unwrap();
    let data = json!({"valid":true,"approved":true});
    db.deliver_interaction(
        &sender,
        &address,
        ("approval/forward", 1),
        "input",
        data.clone(),
    )
    .await
    .unwrap();
    db.wake_due().await.unwrap();
    // A fault during inbox publication must also discard the sender receipt.
    sqlx::query(
        "ALTER TABLE cohesive.effect_outbox ADD CONSTRAINT fault CHECK
        (done OR resolution IS NULL) NOT VALID",
    )
    .execute(&db.pool)
    .await
    .unwrap();
    assert_eq!(
        db.dispatch_pending().await.unwrap_err(),
        "PostgreSQL operation failed (23514)"
    );
    let count =
        "SELECT count(*) FROM cohesive.effect_outbox WHERE event=to_jsonb('sendSignal'::text)";
    assert_eq!(
        sqlx::query_scalar::<_, i64>(count)
            .fetch_one(&db.pool)
            .await
            .unwrap(),
        0
    );
    sqlx::query("ALTER TABLE cohesive.effect_outbox DROP CONSTRAINT fault")
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    db.pool.close().await;
    let db = open();
    let emission: String = sqlx::query_scalar(
        "SELECT effect FROM cohesive.effect_outbox WHERE instance=$1 AND step=1 AND done",
    )
    .bind(&sender)
    .fetch_one(&db.pool)
    .await
    .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(db.dispatch_pending().await.unwrap());
    assert!(!db.dispatch_pending().await.unwrap());
    for id in [&sender, &receiver] {
        assert!(
            matches!(db.workflow_status(id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Approved")
        );
    }
    assert_eq!(
        db.deliver_interaction(
            &receiver,
            &port.registration,
            (&port.contract, port.revision),
            &emission,
            data.clone()
        )
        .await
        .unwrap(),
        "consumed"
    );
    // A stale registration cannot silently redirect or leave a successful send receipt.
    let Admission::Accepted(other) = db.admit_workflow("relay", "stale", args).await.unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let address = db.await_registration(&other).await.unwrap().unwrap();
    db.deliver_interaction(&other, &address, ("approval/forward", 1), "retry", data)
        .await
        .unwrap();
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(
        db.workflow_status(&other).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert_eq!(
        sqlx::query_scalar::<_, i64>(count)
            .fetch_one(&db.pool)
            .await
            .unwrap(),
        1
    );
}

#[tokio::test]
#[ignore = "requires DurableExchange and isolated PostgreSQL"]
async fn live_typed_exchange() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let due = super::waits::now_ms(&mut tx).await.unwrap() + 120_000;
    tx.rollback().await.unwrap();
    for (units, case, expected) in [
        (4, "accepted", "Reserved"),
        (10, "short", "Short"),
        (-1, "denied", "Refused"),
    ] {
        let Admission::Accepted(remote) = db
            .admit_workflow(
                "external",
                &format!("external-{case}"),
                json!({"units":units}),
            )
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let pending = db.pending_request(&remote).await.unwrap().unwrap();
        assert_eq!(
            pending["contract"],
            json!({"id":"stock/reserve","revision":1})
        );
        let payload = json!({"quantity":units+1});
        assert_eq!(pending["payload"], payload);
        let emission = pending["emissionId"].as_str().unwrap();
        let name = format!("stock/{case}");
        let contract = (name.as_str(), 1);
        assert!(
            db.settle_request(&remote, emission, case, (&name, 2), payload.clone())
                .await
                .is_err()
        );
        assert!(
            db.settle_request(&remote, emission, case, contract, json!({"quantity":true}))
                .await
                .is_err()
        );
        assert!(
            db.settle_request(&remote, emission, "unknown", contract, payload.clone())
                .await
                .is_err()
        );
        let restarted = open();
        assert_eq!(
            restarted.pending_request(&remote).await.unwrap(),
            Some(pending.clone())
        );
        restarted
            .settle_request(&remote, emission, case, contract, payload.clone())
            .await
            .unwrap();
        restarted.pool.close().await;
        assert!(db.dispatch_pending().await.unwrap());
        db.settle_request(&remote, emission, case, contract, payload.clone())
            .await
            .unwrap();
        assert!(
            db.settle_request(&remote, emission, case, contract, json!({"quantity":99}))
                .await
                .is_err()
        );
        assert!(
            matches!(db.workflow_status(&remote).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v==expected)
        );

        let Admission::Accepted(receiver) = db
            .admit_workflow("receiver", &format!("service-{case}"), json!({"dueAt":due}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let registration = db.await_registration(&receiver).await.unwrap().unwrap();
        let Admission::Accepted(caller) = db
            .admit_workflow(
                "caller",
                case,
                json!({"destination":registration,"units":units}),
            )
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        assert!(db.pending_request(&caller).await.unwrap().is_none());
        let id: String = sqlx::query_scalar(
            "SELECT effect FROM cohesive.effect_outbox WHERE instance=$1 AND NOT done",
        )
        .bind(&caller)
        .fetch_one(&db.pool)
        .await
        .unwrap();
        assert!(
            db.settle_request(&caller, &id, case, contract, payload.clone())
                .await
                .is_err()
        );
        assert!(
            db.cancel_workflow(&caller, "cancel", "operator")
                .await
                .is_err()
        );
        let next = open();
        if units == 4 {
            // Failure at caller settlement also rolls back the receiver's reply.
            sqlx::query(
                "ALTER TABLE cohesive.effect_outbox ADD CONSTRAINT fault CHECK
                (NOT done OR NOT (event ? 'exchange')) NOT VALID",
            )
            .execute(&next.pool)
            .await
            .unwrap();
            assert!(next.dispatch_pending().await.is_err());
            assert!(
                db.request_reply(&receiver, &registration, &id)
                    .await
                    .unwrap()
                    .is_none()
            );
            sqlx::query("ALTER TABLE cohesive.effect_outbox DROP CONSTRAINT fault")
                .execute(&db.pool)
                .await
                .unwrap();
        }
        assert!(next.dispatch_pending().await.unwrap());
        next.pool.close().await;
        let response = db
            .request_reply(&receiver, &registration, &id)
            .await
            .unwrap()
            .unwrap();
        assert_eq!(response["payload"], payload);
        assert_eq!(response["outcome"], case);
        let resumed = open();
        assert!(resumed.dispatch_pending().await.unwrap());
        assert!(resumed.dispatch_pending().await.unwrap());
        assert!(!resumed.dispatch_pending().await.unwrap());
        for instance in [&caller, &receiver] {
            assert!(
                matches!(resumed.workflow_status(instance).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v==expected)
            );
        }
        resumed.pool.close().await;
    }
    // The receiver still owes its response when the caller's deadline wins.
    let Admission::Accepted(receiver) = db
        .admit_workflow("receiver", "late-service", json!({"dueAt":due}))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let registration = db.await_registration(&receiver).await.unwrap().unwrap();
    let Admission::Accepted(caller) = db
        .admit_workflow(
            "caller",
            "late",
            json!({"destination":registration,"units":4}),
        )
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let emission:String=sqlx::query_scalar("UPDATE cohesive.effect_outbox SET due_ms=due_ms-120000,
        event=jsonb_set(event,'{issued}',to_jsonb((event->>'issued')::bigint-120000)) WHERE instance=$1 RETURNING effect")
        .bind(&caller).fetch_one(&db.pool).await.unwrap();
    for _ in 0..3 {
        assert!(db.dispatch_pending().await.unwrap());
    }
    assert!(
        matches!(db.workflow_status(&caller).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Expired")
    );
    assert_eq!(
        db.request_reply(&receiver, &registration, &emission)
            .await
            .unwrap()
            .unwrap()["outcome"],
        "accepted"
    );
    let Admission::Accepted(stale) = db
        .admit_workflow(
            "caller",
            "stale",
            json!({"destination":registration,"units":4}),
        )
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    assert!(matches!(
        db.workflow_status(&stale).await.unwrap(),
        Some(WorkflowStatus::Failed)
    ));
    assert_eq!(
        sqlx::query_scalar::<_, i64>(
            "SELECT count(*) FROM cohesive.effect_outbox WHERE instance=$1"
        )
        .bind(&stale)
        .fetch_one(&db.pool)
        .await
        .unwrap(),
        0
    );

    let Admission::Accepted(id) = db
        .admit_workflow("external", "expiry", json!({"units":3}))
        .await
        .unwrap()
    else {
        panic!()
    };
    assert!(db.dispatch_pending().await.unwrap());
    let pending = db.pending_request(&id).await.unwrap().unwrap();
    // Move the whole registered window into the past without sleeping.
    sqlx::query("UPDATE cohesive.effect_outbox SET due_ms=due_ms-120000,
        event=jsonb_set(event,'{issued}',to_jsonb((event->>'issued')::bigint-120000)) WHERE instance=$1")
        .bind(&id).execute(&db.pool).await.unwrap();
    assert!(
        db.settle_request(
            &id,
            pending["emissionId"].as_str().unwrap(),
            "accepted",
            ("stock/accepted", 1),
            json!({"quantity":4})
        )
        .await
        .is_err()
    );
    assert!(db.dispatch_pending().await.unwrap());
    assert!(
        matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Expired")
    );
}

#[tokio::test]
#[ignore = "requires DurableGuarded and isolated PostgreSQL"]
async fn live_guarded_await() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    for (operand, value) in [
        ("/0/source/signal/guard/computed", json!({"lit":1})),
        ("/0/source/signal/guard/fields", json!(["fee"])),
        ("/1/source/timer/dueAt/computed", json!({"lit":true})),
        (
            "/1/source/timer/dueAt/computed",
            json!({"entity":["entry_case0_signal","expiresAt"]}),
        ),
    ] {
        let mut bad = original.clone();
        let clauses = &mut bad["program"]["workflows"][0][1]["entry"]["awaitMatch"]["clauses"];
        *clauses.pointer_mut(operand).unwrap() = value;
        assert!(load(&bad).is_err(), "accepted {operand}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    let args =
        |base: i64, window: i64| json!({"orderId":"A","openedAt":base,"windowMs":window,"fee":3});
    for bad in [args(now, 90_000_000), args(1, -1), args(i64::MAX, 1)] {
        assert!(db.admit_workflow("checkout", "invalid", bad).await.is_err());
    }
    let deadline = "SELECT due_ms FROM cohesive.effect_outbox WHERE effect=$1";
    for (case, expires) in [
        ("ok", now + 90_000),
        ("expired", now),
        ("horizon", now + 90_000_000),
        ("negative", 500),
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow("checkout", case, args(now, 120_000))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let first = db.await_registration(&id).await.unwrap().unwrap();
        assert_eq!(
            sqlx::query_scalar::<_, i64>(deadline)
                .bind(&first)
                .fetch_one(&db.pool)
                .await
                .unwrap(),
            now + 120_000
        );
        let quote =
            |key: &str, amount: i64| json!({"orderId":key,"amount":amount,"expiresAt":expires});
        for bad in [quote("B", 10), quote("A", -1)] {
            assert!(
                db.deliver_interaction(&id, &first, ("checkout/quote", 1), "q", bad)
                    .await
                    .is_err()
            );
        }
        db.deliver_interaction(&id, &first, ("checkout/quote", 1), "q", quote("A", 10))
            .await
            .unwrap();
        let restarted = open();
        assert!(restarted.dispatch_pending().await.unwrap());
        restarted.pool.close().await;
        if matches!(case, "horizon" | "negative") {
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
            assert!(db.await_registration(&id).await.unwrap().is_none());
            continue;
        }
        let second = db.await_registration(&id).await.unwrap().unwrap();
        assert_eq!(
            sqlx::query_scalar::<_, i64>(deadline)
                .bind(&second)
                .fetch_one(&db.pool)
                .await
                .unwrap(),
            expires - 1000
        );
        let pay = |key: &str, amount: i64| json!({"orderId":key,"amount":amount});
        for bad in [pay("B", 13), pay("A", 12)] {
            assert!(
                db.deliver_interaction(&id, &second, ("checkout/pay", 1), "p", bad)
                    .await
                    .is_err()
            );
        }
        if case == "ok" {
            db.deliver_interaction(&id, &second, ("checkout/pay", 1), "p", pay("A", 13))
                .await
                .unwrap();
        }
        db.wake_due().await.unwrap();
        let resumed = open();
        assert!(resumed.dispatch_pending().await.unwrap());
        resumed.pool.close().await;
        let reply = db.request_reply(&id, &second, "p").await.unwrap();
        if case == "ok" {
            assert_eq!(reply.unwrap()["payload"], pay("A", 13));
            assert!(db.dispatch_pending().await.unwrap());
            assert!(
                matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Paid")
            );
        } else {
            assert!(reply.is_none());
            assert!(
                matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Expired")
            );
        }
    }
}

#[tokio::test]
#[ignore = "requires DurableChild and isolated PostgreSQL"]
async fn live_owned_invocation() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let model = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&model).unwrap();
    for (field, value) in [
        ("/withinMs", json!(0)),
        ("/withinMs", json!(86400001)),
        ("/process/revision", json!(2)),
        ("/mapping/completed", json!("fault")),
        ("/mapping/failed", json!("missing")),
        ("/arguments/0/1", json!({"lit":true})),
        ("/branches/0/next/output/schema/id", json!("reviews/other")),
        ("/branches/1/next/output/schema/revision", json!(2)),
        ("/cancellation", json!("detach")),
    ] {
        let mut bad = model.clone();
        let caller = bad["program"]["workflows"]
            .as_array_mut()
            .unwrap()
            .iter_mut()
            .find(|w| w[0]["id"] == "reviews/submit")
            .unwrap();
        *caller[1]["entry"]["invokeOwned"]
            .pointer_mut(field)
            .unwrap() = value;
        assert!(load(&bad).is_err(), "accepted {field}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let due = super::waits::now_ms(&mut tx).await.unwrap() + 120_000;
    tx.rollback().await.unwrap();
    for (case, expected, label) in [
        ("yes", "Confirmed", "decision"),
        ("no", "Declined", "decision"),
        ("error", "Failed", "fault"),
        ("stop", "Cancelled", "withdrawn"),
        ("late", "Terminated", "cutoff"),
        ("parent", "", ""),
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow("start", case, json!({"quantity":3,"dueAt":due}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let children = db.partition_children(&id).await.unwrap();
        assert_eq!(children.len(), 1);
        let child = &children[0].1;
        let addr = db.await_registration(child).await.unwrap().unwrap();
        assert!(!db.dispatch_pending().await.unwrap());
        let payload = |n| json!({"units":n,"approved":case=="yes","broken":case=="error"});
        let target = ("reviews/decide", 1);
        assert!(
            db.deliver_interaction(child, &addr, target, "wrong", payload(3))
                .await
                .is_err()
        );
        match case {
            "parent" => db.cancel_workflow(&id, "cancel", "user").await.unwrap(),
            "stop" => {
                db.cancel_invoked_child(&id, child, "cancel").await.unwrap();
                assert!(
                    db.cancel_invoked_child(&id, child, "conflict")
                        .await
                        .is_err()
                );
            }
            "late" => {
                sqlx::query("UPDATE cohesive.partition_children SET deadline_ms=1 WHERE child=$1")
                    .bind(child)
                    .execute(&db.pool)
                    .await
                    .unwrap();
                assert!(db.cancel_invoked_child(&id, child, "cancel").await.is_err());
            }
            _ => {
                db.deliver_interaction(child, &addr, target, "decision", payload(4))
                    .await
                    .unwrap();
            }
        }
        let restarted = open();
        assert!(restarted.dispatch_pending().await.unwrap());
        restarted.pool.close().await;
        assert!(db.partition_children(&id).await.unwrap().is_empty());
        assert!(
            db.deliver_interaction(child, &addr, target, "late", payload(4))
                .await
                .is_err()
        );
        let history: Json =
            sqlx::query_scalar("SELECT history FROM cohesive.invocations WHERE instance=$1")
                .bind(&id)
                .fetch_one(&db.pool)
                .await
                .unwrap();
        if case == "parent" {
            assert_eq!(history, json!([]));
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Cancelled)
            ));
            continue;
        }
        if case == "yes" {
            let update = "UPDATE cohesive.invocations SET history=$2 WHERE instance=$1";
            for (field, value) in [
                ("child", json!("different-attempt")),
                ("payload", json!("Denied")),
            ] {
                let mut bad = history.clone();
                bad[0]["value"][field] = value;
                sqlx::query(update)
                    .bind(&id)
                    .bind(bad)
                    .execute(&db.pool)
                    .await
                    .unwrap();
                assert!(db.dispatch_pending().await.is_err());
            }
            sqlx::query(update)
                .bind(&id)
                .bind(&history)
                .execute(&db.pool)
                .await
                .unwrap();
        }
        let record = &history[0]["value"];
        assert_eq!(record["child"], child.as_str());
        assert_eq!(record["outcome"], label);
        if case == "error" {
            assert_eq!(record["payload"]["diagnostic"], "Invalid");
        }
        if matches!(case, "late" | "stop") {
            assert!(record["payload"].is_null());
        }
        let resumed = open();
        assert!(resumed.dispatch_pending().await.unwrap());
        resumed.pool.close().await;
        assert!(
            matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v==expected),
            "{case}"
        );
        assert_eq!(
            db.cancel_invoked_child(&id, child, "cancel").await.is_ok(),
            case == "stop"
        );
    }
}

#[tokio::test]
#[ignore = "requires DurableChildRecord and isolated PostgreSQL"]
async fn live_child_records() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let model = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&model).unwrap();
    for (path, value) in [
        (
            "/0/1/entry/invokeOwned/branches/0/next/output/schema/revision",
            json!(1),
        ),
        (
            "/0/1/entry/invokeOwned/branches/0/reply/1/1/collection/1/1",
            json!("text"),
        ),
        (
            "/0/1/entry/invokeOwned/branches/1/reply",
            json!([["reason", "text"]]),
        ),
        (
            "/1/1/continuations/0/1/completeRecord/source",
            json!("foreign"),
        ),
        ("/1/1/continuations/2/1", json!({"return":"Expired"})),
        (
            "/1/1/continuations/1/1/completeRecord/response/contract/revision",
            json!(3),
        ),
        (
            "/1/1/continuations/0/1/completeRecord/arguments/1/1/fields/0",
            json!("header"),
        ),
        (
            "/2/1/entry/completeRecord/arguments/1/1/computed",
            json!({"lit":1}),
        ),
        ("/2/1/entry/completeRecord/source", json!("input")),
        (
            "/3/1/entry/forkOwned/mode",
            json!({"requiredCount":{"count":0}}),
        ),
        (
            "/3/1/entry/forkOwned/mode",
            json!({"requiredCount":{"count":4}}),
        ),
        ("/3/1/entry/forkOwned/mode", json!("all")),
        ("/3/1/entry/forkOwned/jobs/0/id", json!("east")),
        ("/3/1/entry/forkOwned/withinMs", json!(0)),
        (
            "/3/1/entry/forkOwned/completed/next/output/schema/revision",
            json!(1),
        ),
        ("/5/1/entry/forkProjected/mode", json!("all")),
        (
            "/5/1/entry/forkProjected/branches/0/source/schema/revision",
            json!(1),
        ),
        (
            "/5/1/entry/forkProjected/branches/1/process/id",
            json!("quote/review"),
        ),
        (
            "/5/1/entry/forkProjected/branches/1/job/id",
            json!("review"),
        ),
        (
            "/5/1/entry/forkProjected/branches/1/job/arguments/0/1",
            json!({"command":["orderId"]}),
        ),
        ("/5/1/entry/forkProjected/branches/1/projection", json!([])),
        (
            "/5/1/entry/forkProjected/branches/1/projection/0/1/computed",
            json!({"entity":["branchResult","count"]}),
        ),
        (
            "/5/1/entry/forkProjected/branches/1/projection/0/1/computed",
            json!({"entity":["branchResult","billable"]}),
        ),
        (
            "/5/1/entry/forkProjected/branches/1/projection/0/1/computed",
            json!({"entity":["entry_join","total"]}),
        ),
        (
            "/4/1/entry/forkOwned/mode",
            json!({"requiredCount":{"count":1}}),
        ),
    ] {
        let mut bad = model.clone();
        let workflows = &mut bad["program"]["workflows"];
        if path.ends_with("/reply") {
            workflows[0][1]["entry"]["invokeOwned"]["branches"][1]["reply"] = value;
        } else {
            *workflows
                .pointer_mut(path)
                .unwrap_or_else(|| panic!("missing {path}")) = value;
        }
        assert!(load(&bad).is_err(), "accepted {path}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let mut tx = db.pool.begin().await.unwrap();
    let now = super::waits::now_ms(&mut tx).await.unwrap();
    tx.rollback().await.unwrap();
    for (id, units, expected) in [
        ("yes", vec![3, 5], "Accepted"),
        ("forwarded", vec![1, 2], "Accepted"),
        ("large", vec![4, 5], "Declined"),
        ("empty", vec![], "Declined"),
        ("rejected", vec![1], "Declined"),
        ("expired", vec![], "Failed"),
        ("overflow", vec![i64::MAX], "Failed"),
    ] {
        let due = if id == "expired" {
            now - 1
        } else {
            now + 120_000
        };
        let Admission::Accepted(owner) = db
            .admit_workflow("submitQuote", id, json!({"orderId":id,"dueAt":due}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let children = db.partition_children(&owner).await.unwrap();
        let child = &children[0].1;
        let lines: Vec<_> = units.iter().map(|u| json!({"sku":"A","units":u})).collect();
        let quote = json!({"header":{"orderId":id,"approved":id!="rejected"},"lines":lines});
        if id != "expired" {
            let addr = db.await_registration(child).await.unwrap().unwrap();
            let target = if id == "forwarded" {
                ("quote/revised", 1)
            } else {
                ("quote/offer", 1)
            };
            let mut bad = quote.clone();
            bad["lines"] = json!([{"sku":"A","units":"wrong"}]);
            assert!(
                db.deliver_interaction(child, &addr, target, "bad", bad)
                    .await
                    .is_err()
            );
            let mut payload = quote.clone();
            if id == "forwarded" {
                payload["count"] = json!(units.len());
            }
            db.deliver_interaction(child, &addr, target, "offer", payload)
                .await
                .unwrap();
        }
        let history = "SELECT history FROM cohesive.invocations WHERE instance=$1";
        // Reopen on every turn, including between the first observation
        // and the computed result and between that result and the exit.
        for _ in 0..5 {
            let fresh = open();
            let advanced = fresh.dispatch_pending().await.unwrap();
            fresh.pool.close().await;
            if !advanced {
                break;
            }
            let saved: Json = sqlx::query_scalar(history)
                .bind(&owner)
                .fetch_one(&db.pool)
                .await
                .unwrap();
            if id == "yes" && saved.as_array().unwrap().len() == 1 {
                let mut corrupt = saved.clone();
                corrupt[0]["value"]["payload"]["lines"][0]["units"] = json!(100);
                let update = "UPDATE cohesive.invocations SET history=$2 WHERE instance=$1";
                sqlx::query(update)
                    .bind(&owner)
                    .bind(corrupt)
                    .execute(&db.pool)
                    .await
                    .unwrap();
                assert!(db.dispatch_pending().await.is_err());
                sqlx::query(update)
                    .bind(&owner)
                    .bind(saved)
                    .execute(&db.pool)
                    .await
                    .unwrap();
            }
        }
        assert!(
            matches!(db.workflow_status(&owner).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v==expected),
            "{id}"
        );
        let saved: Json = sqlx::query_scalar(history)
            .bind(&owner)
            .fetch_one(&db.pool)
            .await
            .unwrap();
        if id == "expired" {
            assert_eq!(saved[0]["value"]["payload"]["diagnostic"], "Expired");
            continue;
        }
        let mut expected_quote = quote;
        expected_quote["count"] = json!(units.len());
        assert_eq!(saved[0]["value"]["payload"], expected_quote);
        if id == "overflow" {
            assert_eq!(saved[1]["value"]["outcome"], "fault");
            assert_eq!(
                saved[1]["value"]["payload"]["diagnostic"],
                "signed 64-bit addition overflow"
            );
            continue;
        }
        if id == "rejected" {
            assert_eq!(saved.as_array().unwrap().len(), 1);
            continue;
        }
        assert_eq!(saved.as_array().unwrap().len(), 2);
        assert_eq!(
            saved[1]["value"]["payload"],
            json!({"total":units.iter().sum::<i64>()+2,"billable":!units.is_empty()})
        );
    }
    // The local calculation completes before the review. Reopen after
    // registration, then reopen again between winner selection and projection.
    for (case, method, units, observed, expected) in [
        ("agree", "crossCheck", 3, 3, "Accepted"),
        ("disagree", "crossCheck", 3, 4, "Declined"),
        ("projection-overflow", "crossCheck", 3, i64::MAX, "Failed"),
        ("instant", "firstEstimate", 3, 0, "Accepted"),
        ("fallback", "firstEstimate", i64::MAX, 3, "Accepted"),
    ] {
        let Admission::Accepted(owner) = db
            .admit_workflow(
                method,
                case,
                json!({"orderId":case,"dueAt":now+120_000,"units":units}),
            )
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let fresh = open();
        if case != "instant" {
            let children = fresh.partition_children(&owner).await.unwrap();
            assert_eq!(children.len(), 1);
            let (key, child) = &children[0];
            assert_eq!(key, "review");
            assert!(!fresh.dispatch_pending().await.unwrap());
            let registration = fresh.await_registration(child).await.unwrap().unwrap();
            fresh.deliver_interaction(child,&registration,("quote/revised",1),"reviewed",
                json!({"header":{"orderId":case,"approved":true},"lines":[{"sku":"S","units":observed}],"count":1}))
                .await.unwrap();
            assert!(fresh.dispatch_pending().await.unwrap());
        }
        fresh.pool.close().await;
        assert!(db.partition_children(&owner).await.unwrap().is_empty());
        if case == "agree" {
            let raw: Json = sqlx::query_scalar(
                "SELECT history->0->'value'->'winners' FROM cohesive.invocations WHERE instance=$1",
            )
            .bind(&owner)
            .fetch_one(&db.pool)
            .await
            .unwrap();
            assert_eq!(
                raw[0],
                json!({"Branch":"price","Result":{"total":5,"billable":true}})
            );
            assert_eq!(raw[1]["Branch"], "review");
            assert_eq!(raw[1]["Result"]["lines"][0]["units"], 3);
            // A different workflow with the same parent and slot cannot stand in.
            let change = "UPDATE cohesive.invocations SET workflow=$2 WHERE instance=(SELECT child FROM cohesive.partition_children WHERE owner=$1 AND progress='review')";
            sqlx::query(change)
                .bind(&owner)
                .bind("quote/price")
                .execute(&db.pool)
                .await
                .unwrap();
            assert!(
                db.dispatch_pending()
                    .await
                    .unwrap_err()
                    .contains("divergent durable join")
            );
            sqlx::query(change)
                .bind(&owner)
                .bind("quote/review")
                .execute(&db.pool)
                .await
                .unwrap();
        }
        let resumed = open();
        assert!(resumed.dispatch_pending().await.unwrap());
        resumed.pool.close().await;
        assert!(
            matches!(db.workflow_status(&owner).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v==expected),
            "{case}"
        );
    }
    for case in ["tie", "ordered", "deadline", "any"] {
        let Admission::Accepted(owner) = db
            .admit_workflow(
                if case == "any" {
                    "firstQuote"
                } else {
                    "compareQuotes"
                },
                case,
                json!({"orderId":case,"dueAt":now+120_000}),
            )
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let children = db.partition_children(&owner).await.unwrap();
        assert_eq!(
            children.iter().map(|x| x.0.as_str()).collect::<Vec<_>>(),
            if case == "any" {
                vec!["east", "west"]
            } else {
                vec!["east", "north", "west"]
            }
        );
        assert!(!db.dispatch_pending().await.unwrap());
        if case == "deadline" {
            sqlx::query("UPDATE cohesive.partition_children SET deadline_ms=0 WHERE owner=$1")
                .bind(&owner)
                .execute(&db.pool)
                .await
                .unwrap();
        } else {
            for i in (0..children.len()).rev() {
                if case == "ordered" && i == 0 {
                    break;
                }
                let child = &children[i].1;
                let addr = db.await_registration(child).await.unwrap().unwrap();
                db.deliver_interaction(
                    child,
                    &addr,
                    ("quote/revised", 1),
                    "offer",
                    json!({"header":{"orderId":case,"approved":true},"lines":[],"count":i}),
                )
                .await
                .unwrap();
                if case == "ordered" && i == 2 {
                    assert!(db.dispatch_pending().await.unwrap());
                    assert!(!db.dispatch_pending().await.unwrap());
                }
            }
        }
        let fresh = open();
        assert!(fresh.dispatch_pending().await.unwrap());
        fresh.pool.close().await;
        assert!(db.partition_children(&owner).await.unwrap().is_empty());
        let record: Json = sqlx::query_scalar(
            "SELECT history->0->'value' FROM cohesive.invocations WHERE instance=$1",
        )
        .bind(&owner)
        .fetch_one(&db.pool)
        .await
        .unwrap();
        if case == "any" {
            assert_eq!(record["winners"][0]["Branch"], "east");
            assert_eq!(record["winners"].as_array().unwrap().len(), 1);
        } else if case != "deadline" {
            assert_eq!(
                record["winners"][0]["Result"]["count"],
                if case == "tie" { 0 } else { 2 }
            );
            assert_eq!(record["winners"][1]["Result"]["count"], 1);
            let update = "UPDATE cohesive.invocations SET history=jsonb_set(history,'{0,value}',$2) WHERE instance=$1";
            let mut corrupt = record.clone();
            corrupt["winners"][0]["Result"]["count"] = json!(99);
            sqlx::query(update)
                .bind(&owner)
                .bind(corrupt)
                .execute(&db.pool)
                .await
                .unwrap();
            assert!(
                db.dispatch_pending()
                    .await
                    .unwrap_err()
                    .contains("divergent durable join")
            );
            sqlx::query(update)
                .bind(&owner)
                .bind(record)
                .execute(&db.pool)
                .await
                .unwrap();
        }
        assert!(db.dispatch_pending().await.unwrap());
        let expected = if case == "any" {
            "Accepted"
        } else if case == "deadline" {
            "Failed"
        } else {
            "Declined"
        };
        assert!(
            matches!(db.workflow_status(&owner).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v==expected)
        );
    }
}

#[tokio::test]
#[ignore = "requires DurableSettlement and isolated PostgreSQL"]
async fn live_request_cancellation() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let model = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&model).unwrap();
    for (path, value) in [
        ("/entry/exchange/branches/1/onCancellation", Json::Null),
        (
            "/entry/exchange/branches/0/onCancellation/output/schema/revision",
            json!(2),
        ),
        (
            "/entry/exchange/branches/0/onCancellation/target",
            json!("entry_outcome0"),
        ),
        ("/continuations/6/1", json!({"return":"Released"})),
        (
            "/continuations/1/1/exchange/branches/1/onCancellation",
            Json::Null,
        ),
        (
            "/continuations/1/1/exchange/arguments/0/1",
            json!({"entity":["entry_outcome1_result","reason"]}),
        ),
    ] {
        let mut bad = model.clone();
        *bad["program"]["workflows"][0][1].pointer_mut(path).unwrap() = value;
        assert!(load(&bad).is_err(), "accepted {path}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let receipt = json!({"authorization":"A-17","cents":500});
    let denied = json!({"reason":"refused"});
    for case in [
        "paid", "refused", "expired", "cancel", "answered", "denied", "unknown", "blocked",
        "mismatch", "late",
    ] {
        let Admission::Accepted(id) = db
            .admit_workflow("pay", case, json!({"cents":500}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let original = db.pending_request(&id).await.unwrap().unwrap();
        let emission = original["emissionId"].as_str().unwrap();
        let cancelling = !matches!(case, "paid" | "refused" | "expired");
        if cancelling && case != "answered" {
            db.cancel_workflow(&id, "cancel", "user").await.unwrap();
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Cancelling)
            ));
            assert!(!db.dispatch_pending().await.unwrap());
            assert_eq!(db.pending_request(&id).await.unwrap().unwrap(), original);
            assert!(db.cancel_workflow(&id, "different", "user").await.is_err());
        }
        if matches!(case, "unknown" | "expired") {
            // Advance the original clock and due time together, then let wake_due arbitrate.
            sqlx::query("UPDATE cohesive.effect_outbox SET event=jsonb_set(event,'{issued}','1'),due_ms=60001 WHERE effect=$1")
                .bind(emission).execute(&db.pool).await.unwrap();
        } else if matches!(case, "denied" | "refused") {
            db.settle_request(
                &id,
                emission,
                "denied",
                ("payment/denied", 1),
                denied.clone(),
            )
            .await
            .unwrap();
        } else {
            assert!(
                db.settle_request(
                    &id,
                    emission,
                    "approved",
                    ("payment/approved", 1),
                    json!({"cents":500})
                )
                .await
                .is_err()
            );
            db.settle_request(
                &id,
                emission,
                "approved",
                ("payment/approved", 1),
                receipt.clone(),
            )
            .await
            .unwrap();
            if case == "answered" {
                db.cancel_workflow(&id, "cancel", "user").await.unwrap();
            }
        }
        let restarted = open();
        assert!(restarted.dispatch_pending().await.unwrap(), "{case}");
        restarted.pool.close().await;
        if !cancelling {
            let expected = match case {
                "paid" => "Paid",
                "expired" => "Expired",
                _ => "Refused",
            };
            assert!(
                matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(token)) if token==expected)
            );
            continue;
        }
        if !matches!(case, "denied" | "unknown") {
            let reverse = db.pending_request(&id).await.unwrap().unwrap();
            assert_eq!(reverse["contract"]["id"], "payment/release");
            assert_eq!(reverse["payload"], receipt);
            let undo = reverse["emissionId"].as_str().unwrap();
            assert_ne!(emission, undo);
            db.cancel_workflow(&id, "cancel", "user").await.unwrap();
            assert!(!db.dispatch_pending().await.unwrap());
            assert_eq!(db.pending_request(&id).await.unwrap().unwrap(), reverse);
            db.settle_request(
                &id,
                emission,
                "approved",
                ("payment/approved", 1),
                receipt.clone(),
            )
            .await
            .unwrap();
            match case {
                "blocked" => db
                    .settle_request(&id, undo, "blocked", ("payment/blocked", 1), denied.clone())
                    .await
                    .unwrap(),
                "late" => {
                    sqlx::query("UPDATE cohesive.effect_outbox SET done=true,resolution=jsonb_build_object('at',due_ms,'timeout',true) WHERE effect=$1")
                        .bind(undo).execute(&db.pool).await.unwrap();
                }
                _ => {
                    let mut ack = receipt.clone();
                    if case == "mismatch" {
                        ack["authorization"] = json!("other");
                    }
                    db.settle_request(&id, undo, "reversed", ("payment/reversed", 1), ack)
                        .await
                        .unwrap();
                }
            }
            let resumed = open();
            assert!(resumed.dispatch_pending().await.unwrap());
            resumed.pool.close().await;
        }
        if matches!(case, "unknown" | "blocked" | "mismatch" | "late") {
            assert!(
                matches!(
                    db.workflow_status(&id).await.unwrap(),
                    Some(WorkflowStatus::Failed)
                ),
                "{case}"
            );
        } else {
            assert!(
                matches!(
                    db.workflow_status(&id).await.unwrap(),
                    Some(WorkflowStatus::Cancelled)
                ),
                "{case}"
            );
        }
        db.cancel_workflow(&id, "cancel", "user").await.unwrap();
        assert!(db.pending_request(&id).await.unwrap().is_none());
        assert!(!db.dispatch_pending().await.unwrap());
    }

    for case in ["normal", "both", "one", "blocked", "missing", "refusal"] {
        let Admission::Accepted(owner) = db
            .admit_workflow("payBoth", &format!("group-{case}"), json!({"cents":500}))
            .await
            .unwrap()
        else {
            panic!()
        };
        assert!(db.dispatch_pending().await.unwrap());
        let children = db.partition_children(&owner).await.unwrap();
        assert_eq!(children.len(), 2);
        let mut expected = Vec::new();
        for (i, (_, child)) in children.iter().enumerate() {
            let req = db.pending_request(child).await.unwrap().unwrap();
            let emission = req["emissionId"].as_str().unwrap();
            if i == 1 && case == "missing" {
                sqlx::query("UPDATE cohesive.effect_outbox SET event=jsonb_set(event,'{issued}','1'),due_ms=60001 WHERE effect=$1")
                    .bind(emission).execute(&db.pool).await.unwrap();
            } else if i == 1 && matches!(case, "one" | "refusal") {
                db.settle_request(
                    child,
                    emission,
                    "denied",
                    ("payment/denied", 1),
                    denied.clone(),
                )
                .await
                .unwrap();
            } else {
                let proof = json!({"authorization":child,"cents":req["payload"]["cents"]});
                db.settle_request(
                    child,
                    emission,
                    "approved",
                    ("payment/approved", 1),
                    proof.clone(),
                )
                .await
                .unwrap();
                expected.push((child, proof));
            }
            if i == 0 {
                if !matches!(case, "normal" | "refusal" | "missing") {
                    db.cancel_workflow(&owner, "cancel", "user").await.unwrap();
                }
                assert!(!db.dispatch_pending().await.unwrap());
                assert!(db.pending_request(child).await.unwrap().is_none());
            }
        }
        if case == "both" {
            // Interrupt after the first corrective publication. The second
            // member must still start on restart while the first is waiting.
            sqlx::raw_sql("CREATE FUNCTION stop_correction() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN IF NEW.step=1 AND EXISTS(SELECT FROM cohesive.effect_outbox WHERE step=1 AND NOT done)
                THEN RAISE EXCEPTION 'interrupt correction'; END IF; RETURN NEW; END $$;
                CREATE TRIGGER stop_correction BEFORE INSERT ON cohesive.effect_outbox
                FOR EACH ROW EXECUTE FUNCTION stop_correction();")
                .execute(&db.pool).await.unwrap();
            assert!(db.dispatch_pending().await.unwrap_err().contains("P0001"));
            sqlx::query("DROP TRIGGER stop_correction ON cohesive.effect_outbox")
                .execute(&db.pool)
                .await
                .unwrap();
            assert!(db.pending_request(&children[0].1).await.unwrap().is_some());
            assert!(db.pending_request(&children[1].1).await.unwrap().is_none());
        }
        let fresh = open();
        assert!(fresh.dispatch_pending().await.unwrap());
        fresh.pool.close().await;
        if case == "missing" {
            assert!(matches!(
                db.workflow_status(&owner).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
            continue;
        }
        if case == "refusal" {
            assert!(db.dispatch_pending().await.unwrap());
            assert!(
                matches!(db.workflow_status(&owner).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Refused")
            );
            continue;
        }
        if case == "normal" {
            assert!(db.dispatch_pending().await.unwrap());
            assert!(
                matches!(db.workflow_status(&owner).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Paid")
            );
            continue;
        }
        db.cancel_workflow(&owner, "cancel", "user").await.unwrap();
        for (i, (child, proof)) in expected.into_iter().enumerate() {
            assert_eq!(db.dispatch_pending().await.unwrap(), i > 0);
            assert!(!db.dispatch_pending().await.unwrap());
            let req = db.pending_request(child).await.unwrap().unwrap();
            assert_eq!(req["contract"]["id"], "payment/release");
            assert_eq!(req["payload"], proof);
            let emission = req["emissionId"].as_str().unwrap();
            if case == "blocked" && i == 0 {
                db.settle_request(
                    child,
                    emission,
                    "blocked",
                    ("payment/blocked", 1),
                    denied.clone(),
                )
                .await
                .unwrap();
            } else {
                db.settle_request(child, emission, "reversed", ("payment/reversed", 1), proof)
                    .await
                    .unwrap();
            }
        }
        let resumed = open();
        assert!(resumed.dispatch_pending().await.unwrap());
        resumed.pool.close().await;
        if case == "blocked" {
            assert!(matches!(
                db.workflow_status(&owner).await.unwrap(),
                Some(WorkflowStatus::Failed)
            ));
        } else {
            assert!(db.dispatch_pending().await.unwrap());
            assert!(matches!(
                db.workflow_status(&owner).await.unwrap(),
                Some(WorkflowStatus::Cancelled)
            ));
        }
    }
}

#[tokio::test]
#[ignore = "requires DurableSettlement and isolated PostgreSQL"]
async fn live_compensation_scope() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let model = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&model).unwrap();
    for (path, value) in [
        ("/2/1/entry/compensationScope/withdraw/0", json!({"lit":1})),
        ("/2/1/entry/compensationScope/groups/1/id", json!("reserve")),
        (
            "/2/1/entry/compensationScope/groups/0/receipt/contract/revision",
            json!(2),
        ),
        (
            "/2/1/entry/compensationScope/groups/0/acknowledgement/outcome",
            json!("blocked"),
        ),
        (
            "/0/1/continuations/1/1/exchange/arguments",
            json!([["authorization",{"lit":"unrelated"}],["cents",{"lit":10}]]),
        ),
    ] {
        let mut bad = model.clone();
        *bad["program"]["workflows"].pointer_mut(path).unwrap() = value;
        assert!(load(&bad).is_err(), "accepted {path}");
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let reserve = ["reserve/deposit", "reserve/tax"];
    let dispatch = ["dispatch/carrier", "dispatch/insurance"];
    for case in [
        "success",
        "closed",
        "withdraw",
        "mismatch",
        "partial",
        "all-refused",
        "between",
        "during",
        "blocked",
        "partial-blocked",
        "ambiguous",
        "cancel",
        "cancel-blocked",
    ] {
        let Admission::Accepted(owner) = db
            .admit_workflow(
                "staged",
                case,
                json!({"cents":500,"withdraw":case=="withdraw"}),
            )
            .await
            .unwrap()
        else {
            panic!()
        };
        let mut expected = vec![reserve.to_vec(), dispatch.to_vec()];
        if case != "between" {
            expected.push(vec!["finish/a", "finish/b", "finish/c"])
        }
        match case {
            "partial" | "during" => expected.extend([vec!["finish/c"], vec!["finish/a"]]),
            "partial-blocked" => expected.push(vec!["finish/c"]),
            "cancel" | "withdraw" | "mismatch" => {
                expected.push(vec!["finish/a", "finish/b", "finish/c"])
            }
            _ => (),
        }
        if !matches!(case, "success" | "closed" | "partial-blocked" | "ambiguous") {
            expected.push(dispatch.to_vec());
            if !matches!(case, "blocked" | "cancel-blocked") {
                expected.push(reserve.to_vec())
            }
        }
        let mut seen = std::collections::BTreeSet::new();
        for (turn, names) in expected.into_iter().enumerate() {
            let worker = open();
            for _ in 0..6 {
                if !worker.dispatch_pending().await.unwrap() {
                    break;
                }
            }
            let children = worker.partition_children(&owner).await.unwrap();
            assert_eq!(
                children.iter().map(|x| x.0.as_str()).collect::<Vec<_>>(),
                names,
                "{case} turn {turn}"
            );
            assert!(
                !worker.dispatch_pending().await.unwrap(),
                "{case} busy turn {turn}"
            );
            worker.pool.close().await;
            let forward = turn < 2 || (turn == 2 && case != "between");
            for (i, (key, child)) in children.iter().enumerate() {
                let request = db.pending_request(child).await.unwrap().unwrap();
                let emission = request["emissionId"].as_str().unwrap();
                assert!(seen.insert(emission.to_owned()));
                let cents = match key.as_str() {
                    "reserve/deposit" => 500,
                    "reserve/tax" => 10,
                    "dispatch/carrier" => 20,
                    "dispatch/insurance" => 30,
                    "finish/a" => 40,
                    "finish/b" => 50,
                    "finish/c" => 60,
                    _ => panic!(),
                };
                let returned = if case == "mismatch" && key == "finish/c" {
                    61
                } else {
                    cents
                };
                let receipt = json!({"authorization":key,"cents":returned});
                if (case == "during" && turn == 3)
                    || (case == "cancel" && turn == 2 && i == 1)
                    || (case == "cancel-blocked" && turn == 3 && i == 0)
                {
                    db.cancel_workflow(&owner, "stop", "customer")
                        .await
                        .unwrap();
                    db.cancel_workflow(&owner, "stop", "customer")
                        .await
                        .unwrap();
                    assert_eq!(db.pending_request(child).await.unwrap().unwrap(), request);
                    assert!(!db.dispatch_pending().await.unwrap());
                }
                if forward {
                    assert_eq!(request["contract"]["id"], "payment/authorize");
                    assert_eq!(request["payload"]["cents"], cents);
                    if case == "ambiguous" && key == "finish/a" {
                        sqlx::query("UPDATE cohesive.effect_outbox SET event=jsonb_set(event,'{issued}','1'),due_ms=60001 WHERE effect=$1")
                            .bind(emission).execute(&db.pool).await.unwrap();
                    } else if turn == 2
                        && (matches!(case, "all-refused" | "blocked" | "cancel-blocked")
                            || (matches!(case, "partial" | "during" | "partial-blocked")
                                && key == "finish/b"))
                    {
                        db.settle_request(
                            child,
                            emission,
                            "denied",
                            ("payment/denied", 1),
                            json!({"reason":"declined"}),
                        )
                        .await
                        .unwrap();
                    } else {
                        db.settle_request(
                            child,
                            emission,
                            "approved",
                            ("payment/approved", 1),
                            receipt,
                        )
                        .await
                        .unwrap();
                    }
                } else {
                    assert_eq!(request["contract"]["id"], "payment/release");
                    assert_eq!(request["payload"], receipt);
                    if case.ends_with("blocked") && i == 0 {
                        db.settle_request(
                            child,
                            emission,
                            "blocked",
                            ("payment/blocked", 1),
                            json!({"reason":"blocked"}),
                        )
                        .await
                        .unwrap();
                        if children.len() > 1 {
                            assert!(db.dispatch_pending().await.unwrap());
                            assert!(!db.dispatch_pending().await.unwrap());
                            assert_eq!(db.partition_children(&owner).await.unwrap().len(), 1);
                        }
                    } else {
                        db.settle_request(
                            child,
                            emission,
                            "reversed",
                            ("payment/reversed", 1),
                            receipt,
                        )
                        .await
                        .unwrap();
                    }
                }
            }
            if case == "success" && turn == 2 {
                assert!(db.dispatch_pending().await.unwrap());
                assert!(db.dispatch_pending().await.unwrap());
                let update = "UPDATE cohesive.invocations SET history=jsonb_set(history,'{0,value,decision}',to_jsonb($2::text)) WHERE instance=$1";
                sqlx::query(update)
                    .bind(&owner)
                    .bind("refused")
                    .execute(&db.pool)
                    .await
                    .unwrap();
                assert!(
                    db.dispatch_pending()
                        .await
                        .unwrap_err()
                        .contains("divergent compensation decision")
                );
                sqlx::query(update)
                    .bind(&owner)
                    .bind("completed")
                    .execute(&db.pool)
                    .await
                    .unwrap();
            }
            if case == "closed" && turn == 2 {
                assert!(db.dispatch_pending().await.unwrap());
                assert!(db.dispatch_pending().await.unwrap());
                db.cancel_workflow(&owner, "stop", "customer")
                    .await
                    .unwrap();
            }
            if case == "between" && turn == 1 {
                assert!(db.dispatch_pending().await.unwrap());
                assert!(db.partition_children(&owner).await.unwrap().is_empty());
                db.cancel_workflow(&owner, "stop", "customer")
                    .await
                    .unwrap();
            }
        }
        let resumed = open();
        for _ in 0..6 {
            if !resumed.dispatch_pending().await.unwrap() {
                break;
            }
        }
        assert!(!resumed.dispatch_pending().await.unwrap());
        assert!(
            db.partition_children(&owner).await.unwrap().is_empty(),
            "{case}"
        );
        let status = db.workflow_status(&owner).await.unwrap();
        match case {
            "between" | "during" | "cancel" | "closed" => {
                assert!(matches!(status, Some(WorkflowStatus::Cancelled)), "{case}")
            }
            "cancel-blocked" => assert!(matches!(status, Some(WorkflowStatus::Failed))),
            _ => {
                let expected = match case {
                    "success" => "Paid",
                    "withdraw" => "Withdrawn",
                    "mismatch" | "partial" | "all-refused" => "Declined",
                    _ => "Review",
                };
                assert!(
                    matches!(status,Some(WorkflowStatus::Completed(v)) if v==expected),
                    "{case}"
                );
            }
        }
        resumed.pool.close().await;
    }
}

#[tokio::test]
#[ignore = "requires DurableSettlement and isolated PostgreSQL"]
async fn live_nested_compensation() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let model = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    load(&model).unwrap();
    for invalid in [
        json!([["provisional", false]]),
        json!([["empty", false], ["detached", true]]),
        json!([["closed", true], ["detached", true]]),
        json!([["checkout", true]]),
        json!([["replacement", false], ["replacement", true]]),
        json!([
            ["a", false],
            ["b", false],
            ["c", false],
            ["d", false],
            ["e", true]
        ]),
        json!([]),
    ] {
        let mut bad = model.clone();
        bad["program"]["workflows"][3][1]["entry"]["compensationScope"]["groups"][3]["owners"] =
            invalid;
        assert!(load(&bad).is_err());
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();

    let stock = "reserve";
    let a = "provisional/bundle/a";
    let b = "provisional/bundle/b";
    let extra = "provisional/extra/addon";
    let charge = "replacement/charge";
    let book = "book";
    for case in [
        "success",
        "withdraw",
        "book-denied",
        "child-denied",
        "partial",
        "blocked",
        "cancel",
        "cancel-transfer",
    ] {
        let Admission::Accepted(owner) = db
            .admit_workflow(
                "nested",
                case,
                json!({"cents":500,"withdraw":case=="withdraw"}),
            )
            .await
            .unwrap()
        else {
            panic!()
        };
        // Each wave is observable only after the previous one has settled.
        let mut waves = vec![(false, vec![stock]), (false, vec![a, b])];
        if case == "partial" {
            waves.push((true, vec![a]));
        } else {
            waves.push((false, vec![extra]));
            if case != "child-denied" {
                waves.push((true, vec![extra]));
            }
            waves.push((true, vec![a, b]));
        }
        if matches!(
            case,
            "success" | "withdraw" | "book-denied" | "cancel-transfer"
        ) {
            waves.push((false, vec![charge]));
            if case != "cancel-transfer" {
                waves.push((false, vec![book]));
            }
            if case == "withdraw" {
                waves.push((true, vec![book]));
            }
            if case != "success" {
                waves.push((true, vec![charge]));
            }
        }
        if !matches!(case, "success" | "blocked") {
            waves.push((true, vec![stock]));
        }
        let mut seen = std::collections::BTreeSet::new();
        for (undo, keys) in waves {
            let worker = open();
            for _ in 0..8 {
                if !worker.dispatch_pending().await.unwrap() {
                    break;
                }
            }
            let children = worker.partition_children(&owner).await.unwrap();
            assert_eq!(
                children.iter().map(|c| c.0.as_str()).collect::<Vec<_>>(),
                keys,
                "{case}"
            );
            assert!(!worker.dispatch_pending().await.unwrap());
            worker.pool.close().await;
            for (key, child) in children {
                let request = db.pending_request(&child).await.unwrap().unwrap();
                let id = request["emissionId"].as_str().unwrap();
                assert!(seen.insert(id.to_owned()));
                let cents = match key.as_str() {
                    "reserve" => 500,
                    "provisional/bundle/a" => 10,
                    "provisional/bundle/b" => 20,
                    "provisional/extra/addon" => 30,
                    "replacement/charge" => 40,
                    "book" => 50,
                    _ => panic!(),
                };
                let receipt = json!({"authorization":key,"cents":cents});
                if case == "cancel" && undo && key == extra {
                    db.cancel_workflow(&owner, "stop", "customer")
                        .await
                        .unwrap();
                    assert_eq!(db.pending_request(&child).await.unwrap().unwrap(), request);
                }
                let (answer, payload) = if undo {
                    assert_eq!(request["contract"]["id"], "payment/release");
                    assert_eq!(request["payload"], receipt);
                    if case == "blocked" && key == a {
                        ("blocked", json!({"reason":"blocked"}))
                    } else {
                        ("reversed", receipt)
                    }
                } else {
                    assert_eq!(request["contract"]["id"], "payment/authorize");
                    assert_eq!(request["payload"]["cents"], cents);
                    if (case == "book-denied" && key == book)
                        || (case == "child-denied" && key == extra)
                        || (case == "partial" && key == b)
                    {
                        ("denied", json!({"reason":"declined"}))
                    } else {
                        ("approved", receipt)
                    }
                };
                db.settle_request(
                    &child,
                    id,
                    answer,
                    (&format!("payment/{answer}"), 1),
                    payload,
                )
                .await
                .unwrap();
                if case == "cancel-transfer" && !undo && key == charge {
                    assert!(db.dispatch_pending().await.unwrap());
                    db.cancel_workflow(&owner, "stop", "customer")
                        .await
                        .unwrap();
                }
            }
        }
        for _ in 0..8 {
            if !db.dispatch_pending().await.unwrap() {
                break;
            }
        }
        assert!(db.partition_children(&owner).await.unwrap().is_empty());
        let status = db.workflow_status(&owner).await.unwrap();
        if case.starts_with("cancel") {
            assert!(matches!(status, Some(WorkflowStatus::Cancelled)), "{case}");
        } else {
            let expected = match case {
                "success" => "Paid",
                "withdraw" => "Withdrawn",
                "blocked" => "Review",
                _ => "Declined",
            };
            assert!(
                matches!(status,Some(WorkflowStatus::Completed(v)) if v==expected),
                "{case}"
            );
        }
    }
}

#[tokio::test]
#[ignore = "requires DurableEventScope and isolated PostgreSQL"]
async fn live_scoped_handlers() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let original = serde_json::from_slice::<Json>(&bytes).unwrap()["model"].take();
    let mut legacy = original.clone();
    legacy["profile"] = json!(infra::DEPLOYMENT);
    assert!(load(&legacy).is_err());
    for (field, value) in [
        ("minimumParallelism", json!(1)),
        ("maximumStartsPerActivation", json!(2)),
    ] {
        let mut bad = original.clone();
        bad["program"]["workflows"][0][1]["entry"]["scheduledFork"]["limits"][field] = value;
        assert!(load(&bad).is_err());
    }
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = open();
    db.initialize_json(br#"{"orders":[],"inventory":[],"reservations":[]}"#)
        .await
        .unwrap();
    db.install_effects(br#"{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}"#)
        .await
        .unwrap();
    let clock = "SELECT floor(extract(epoch FROM clock_timestamp())*1000)::bigint";
    let inspect = "SELECT resolution FROM cohesive.effect_outbox WHERE instance=$1 AND ordinal=0";
    for winner in ["withdraw", "deadline", "review", "cancel"] {
        let now: i64 = sqlx::query_scalar(clock).fetch_one(&db.pool).await.unwrap();
        let later = now + 60_000;
        let due = now + 1500;
        let args = json!({"first":now-2,"second":now-1,"review":due,
            "deadline":if winner=="deadline"{due}else{later},
            "indexAt":if winner=="review"{due+500}else{later},"cleanup":now});
        let Admission::Accepted(id) = db.admit_workflow("review", winner, args).await.unwrap()
        else {
            panic!()
        };
        assert!(open().dispatch_pending().await.unwrap());
        let dest = db.workflow_destinations(&id).await.unwrap();
        assert_eq!(dest.len(), 2);
        let port = |name: &str| {
            dest.iter()
                .find(|p| p.clause == name)
                .unwrap()
                .registration
                .clone()
        };
        let update = port("update");
        let withdraw = port("withdraw");
        assert_ne!(update, withdraw);
        // Two separate timer firings must not revoke either signal address.
        for _ in 0..2 {
            open().dispatch_pending().await.unwrap();
        }
        assert_eq!(dest, open().workflow_destinations(&id).await.unwrap());
        let journal: Json = sqlx::query_scalar(inspect)
            .bind(&id)
            .fetch_one(&db.pool)
            .await
            .unwrap();
        assert_eq!(journal["rounds"].as_array().unwrap().len(), 2);
        let notice = json!({"document":"v1","ready":true});
        let contract = ("review/update", 1);
        assert!(
            db.deliver_interaction(
                &id,
                &update,
                contract,
                "disabled",
                json!({"document":"v1","ready":false})
            )
            .await
            .is_err()
        );
        assert!(
            db.deliver_interaction(&id, &withdraw, contract, "bad", notice.clone())
                .await
                .is_err()
        );
        assert_eq!(
            db.deliver_interaction(&id, &update, contract, "doc", notice.clone())
                .await
                .unwrap(),
            "buffered"
        );
        assert!(
            db.deliver_interaction(
                &id,
                &update,
                contract,
                "doc",
                json!({"document":"other","ready":true})
            )
            .await
            .is_err()
        );
        open().dispatch_pending().await.unwrap();
        assert_eq!(
            open()
                .deliver_interaction(&id, &update, contract, "doc", notice.clone())
                .await
                .unwrap(),
            "consumed"
        );
        assert!(
            db.deliver_interaction(&id, &update, contract, "late", notice.clone())
                .await
                .is_err()
        );
        if winner == "cancel" {
            db.cancel_workflow(&id, "stop", "operator").await.unwrap();
            open().dispatch_pending().await.unwrap();
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Cancelled)
            ));
            continue;
        }
        if winner == "withdraw" || winner == "deadline" {
            db.deliver_interaction(
                &id,
                &withdraw,
                ("review/withdraw", 1),
                "stop",
                notice.clone(),
            )
            .await
            .unwrap();
        }
        if winner != "withdraw" {
            while sqlx::query_scalar::<_, i64>(clock)
                .fetch_one(&db.pool)
                .await
                .unwrap()
                < due
            {
                tokio::time::sleep(std::time::Duration::from_millis(10)).await;
            }
        }
        open().dispatch_pending().await.unwrap();
        assert!(db.workflow_destinations(&id).await.unwrap().is_empty());
        assert!(
            db.deliver_interaction(
                &id,
                &withdraw,
                ("review/withdraw", 1),
                "late",
                notice.clone()
            )
            .await
            .is_err()
        );
        let history: Json = sqlx::query_scalar(inspect)
            .bind(&id)
            .fetch_one(&db.pool)
            .await
            .unwrap();
        assert_eq!(history["winner"], winner);
        if winner == "deadline" {
            // Both interrupts and body completion were eligible in this snapshot.
            assert_eq!(
                open()
                    .deliver_interaction(
                        &id,
                        &withdraw,
                        ("review/withdraw", 1),
                        "stop",
                        notice.clone()
                    )
                    .await
                    .unwrap(),
                "superseded"
            );
        }
        if winner != "deadline" {
            assert!(matches!(
                db.workflow_status(&id).await.unwrap(),
                Some(WorkflowStatus::Pending)
            ));
            if winner == "review" {
                tokio::time::sleep(std::time::Duration::from_millis(550)).await;
            }
            assert!(open().dispatch_pending().await.unwrap());
        }
        assert!(
            matches!(db.workflow_status(&id).await.unwrap(),Some(WorkflowStatus::Completed(v)) if v=="Closed")
        );
        assert_eq!(
            open()
                .deliver_interaction(&id, &update, contract, "doc", notice)
                .await
                .unwrap(),
            "consumed"
        );
    }
}
