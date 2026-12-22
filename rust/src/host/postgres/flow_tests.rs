//! Exercise actual Lean deployment exports against fresh, isolated stores.
use super::{tests::load, *};

#[tokio::test]
#[ignore = "requires disposable PostgreSQL from fulfillment/check.py"]
async fn live_relational_flows() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let mut spec: Json = serde_json::from_slice(&bytes).unwrap();
    spec["infrastructure"]["admission"]["capacity"] = json!(2);
    let connect = || load(&spec).unwrap().connect(&url).unwrap();
    let db = connect();
    db.initialize_json(
        br#"{
        "orders": [], "reservations": [],
        "inventory": [{"sku":"sku","available":20},{"sku":"NONSTOCK","available":2},
                      {"sku":"other","available":1}],
        "planning": [{"sku":"sku"},{"sku":"other"}]
    }"#,
    )
    .await
    .unwrap();
    db.verify().await.unwrap();
    for (path, invalid) in [
        ("/0/operation/revision", json!(2)),
        ("/0/key", json!("units")),
        ("/0/stream/published/1", Json::Null),
        ("/0/computation/profile", json!("unknown")),
        ("/0/computation/target", json!(["restock/classify", 1])),
        ("/0/computation/target/revision", json!(0)),
        ("/0/computation/output/0/1", json!("flag")),
        ("/0/computation/body/predicate", json!({"lit":1})),
        (
            "/0/computation/body/columns/1/1",
            json!({"command":"quantity"}),
        ),
        ("/0/arguments/0/1", json!({"entity":"quantity"})),
        ("/0/requires/settlement", json!("admissionOnce")),
        ("/1/requires/settlement", json!("commandOnce")),
        ("/0/realization/connection", json!("other")),
        ("/0/realization/variant/evidence/revision", json!(99)),
        (
            "/0/realization/variant/facilities",
            json!(["reliableRetry"]),
        ),
        (
            "/1/realization/variant",
            serde_json::from_str(infra::RETAINED_COMMANDS).unwrap(),
        ),
        ("/0/execution/batchSize", json!(0)),
        ("/0/execution/batchSize", json!(infra::FLOW_BATCH_LIMIT + 1)),
        ("/0/execution/idleMs", json!(0)),
        ("/0/execution/retryMs", json!(0)),
        ("/0/execution/maxRetryMs", json!(24)),
        (
            "/1/execution/maxRetryMs",
            json!(infra::FLOW_DELAY_LIMIT + 1),
        ),
        ("/1/requires/ordering", json!("total")),
        ("/1/requires/delivery", json!("protocolExactlyOnce")),
        ("/1/requires/delivery", json!("bestEffort")),
        ("/1/requires/recovery", json!({"replay":1})),
    ] {
        let mut bad = spec.clone();
        *bad["flows"].pointer_mut(path).unwrap() = invalid;
        assert!(load(&bad).is_err(), "{path}");
    }
    let mut conflicting = spec.clone();
    conflicting["flows"][1]["computation"]["target"] =
        spec["flows"][0]["computation"]["target"].clone();
    assert!(
        load(&conflicting)
            .err()
            .unwrap()
            .contains("conflicting computation")
    );
    let mut cycle = spec.clone();
    cycle["flows"][0]["operation"] = spec["flows"][0]["stream"]["published"][1].clone();
    cycle["flows"][0]["arguments"] = json!([["quantity",{"entity":"units"}]]);
    assert!(load(&cycle).err().unwrap().contains("feedback"));
    let mut changed = spec.clone();
    changed["flows"][0]["computation"]["body"]["predicate"] = json!({"lit":true});
    assert!(
        load(&changed)
            .unwrap()
            .connect(&url)
            .unwrap()
            .verify()
            .await
            .is_err()
    );

    db.command_once("skip", "take", "NONSTOCK", json!({"quantity":1}))
        .await
        .unwrap()
        .unwrap();
    db.deliver(0).await.unwrap();
    assert_eq!(
        sqlx::query_scalar::<_, Json>("SELECT flow_result FROM cohesive.stream_receipts")
            .fetch_one(&db.pool)
            .await
            .unwrap(),
        json!("filtered")
    );

    let take = async |db: &PostgresApplication, id: &str| {
        db.command_once(id, "take", "sku", json!({"quantity":10}))
            .await
            .unwrap()
            .unwrap()
    };
    take(&db, "a").await;
    take(&db, "b").await;
    // Stop after the target write but before the subscriber can settle.
    sqlx::query("ALTER TABLE cohesive.stream_receipts ADD CONSTRAINT fault CHECK (flow_result IS NULL) NOT VALID")
        .execute(&db.pool).await.unwrap();
    for i in [0, 1] {
        assert!(db.deliver(i).await.unwrap_err().contains("23514"));
    }
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
        0
    );
    assert!(!db.dispatch_pending().await.unwrap());
    sqlx::query("ALTER TABLE cohesive.stream_receipts DROP CONSTRAINT fault")
        .execute(&db.pool)
        .await
        .unwrap();
    // A BEFORE trigger can suppress a write without raising a SQL error.
    // Neither an application effect nor a workflow admission may escape.
    sqlx::query("CREATE FUNCTION cohesive.suppress() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END'")
        .execute(&db.pool).await.unwrap();
    for (table, event, failure) in [
        ("stream_receipts", "INSERT", "flow receipt was not recorded"),
        (
            "stream_pending",
            "DELETE",
            "flow occurrence was not dequeued",
        ),
    ] {
        sqlx::query(sqlx::AssertSqlSafe(format!("CREATE TRIGGER fault BEFORE {event} ON cohesive.{table} FOR EACH ROW EXECUTE FUNCTION cohesive.suppress()")))
            .execute(&db.pool).await.unwrap();
        for slot in [0, 1] {
            assert_eq!(db.deliver(slot).await.unwrap_err(), failure);
        }
        assert_eq!(
            db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
            0
        );
        assert!(!db.dispatch_pending().await.unwrap());
        sqlx::query(sqlx::AssertSqlSafe(format!(
            "DROP TRIGGER fault ON cohesive.{table}"
        )))
        .execute(&db.pool)
        .await
        .unwrap();
    }
    db.pool.close().await;
    // The changed artifact keeps the same scoped delivery identities and
    // reopens live pending rows. A changed predicate above failed the pin.
    let mut tuned = spec.clone();
    tuned["flows"][0]["execution"]["batchSize"] = json!(1);
    tuned["flows"][1]["execution"]["maxRetryMs"] = json!(500);
    let db = load(&tuned).unwrap().connect(&url).unwrap();
    db.verify().await.unwrap();
    let (a, b) = tokio::join!(db.deliver(0), db.deliver(0));
    assert!(a.unwrap() && b.unwrap());
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap(),
        json!({"lastUnits":10,"bulk":true,"requested":false})
    );
    assert!(db.deliver(1).await.unwrap());
    // Restart between durable admission and the first workflow step.
    db.pool.close().await;
    let db = connect();
    db.verify().await.unwrap();
    take(&db, "b").await;
    assert!(db.dispatch_pending().await.unwrap());
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["requested"],
        true
    );
    let replay = "INSERT INTO cohesive.stream_pending SELECT stream,id,subscriber FROM cohesive.stream_receipts";
    sqlx::query(replay).execute(&db.pool).await.unwrap();
    for i in [0, 1] {
        while db.deliver(i).await.unwrap() {}
    }
    assert!(!db.dispatch_pending().await.unwrap());
    let totals: (i64, i64, i64, i64) = sqlx::query_as(
        "SELECT (SELECT count(*) FROM cohesive.stream_receipts),
         (SELECT count(*) FROM cohesive.receipts WHERE step=-4),
         (SELECT count(*) FROM cohesive.invocations),
         (SELECT version FROM cohesive.entities WHERE root='restock/demand' AND key='sku')",
    )
    .fetch_one(&db.pool)
    .await
    .unwrap();
    assert_eq!(totals, (4, 2, 1, 4));
    // The two subscribers progress independently. Completing the workflow
    // first makes the sample a conclusive domain refusal.
    db.command_once("remaining", "take", "other", json!({"quantity":1}))
        .await
        .unwrap()
        .unwrap();
    assert!(db.deliver(1).await.unwrap());
    assert!(db.dispatch_pending().await.unwrap());
    assert!(db.deliver(0).await.unwrap());
    let rejection: Json = sqlx::query_scalar(
        "SELECT flow_result FROM cohesive.stream_receipts
        JOIN cohesive.stream_events USING(stream,id) WHERE instance='remaining' AND ordinal=1",
    )
    .fetch_one(&db.pool)
    .await
    .unwrap();
    assert_eq!(rejection["applied"], false);
    assert_eq!(
        db.get("demand", "other").await.unwrap().unwrap()["lastUnits"],
        0
    );
    // Exhaustion cannot be interpreted as an accepted workflow. A sibling
    // with a false predicate still settles. Completed admissions stay pinned.
    db.command_once("full", "take", "NONSTOCK", json!({"quantity":1}))
        .await
        .unwrap()
        .unwrap();
    assert!(
        db.deliver(1)
            .await
            .unwrap_err()
            .contains("capacity exhausted")
    );
    assert!(db.deliver(0).await.unwrap());
    let held: i64 = sqlx::query_scalar("SELECT count(*) FROM cohesive.stream_pending")
        .fetch_one(&db.pool)
        .await
        .unwrap();
    assert_eq!(held, 1);

    sqlx::query(
        "UPDATE cohesive.stream_events SET captured_us=captured_us+1 WHERE instance='skip'",
    )
    .execute(&db.pool)
    .await
    .unwrap();
    sqlx::query(replay).execute(&db.pool).await.unwrap();
    assert!(
        db.deliver(0)
            .await
            .unwrap_err()
            .contains("conflicting flow replay")
    );
    assert!(db.deliver(1).await.unwrap());

    // Exceed both former lifetime limits in one subscriber. An occurrence
    // arriving after headers must only be visible in the next snapshot.
    use futures_util::StreamExt;
    let read = || changes::read_receipts(&db.pool, "history");
    let collect = |body| axum::body::to_bytes(body, 32 * 1024 * 1024);
    assert_eq!(collect(read().await.unwrap()).await.unwrap(), "[]");
    let append = |count: i32| {
        sqlx::query(
            "WITH added AS (
            INSERT INTO cohesive.stream_events(stream,payload)
            SELECT 'source',jsonb_build_object('n',n,'data',repeat('x',850))
            FROM generate_series(1,$1) n ORDER BY n RETURNING stream,id
        ) INSERT INTO cohesive.stream_receipts(subscriber,stream,id)
          SELECT 'history',stream,id FROM added",
        )
        .bind(count)
        .execute(&db.pool)
    };
    append(20_001).await.unwrap();
    let mut chunks = read().await.unwrap().into_data_stream();
    append(1).await.unwrap();
    let mut bytes = Vec::new();
    while let Some(chunk) = chunks.next().await {
        let chunk = chunk.unwrap();
        assert!(chunk.len() < 67_000);
        bytes.extend_from_slice(&chunk);
    }
    assert!(bytes.len() > 16 * 1024 * 1024);
    let events: Vec<Json> = serde_json::from_slice(&bytes).unwrap();
    assert_eq!(events.len(), 20_001);
    let mut last = 0;
    for (i, event) in events.iter().enumerate() {
        let id: i64 = event["id"].as_str().unwrap().parse().unwrap();
        assert!(id > last);
        assert_eq!(event["n"], i + 1);
        last = id;
    }
    let next = collect(read().await.unwrap()).await.unwrap();
    assert!(next.starts_with(&bytes[..bytes.len() - 1]) && next.len() > bytes.len());
}

