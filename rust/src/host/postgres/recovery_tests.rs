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
