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
        sqlx::query_as::<_, (i64, i64, i64)>(
            "SELECT
            (SELECT count(*) FROM cohesive.receipts),
            (SELECT count(*) FROM cohesive.invocations),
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
    assert_eq!(check(db.pool.clone()).await, (0, 0, 3));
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
    assert_eq!(check(db.pool.clone()).await, (0, 0, 3));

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
    assert_eq!(check(db.pool.clone()).await, (0, 0, 3));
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
    assert_eq!(check(db.pool.clone()).await, (3, 1, 6));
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
    assert_eq!(check(db.pool.clone()).await, (3, 1, 6));
    assert_eq!(db.get("stock", "A").await.unwrap().unwrap()["available"], 5);
}