#[tokio::test]
#[ignore = "requires disposable PostgreSQL from fulfillment/check.py"]
async fn live_change_flow() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let spec: Json = serde_json::from_slice(&bytes).unwrap();
    let inherited = spec["infrastructure"]["outboxes"].is_array();
    let connect = || load(&spec).unwrap().connect(&url).unwrap();
    let db = connect();
    sqlx::raw_sql("CREATE TABLE public.picking_line(id text PRIMARY KEY, order_id text NOT NULL, sku text NOT NULL, quantity bigint NOT NULL);
       CREATE TABLE public.warehouse_line_events(event_id bigint PRIMARY KEY,previous_line jsonb,current_line jsonb);
       INSERT INTO public.picking_line VALUES ('L','old','A',2);")
        .execute(&db.pool).await.unwrap();
    db.initialize(vec![]).await.unwrap();
    db.verify().await.unwrap();
    let write = if inherited {
        r#"INSERT INTO public.warehouse_line_events VALUES
          (10,'{"order_id":"old"}','{"id":"L","order_id":"old"}'),
          (12,'{"order_id":"old"}','{"id":"L","order_id":"new"}')"#
    } else {
        "UPDATE public.picking_line SET quantity=3; UPDATE public.picking_line SET order_id='new'"
    };
    sqlx::raw_sql(write).execute(&db.pool).await.unwrap();
    if inherited {
        // The first image is unchanged. A one-row capture page must not
        // consume the second change until after this host restarts.
        assert!(db.deliver(0).await.unwrap());
        let counts: (i64, i64) = sqlx::query_as(
            "SELECT (SELECT count(*) FROM cohesive.stream_seen),
                    (SELECT count(*) FROM cohesive.stream_pending)",
        )
        .fetch_one(&db.pool)
        .await
        .unwrap();
        assert_eq!(counts, (1, 0));
    }
    db.pool.close().await;
    // A private workflow must run without a workflow HTTP route. Exercise
    // actual stream polling and the durable dispatch worker on restart.
    let db = std::sync::Arc::new(connect());
    db.verify().await.unwrap();
    let _router = db.http_router::<()>().await.unwrap();
    for _ in 0..100 {
        if let Some((input, outcome)) = sqlx::query_as::<_, (Json, String)>(
            "SELECT input,outcome FROM cohesive.invocations WHERE outcome IS NOT NULL",
        )
        .fetch_optional(&db.pool)
        .await
        .unwrap()
        {
            assert_eq!(input, json!({"orderId":"new"}));
            assert_eq!(outcome, "OrderMissing");
            let counts: (i64, i64, i64) = sqlx::query_as(
                "SELECT (SELECT count(*) FROM cohesive.stream_receipts),
                        (SELECT count(*) FROM cohesive.stream_pending),
                        (SELECT count(*) FROM cohesive.invocations)",
            )
            .fetch_one(&db.pool)
            .await
            .unwrap();
            assert_eq!(counts, (1, 0, 1));
            return;
        }
        tokio::time::sleep(std::time::Duration::from_millis(50)).await;
    }
    panic!("private workflow was not recovered");
}

