//! Exercise the actual Lean deployment. Every observation outside the
//! transaction uses a separate statement on the pool.
use super::tests::load;
use super::*;

#[test]
fn reject_unsupported_scope_combinations() {
    let mut spec = super::tests::storage_with_serialized_roots(&[]);
    spec["program"]["workflows"] = json!([[{"id":"test/atomic","revision":1}, {
        "input":[], "entry":{"return":"Done"}, "outcomes":["Done"], "source":"test",
        "continuations":[], "finalizer":null, "recovery":"ephemeral","atomicIsolation":"snapshot"
    }]]);
    assert!(load(&spec).is_ok());
    let mut locked = super::tests::storage_with_serialized_roots(&["example/inventory"]);
    locked["program"]["workflows"] = spec["program"]["workflows"].clone();
    assert!(
        load(&locked)
            .err()
            .unwrap()
            .contains("snapshotBeforeSubjectLock")
    );
    locked["program"]["workflows"][0][1]["atomicIsolation"] = json!("readCommitted");
    assert!(load(&locked).is_ok());
    let bytes = crate::package(&spec["program"].to_string()).unwrap();
    assert!(
        PostgresApplication::prepare(bytes.as_bytes(), "postgres://localhost/unused")
            .err()
            .unwrap()
            .contains("transaction-capable")
    );
    let program = &mut spec["program"]["workflows"][0][1];
    program["durability"] = json!("required");
    program["recovery"] = json!("continueAttempt");
    assert!(load(&spec).err().unwrap().contains("atomic workflow"));
    spec["program"]["workflows"][0][1]["atomicIsolation"] = json!("dirtyRead");
    assert!(load(&spec).is_err());
}

#[test]
fn lexical_blocks_validate_unreachable_paths_and_handler_edges() {
    let spec = super::tests::storage_with_serialized_roots(&[]);
    let entry = json!({"atomic":["readCommitted","advance",{"return":"Done"}]});
    let build = |flow: Json| {
        let mut spec = spec.clone();
        spec["program"]["workflows"] = json!([[{"id":"test/scopes","revision":1},{
            "input":[],"entry":flow,"outcomes":["Done"],"source":"test",
            "continuations":[],"finalizer":null,"recovery":"ephemeral"
        }]]);
        spec
    };
    assert!(load(&build(entry.clone())).is_ok());
    let mut whole = build(entry.clone());
    whole["program"]["workflows"][0][1]["atomicIsolation"] = json!("readCommitted");
    assert!(load(&whole).is_err());
    let mut durable = build(entry.clone());
    durable["program"]["workflows"][0][1]["durability"] = json!("required");
    durable["program"]["workflows"][0][1]["recovery"] = json!("continueAttempt");
    assert!(load(&durable).is_err());
    for flow in [
        json!({"atomic":["snapshot",entry,{"return":"Done"}]}),
        json!({"atomic":["snapshot","advance","advance"]}),
        json!({"rollback":["Done",entry]}),
        json!({"atomic":["snapshot",{"rollback":["Other",{"return":"Done"}]},{"return":"Done"}]}),
        json!({"atomic":["snapshot",{"rollback":["Done","advance"]},{"return":"Done"}]}),
        json!({"atomic":["snapshot",{"durableCut":{"resume":{"target":"wait"}}},{"return":"Done"}]}),
        json!({"choice":[{"lit":true},entry,{"rollback":["Done",entry]}]}),
    ] {
        assert!(load(&build(flow.clone())).is_err(), "{flow}");
    }
}

