//! Faults at journal publication exercise genuine PostgreSQL rollback. Each
//! resume opens a fresh pool, discarding the in-memory compensation stack.
use super::*;

async fn accept(db: &PostgresApplication, request: &str, order: &str, quantity: i32) -> String {
    let args = json!({"orderId":order, "sku":"A", "quantity":quantity});
    let Admission::Accepted(id) = db.admit_workflow("fulfill", request, args).await.unwrap() else {
        panic!("expected accepted request")
    };
    id
}

pub(super) async fn history(db: &PostgresApplication, id: &str) -> Json {
    sqlx::query_scalar("SELECT history FROM cohesive.invocations WHERE instance=$1")
        .bind(id)
        .fetch_one(&db.pool)
        .await
        .unwrap()
}

pub(super) async fn result(db: &PostgresApplication, id: &str, token: &str) {
    assert!(matches!(db.workflow_status(id).await.unwrap(),
        Some(WorkflowStatus::Completed(value)) if value == token));
}

async fn stock(db: &PostgresApplication) -> Json {
    db.get("stock", "A").await.unwrap().unwrap()["available"].clone()
}

pub(super) async fn stop_after(db: &PostgresApplication, id: &str, count: usize) {
    macro_rules! guard {
        ($n:literal) => { concat!("ALTER TABLE cohesive.invocations ADD CONSTRAINT interrupt CHECK (jsonb_array_length(history) <= ", stringify!($n), " AND outcome IS NULL) NOT VALID") };
    }
    let sql = match count {
        1 => guard!(1),
        2 => guard!(2),
        3 => guard!(3),
        4 => guard!(4),
        5 => guard!(5),
        6 => guard!(6),
        7 => guard!(7),
        _ => panic!("unknown recovery boundary"),
    };
    sqlx::query(sql).execute(&db.pool).await.unwrap();
    assert!(db.dispatch_pending().await.unwrap_err().contains("23514"));
    sqlx::query("ALTER TABLE cohesive.invocations DROP CONSTRAINT interrupt")
        .execute(&db.pool)
        .await
        .unwrap();
    assert_eq!(history(db, id).await.as_array().unwrap().len(), count);
    assert!(matches!(
        db.workflow_status(id).await.unwrap(),
        Some(WorkflowStatus::Pending)
    ));
}