#[tokio::test]
#[ignore = "requires disposable PostgreSQL from fulfillment/check.py"]
async fn live_keyed_scan() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let spec: Json = serde_json::from_slice(&bytes).unwrap();
    let mut unsupported = spec.clone();
    unsupported["flows"][0]["realization"]["variant"] =
        serde_json::from_str(infra::RETAINED_VARIANT).unwrap();
    assert!(
        load(&unsupported)
            .err()
            .unwrap()
            .contains("channel or evidence mismatch")
    );
    let connect = || load(&spec).unwrap().connect(&url).unwrap();
    let db = connect();
    db.initialize_json(
        br#"{
        "orders": [], "reservations": [],
        "inventory": [{"sku":"sku","available":20},{"sku":"other","available":20}],
        "planning": [{"sku":"sku"},{"sku":"other"}]
    }"#,
    )
    .await
    .unwrap();
    db.verify().await.unwrap();
    let totals = async |db: &PostgresApplication| {
        sqlx::query_scalar::<_, i64>(
            "SELECT (checkpoint->'state'->>'units')::bigint FROM cohesive.flow_cells
             ORDER BY subscriber,checkpoint->>'key'",
        )
        .fetch_all(&db.pool)
        .await
        .unwrap()
    };
    for (id, sku, quantity) in [
        ("first", "sku", 6),
        ("second", "other", 9),
        ("third", "sku", 4),
    ] {
        db.command_once(id, "take", sku, json!({"quantity":quantity}))
            .await
            .unwrap()
            .unwrap();
    }
    // Two workers can claim the same subscription. Its lock serializes the fold.
    let (left, right) = tokio::join!(db.deliver(0), db.deliver(0));
    assert!(left.unwrap() && right.unwrap());
    assert_eq!(totals(&db).await, [9, 6]);
    assert!(db.deliver(1).await.unwrap());
    assert_eq!(totals(&db).await, [6, 9, 6]);
    // Fail after computing the new total and mutating the destination.
    sqlx::query("ALTER TABLE cohesive.stream_receipts ADD CONSTRAINT fault CHECK (flow_result IS NULL) NOT VALID")
        .execute(&db.pool).await.unwrap();
    assert!(db.deliver(0).await.unwrap_err().contains("23514"));
    assert_eq!(totals(&db).await, [6, 9, 6]);
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
        0
    );
    sqlx::query("ALTER TABLE cohesive.stream_receipts DROP CONSTRAINT fault")
        .execute(&db.pool)
        .await
        .unwrap();
    db.pool.close().await;

    let db = connect();
    db.verify().await.unwrap();
    assert!(db.deliver(0).await.unwrap());
    assert_eq!(totals(&db).await, [6, 9, 10]);
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
        10
    );
    // Lose acknowledgements for all three steps, including the filtered rows.
    sqlx::query("INSERT INTO cohesive.stream_pending SELECT stream,id,subscriber FROM cohesive.stream_receipts")
        .execute(&db.pool).await.unwrap();
    while db.deliver(0).await.unwrap() {}
    assert_eq!(totals(&db).await, [6, 9, 10]);
    assert!(db.deliver(1).await.unwrap());
    assert_eq!(totals(&db).await, [6, 9, 10]); // sibling's replay
    assert!(db.deliver(1).await.unwrap());
    assert_eq!(totals(&db).await, [9, 6, 9, 10]); // other key
    // A malformed prior must stop progress, never fall back to the seed.
    sqlx::query(
        "UPDATE cohesive.flow_cells SET checkpoint=checkpoint-'state'
                 WHERE subscriber='restock/sibling' AND checkpoint->>'key'='sku'",
    )
    .execute(&db.pool)
    .await
    .unwrap();
    assert!(db.deliver(1).await.unwrap_err().contains("checkpoint"));
    let held: i64 = sqlx::query_scalar("SELECT count(*) FROM cohesive.stream_pending")
        .fetch_one(&db.pool)
        .await
        .unwrap();
    assert_eq!(held, 1);
    let mut drift = spec.clone();
    for flow in drift["flows"].as_array_mut().unwrap() {
        flow["computation"]["scan"]["initial"][1] = json!(1);
    }
    assert!(
        load(&drift)
            .unwrap()
            .connect(&url)
            .unwrap()
            .verify()
            .await
            .is_err()
    );
    // Even a filtered receipt must keep its cell from reverting to the seed.
    let deletion = sqlx::query("DELETE FROM cohesive.flow_cells WHERE checkpoint->>'key'='other'")
        .execute(&db.pool)
        .await
        .unwrap_err();
    assert_eq!(
        deletion.as_database_error().unwrap().code().as_deref(),
        Some("23503")
    );
    sqlx::query("ALTER TABLE cohesive.stream_receipts DROP CONSTRAINT retained_scan_cell")
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(
        db.verify()
            .await
            .unwrap_err()
            .contains("checkpoint constraint")
    );
    sqlx::query("ALTER TABLE cohesive.flow_cells SET UNLOGGED")
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(db.verify().await.unwrap_err().contains("flow_cells"));
}