#[tokio::test]
#[ignore = "uses disposable PostgreSQL in fulfillment/scopes.py"]
async fn live_lexical_scopes() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let connect = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = connect();
    db.initialize_json(
        &serde_json::to_vec(&json!({
            "orders":[{"id":"closed","status":"Submitted"},{"id":"draft","status":"Draft"},
                      {"id":"fault","status":"Draft"},{"id":"blocked","status":"Draft"}],
            "inventory":[{"sku":"A","available":12}], "reservations":[]
        }))
        .unwrap(),
    )
    .await
    .unwrap();
    db.verify().await.unwrap();
    // The handler must execute outside both transactions, at the session default.
    sqlx::query(
        "ALTER TABLE cohesive.receipts ADD CONSTRAINT isolated CHECK (
        current_setting('transaction_isolation') = CASE operation
          WHEN 'fulfillment/reserve' THEN 'repeatable read'
          WHEN 'fulfillment/release' THEN 'read committed'
          ELSE 'serializable' END)",
    )
    .execute(&db.pool)
    .await
    .unwrap();
    let args = |id: &str| json!({"orderId":id,"sku":"A","quantity":3});
    let receipts = |pool: PgPool, id: &'static str| async move {
        sqlx::query_scalar::<_, String>(
            "SELECT operation FROM cohesive.receipts WHERE instance=$1 ORDER BY step",
        )
        .bind(id)
        .fetch_all(&pool)
        .await
        .unwrap()
    };
    // A rejected submission rolls back the provisional line and runs a
    // compensating command. Replaying the result cannot release stock twice.
    for _ in 0..2 {
        assert_eq!(
            db.workflow("fulfill", "decline", args("closed"))
                .await
                .unwrap(),
            "OrderRejected"
        );
    }
    assert_eq!(
        receipts(db.pool.clone(), "decline").await,
        ["fulfillment/reserve", "fulfillment/release"]
    );
    assert_eq!(
        db.get("stock", "A").await.unwrap().unwrap()["available"],
        12
    );
    assert_eq!(
        sqlx::query_scalar::<_, i64>("SELECT count(*) FROM cohesive.entities WHERE key='closed'")
            .fetch_one(&db.pool)
            .await
            .unwrap(),
        1
    );

    // A fault in the second block leaves the first committed. The handler
    // is for a domain decline only. An incomplete prefix cannot be rerun.
    sqlx::query("ALTER TABLE cohesive.receipts ADD CONSTRAINT broken CHECK (instance <> 'broken' OR operation <> 'orders/submit')")
        .execute(&db.pool).await.unwrap();
    assert!(
        db.workflow("fulfill", "broken", args("fault"))
            .await
            .unwrap_err()
            .contains("23514")
    );
    assert_eq!(
        receipts(db.pool.clone(), "broken").await,
        ["fulfillment/reserve"]
    );
    assert_eq!(db.get("stock", "A").await.unwrap().unwrap()["available"], 9);
    assert_eq!(
        db.get("order", "fault").await.unwrap().unwrap()["status"],
        "Draft"
    );
    assert!(
        db.workflow("fulfill", "broken", args("fault"))
            .await
            .unwrap_err()
            .contains("incomplete")
    );

    let mut blocker = db.pool.begin().await.unwrap();
    sqlx::query("SELECT key FROM cohesive.entities WHERE key='blocked' FOR UPDATE")
        .execute(&mut *blocker)
        .await
        .unwrap();
    tokio::select! {
        early = db.workflow("fulfill","cancel",args("blocked")) => panic!("unexpected completion: {early:?}"),
        () = super::concurrency_tests::blocked(&db.pool,
            "SELECT EXISTS (SELECT FROM pg_locks WHERE locktype='transactionid' AND NOT granted)") => {}
    }
    blocker.rollback().await.unwrap();
    assert_eq!(
        receipts(db.pool.clone(), "cancel").await,
        ["fulfillment/reserve"]
    );
    assert_eq!(db.get("stock", "A").await.unwrap().unwrap()["available"], 6);
    assert_eq!(
        sqlx::query_scalar::<_, i64>(
            "SELECT count(*) FROM cohesive.entities WHERE key IN ('blocked','fault')"
        )
        .fetch_one(&db.pool)
        .await
        .unwrap(),
        2
    );
    assert_eq!(
        db.workflow("fulfill", "ok", args("draft")).await.unwrap(),
        "ReservedAndSubmitted"
    );
    db.pool.close().await;
    let db = connect();
    assert_eq!(
        db.workflow("fulfill", "ok", args("draft")).await.unwrap(),
        "ReservedAndSubmitted"
    );
    assert_eq!(
        receipts(db.pool.clone(), "ok").await,
        ["fulfillment/reserve", "fulfillment/record", "orders/submit"]
    );
    assert_eq!(db.get("stock", "A").await.unwrap().unwrap()["available"], 3);
    let zero = json!({"orderId":"draft","sku":"A","quantity":0});
    assert_eq!(
        db.workflow("fulfill", "zero", zero).await.unwrap(),
        "InvalidQuantity"
    );
    assert!(receipts(db.pool.clone(), "zero").await.is_empty());
    let too_many = json!({"orderId":"draft","sku":"A","quantity":9});
    assert_eq!(
        db.workflow("fulfill", "abort", too_many).await.unwrap(),
        "InsufficientStock"
    );
    assert!(receipts(db.pool.clone(), "abort").await.is_empty());
}