#[tokio::test]
#[ignore = "uses disposable PostgreSQL in fulfillment/scopes.py"]
async fn live_durable_saga() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let open = || {
        PostgresDeployment::load(&bytes)
            .unwrap()
            .connect(&url)
            .unwrap()
    };
    let mut db = open();
    db.initialize_json(
        &serde_json::to_vec(&json!({
            "orders":[{"id":"closed","status":"Submitted"},{"id":"draft","status":"Draft"},
                      {"id":"manual","status":"Submitted"}],
            "inventory":[{"sku":"A","available":12}], "reservations":[]
        }))
        .unwrap(),
    )
    .await
    .unwrap();
    db.verify().await.unwrap();

    let id = accept(&db, "reverse", "closed", 3).await;
    // Two ordinary reads, reserve, record, refused submission, release
    // line, return stock. Even the final result publication can be lost.
    for count in 2..=7 {
        stop_after(&db, &id, count).await;
        db.pool.close().await;
        db = open();
        assert_eq!(
            stock(&db).await,
            if count == 2 || count == 7 { 12 } else { 9 }
        );
        let line: Option<Json> = sqlx::query_scalar(
            "SELECT body FROM cohesive.entities WHERE key='closed' AND body ? 'released'",
        )
        .fetch_optional(&db.pool)
        .await
        .unwrap();
        assert_eq!(
            line.map(|r| r["released"].clone()),
            (count >= 4).then(|| json!(count >= 6))
        );
        if count == 6 {
            // Drop the worker while the stock correction is waiting on its
            // subject. Its transaction must leave no partial observation.
            let mut blocker = db.pool.begin().await.unwrap();
            sqlx::query("SELECT key FROM cohesive.entities WHERE key='A' FOR UPDATE")
                .execute(&mut *blocker)
                .await
                .unwrap();
            tokio::select! {
                early = db.dispatch_pending() => panic!("expected blocked correction, got {early:?}"),
                () = super::concurrency_tests::blocked(&db.pool,
                    "SELECT EXISTS (SELECT FROM pg_locks WHERE locktype='transactionid' AND NOT granted)") => {}
            }
            blocker.rollback().await.unwrap();
            db.pool.close().await;
            db = open();
            assert_eq!(history(&db, &id).await.as_array().unwrap().len(), count);
            assert_eq!(stock(&db).await, 9);
        }
        if count == 5 {
            // Re-evaluation would now accept submit. Replay must retain the
            // refusal and the correction path chosen before the restart.
            sqlx::query("UPDATE cohesive.entities SET body=jsonb_set(body,'{status}','\"Draft\"'),version=version+1
                WHERE key='closed' AND body ? 'status'").execute(&db.pool).await.unwrap();
            let original = history(&db, &id).await;
            assert_eq!(original[4]["passed"], false);
            for (field, bad) in [
                ("slot", json!(789)),
                ("scope", json!([])),
                ("scope", json!([[99, true]])),
                ("passed", json!(true)),
            ] {
                let mut altered = original.clone();
                altered[4][field] = bad;
                sqlx::query("UPDATE cohesive.invocations SET history=$2 WHERE instance=$1")
                    .bind(&id)
                    .bind(altered)
                    .execute(&db.pool)
                    .await
                    .unwrap();
                assert!(db.dispatch_pending().await.unwrap_err().contains("atomic"));
            }
            sqlx::query("UPDATE cohesive.invocations SET history=$2 WHERE instance=$1")
                .bind(&id)
                .bind(original)
                .execute(&db.pool)
                .await
                .unwrap();
        }
    }
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "OrderRejected").await;
    assert_eq!(accept(&db, "reverse", "closed", 3).await, id);
    assert!(!db.dispatch_pending().await.unwrap());
    let operations: Vec<String> = sqlx::query_scalar(
        "SELECT operation FROM cohesive.receipts WHERE instance=$1 ORDER BY operation",
    )
    .bind(&id)
    .fetch_all(&db.pool)
    .await
    .unwrap();
    assert_eq!(
        operations,
        [
            "fulfillment/record",
            "fulfillment/release",
            "fulfillment/release-line",
            "fulfillment/reserve"
        ]
    );

    // A refused correction fences all earlier dependencies.
    let manual = accept(&db, "escalate", "manual", 2).await;
    stop_after(&db, &manual, 5).await;
    sqlx::query(
        "UPDATE cohesive.entities SET body=jsonb_set(body,'{released}','true'),version=version+1
        WHERE key='manual' AND body ? 'released'",
    )
    .execute(&db.pool)
    .await
    .unwrap();
    stop_after(&db, &manual, 6).await;
    db.pool.close().await;
    let db = open();
    db.dispatch_pending().await.unwrap();
    result(&db, &manual, "ExecutionFailed").await;
    assert_eq!(stock(&db).await, 10);
    assert_eq!(history(&db, &manual).await[5]["passed"], false);

    // An existing line refuses the second block. Only stock is owed.
    let duplicate = accept(&db, "duplicate", "closed", 2).await;
    db.dispatch_pending().await.unwrap();
    result(&db, &duplicate, "ReservationConflict").await;
    assert_eq!(stock(&db).await, 10);
    assert_eq!(history(&db, &duplicate).await.as_array().unwrap().len(), 5);

    let refused = accept(&db, "decline", "draft", 100).await;
    db.dispatch_pending().await.unwrap();
    result(&db, &refused, "InsufficientStock").await;
    assert_eq!(history(&db, &refused).await.as_array().unwrap().len(), 3);
    let success = accept(&db, "done", "draft", 2).await;
    stop_after(&db, &success, 5).await;
    db.pool.close().await;
    let db = open();
    db.dispatch_pending().await.unwrap();
    result(&db, &success, "ReservedAndSubmitted").await;
    assert_eq!(stock(&db).await, 8);
    assert!(!db.dispatch_pending().await.unwrap());
}

#[tokio::test]
#[ignore = "uses disposable PostgreSQL in fulfillment/scopes.py"]
async fn live_durable_blocks() {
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
        &serde_json::to_vec(&json!({
            "orders":[{"id":"closed","status":"Submitted"}],
            "inventory":[{"sku":"A","available":12}], "reservations":[]
        }))
        .unwrap(),
    )
    .await
    .unwrap();
    db.verify().await.unwrap();
    let id = accept(&db, "local", "closed", 3).await;
    stop_after(&db, &id, 2).await;
    assert_eq!(stock(&db).await, 9);
    db.pool.close().await;
    let db = open();
    // The second transaction aborts. Its ordinary rollback handler can
    // commit before its journal append, so replay must reuse its receipt.
    stop_after(&db, &id, 3).await;
    assert_eq!(history(&db, &id).await[2]["passed"], false);
    assert_eq!(stock(&db).await, 12);
    db.pool.close().await;
    let db = open();
    assert!(db.dispatch_pending().await.unwrap());
    result(&db, &id, "OrderRejected").await;
    assert_eq!(stock(&db).await, 12);
    let receipts: i64 =
        sqlx::query_scalar("SELECT count(*) FROM cohesive.receipts WHERE instance=$1")
            .bind(&id)
            .fetch_one(&db.pool)
            .await
            .unwrap();
    assert_eq!(receipts, 2);
}