#[tokio::test]
#[ignore = "requires disposable PostgreSQL from fulfillment/check.py"]
async fn live_event_windows() {
    const PRIMARY: &str = "restock/minutes";
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let spec: Json = serde_json::from_slice(&bytes).unwrap();
    let mut unsupported = spec.clone();
    unsupported["flows"][0]["realization"]["variant"] =
        serde_json::from_str(infra::SCAN_VARIANT).unwrap();
    assert!(
        load(&unsupported)
            .err()
            .unwrap()
            .contains("channel or evidence mismatch")
    );
    let connect = || load(&spec).unwrap().connect(&url).unwrap();
    let db = connect();
    db.initialize_json(
        br#"{
        "orders": [], "reservations": [],
        "inventory": [{"sku":"sku","available":100},{"sku":"other","available":100}],
        "planning": [{"sku":"sku"},{"sku":"other"}]
    }"#,
    )
    .await
    .unwrap();
    db.verify().await.unwrap();
    let counts = async |db: &PostgresApplication| {
        sqlx::query_as::<_, (i64, i64, i64, i64)>(
            "SELECT (SELECT count(*) FROM cohesive.flow_cells WHERE subscriber=$1),
                    (SELECT count(*) FROM cohesive.flow_cells WHERE subscriber<>$1),
                    count(scan_cell), count(*) FILTER (WHERE flow_result->>'result'='late')
             FROM cohesive.stream_receipts WHERE subscriber=$1",
        )
        .bind(PRIMARY)
        .fetch_one(&db.pool)
        .await
        .unwrap()
    };
    let reserve =
        async |db: &PostgresApplication, id: &str, sku: &str, quantity: i64, time: i64| {
            db.command_once(
                id,
                "takeAt",
                sku,
                json!({"quantity":quantity, "occurredMs":time}),
            )
            .await
            .unwrap()
            .unwrap();
        };
    reserve(&db, "first", "sku", 6, 59999).await;
    assert!(
        db.advance_watermark(PRIMARY, 65000)
            .await
            .unwrap_err()
            .contains("pending")
    );
    reserve(&db, "second", "sku", 7, 60000).await;
    reserve(&db, "third", "other", 4, 0).await;
    while db.deliver(0).await.unwrap() {}
    while db.deliver(1).await.unwrap() {}
    assert_eq!(db.advance_watermark(PRIMARY, 64999).await.unwrap(), 0);
    reserve(&db, "delayed", "sku", 4, 59000).await;
    assert!(db.deliver(0).await.unwrap());
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
        10
    );
    assert_eq!(counts(&db).await, (3, 3, 4, 0));

    // A corrupted open checkpoint must not be retired as an earlier bucket.
    let move_start = async |from: i64, to: i64| {
        let result = sqlx::query(
            "UPDATE cohesive.flow_cells SET checkpoint=jsonb_set(checkpoint,'{startMs}',to_jsonb($3::bigint))
             WHERE subscriber=$1 AND (checkpoint->>'startMs')::bigint=$2"
        ).bind(PRIMARY).bind(from).bind(to).execute(&db.pool).await.unwrap();
        assert_eq!(result.rows_affected(), 1);
    };
    move_start(60000, 1).await;
    assert!(
        db.advance_watermark(PRIMARY, 65001)
            .await
            .unwrap_err()
            .contains("23503")
    );
    assert_eq!(counts(&db).await, (3, 3, 4, 0));
    move_start(1, 60000).await;

    // Fail the final progress write after detaching the receipts and deleting cells.
    sqlx::query("ALTER TABLE cohesive.consumer_control ADD CONSTRAINT fault CHECK (watermark_ms < 65000) NOT VALID")
        .execute(&db.pool).await.unwrap();
    assert!(
        db.advance_watermark(PRIMARY, 65000)
            .await
            .unwrap_err()
            .contains("23514")
    );
    assert_eq!(counts(&db).await, (3, 3, 4, 0));
    sqlx::query("ALTER TABLE cohesive.consumer_control DROP CONSTRAINT fault")
        .execute(&db.pool)
        .await
        .unwrap();
    let (a, b) = tokio::join!(
        db.advance_watermark(PRIMARY, 65000),
        db.advance_watermark(PRIMARY, 65000)
    );
    assert_eq!(a.unwrap() + b.unwrap(), 2);
    assert_eq!(counts(&db).await, (1, 3, 1, 0));
    db.pool.close().await;

    let db = connect();
    db.verify().await.unwrap();
    assert!(db.advance_watermark(PRIMARY, 64999).await.is_err());
    // Replaying an exact occurrence after retirement must preserve its outcome.
    sqlx::query("INSERT INTO cohesive.stream_pending SELECT stream,id,subscriber FROM cohesive.stream_receipts WHERE subscriber=$1")
        .bind(PRIMARY).execute(&db.pool).await.unwrap();
    while db.deliver(0).await.unwrap() {}
    assert_eq!(counts(&db).await, (1, 3, 1, 0));
    reserve(&db, "late", "sku", 11, 1).await;
    assert!(db.deliver(0).await.unwrap());
    assert_eq!(counts(&db).await, (1, 3, 1, 1));
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
        10
    );
    reserve(&db, "next", "sku", 4, 60001).await;
    assert!(db.deliver(0).await.unwrap());
    assert_eq!(
        db.get("demand", "sku").await.unwrap().unwrap()["lastUnits"],
        11
    );
    assert_eq!(db.advance_watermark(PRIMARY, 125000).await.unwrap(), 1);
    assert_eq!(counts(&db).await, (0, 3, 0, 1));
}