#[tokio::test]
#[ignore = "uses disposable PostgreSQL in fulfillment/scopes.py"]
async fn live_atomic_process() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let connect = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let db = connect();
    let seed = json!({
        "orders":[{"id":"closed","status":"Submitted"},{"id":"draft","status":"Draft"}],
        "inventory":[{"sku":"A","available":8}], "reservations":[]
    });
    db.initialize_json(&serde_json::to_vec(&seed).unwrap())
        .await
        .unwrap();
    db.verify().await.unwrap();
    let args = |id: &str| json!({"orderId":id,"sku":"A","quantity":3});
    let check = |pool: PgPool| async move {
        sqlx::query_as::<_, (i64, i64, i64, i64, i64)>(
            "SELECT
            (SELECT count(*) FROM cohesive.receipts),
            (SELECT count(*) FROM cohesive.invocations),
            (SELECT count(*) FROM cohesive.stream_events),
            (SELECT count(*) FROM cohesive.stream_pending),
            (SELECT sum(version)::bigint FROM cohesive.entities)",
        )
        .fetch_one(&pool)
        .await
        .unwrap()
    };
    // The first command changes stock. The second refuses a submitted order.
    // The authored failure still has a typed result, with no retained claim.
    assert_eq!(
        db.workflow("fulfill", "trial", args("closed"))
            .await
            .unwrap(),
        "OrderRejected"
    );
    assert_eq!(check(db.pool.clone()).await, (0, 0, 0, 0, 3));
    assert_eq!(db.get("stock", "A").await.unwrap().unwrap()["available"], 8);

    // Block submission after a provisional stock reservation. Drop the
    // execution future only once PostgreSQL has reported lock contention.
    // Reusing this instance below also checks that cancellation releases it.
    let mut blocker = db.pool.begin().await.unwrap();
    sqlx::query("SELECT key FROM cohesive.entities WHERE key='draft' FOR UPDATE")
        .execute(&mut *blocker)
        .await
        .unwrap();
    tokio::select! {
        early = db.workflow("fulfill","trial",args("draft")) => panic!("unexpected completion: {early:?}"),
        () = super::concurrency_tests::blocked(&db.pool,
            "SELECT EXISTS (SELECT FROM pg_locks WHERE locktype='transactionid' AND NOT granted)") => {}
    }
    blocker.rollback().await.unwrap();
    assert_eq!(check(db.pool.clone()).await, (0, 0, 0, 0, 3));

    // Force a database failure after every operation and both reads.
    sqlx::query("ALTER TABLE cohesive.invocations ADD CONSTRAINT broken CHECK (outcome IS NULL)")
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(
        db.workflow("fulfill", "trial", args("draft"))
            .await
            .unwrap_err()
            .contains("23514")
    );
    assert_eq!(check(db.pool.clone()).await, (0, 0, 0, 0, 3));
    sqlx::query("ALTER TABLE cohesive.invocations DROP CONSTRAINT broken")
        .execute(&db.pool)
        .await
        .unwrap();
    sqlx::query("ALTER TABLE cohesive.receipts ADD CONSTRAINT isolated CHECK (current_setting('transaction_isolation')='serializable')")
        .execute(&db.pool).await.unwrap();

    // The workflow can only succeed if its point read sees the provisional
    // creation and its catalog scan sees the provisional status change.
    assert_eq!(
        db.workflow("fulfill", "trial", args("draft"))
            .await
            .unwrap(),
        "ReservedAndSubmitted"
    );
    assert_eq!(check(db.pool.clone()).await, (3, 1, 1, 1, 6));
    db.pool.close().await;
    let db = connect();
    assert_eq!(
        db.workflow("fulfill", "trial", args("draft"))
            .await
            .unwrap(),
        "ReservedAndSubmitted"
    );
    assert!(
        db.workflow("fulfill", "trial", args("closed"))
            .await
            .unwrap_err()
            .contains("different intent")
    );
    assert_eq!(check(db.pool.clone()).await, (3, 1, 1, 1, 6));
    assert_eq!(db.get("stock", "A").await.unwrap().unwrap()["available"], 5);
}
