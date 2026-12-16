//! Deterministic contention on two independent pools. The fixture owns a fresh database.
use super::{
    tests::{load, storage_with_serialized_roots},
    *,
};
use std::time::Duration;
use tokio::time::timeout;

const INVENTORY: &str = "example/inventory";
const LINES: &str = "example/reservation";

#[test]
fn serialized_admission_requires_a_matching_construction() {
    let mut spec = storage_with_serialized_roots(&[INVENTORY, LINES]);
    assert!(load(&spec).is_ok());
    let raw = crate::package(&spec["program"].to_string()).unwrap();
    assert!(
        PostgresApplication::prepare(raw.as_bytes(), "unused")
            .err()
            .unwrap()
            .contains("deployment")
    );
    spec["infrastructure"]["entities"] = json!("optimistic");
    assert!(
        load(&spec)
            .err()
            .unwrap()
            .contains("serializedCommandsUnavailable")
    );
    spec["infrastructure"]["entities"] = json!("exclusiveTurns");
    assert!(
        load(&spec)
            .err()
            .unwrap()
            .contains("exclusiveTurnsUnavailable")
    );
    spec["infrastructure"]["entities"] = json!("keyedTransactions");
    spec["witnesses"].as_array_mut().unwrap().pop();
    assert!(load(&spec).err().unwrap().contains("witness mismatch"));
}

const WAITING_FOR_LOCK: &str =
    "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype='advisory' AND NOT granted)";
const HOLDING_LOCK_AT_PUBLICATION: &str =
    "SELECT EXISTS (SELECT 1 FROM pg_locks a JOIN pg_locks r USING (pid)
     WHERE a.locktype='advisory' AND a.granted AND NOT r.granted
     AND r.relation='cohesive.receipts'::regclass)";

// Wait for an actual blocked backend instead of using sleeps to infer contention.
pub(super) async fn blocked(pool: &PgPool, waiting: &'static str) {
    timeout(Duration::from_secs(4), async {
        while !sqlx::query_scalar::<_, bool>(waiting)
            .fetch_one(pool)
            .await
            .unwrap()
        {
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
    })
    .await
    .expect("expected lock contention was never observed");
}

#[tokio::test]
#[ignore = "uses disposable PostgreSQL in fulfillment/check.py"]
async fn live_serialized_commands() {
    let mut spec = storage_with_serialized_roots(&[INVENTORY, LINES]);
    for (id, components) in [
        (INVENTORY, json!(["identity"])),
        (LINES, json!(["scope", "identity"])),
    ] {
        let subject = spec["witnesses"]
            .as_array()
            .unwrap()
            .iter()
            .map(|w| &w["obligation"]["subject"])
            .find(|s| s["id"] == id)
            .unwrap()
            .clone();
        spec["infrastructure"]["placements"].as_array_mut().unwrap().push(
            json!({"subject":subject,"resource":"primary","independent":[],"components":components}));
    }
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let open = || load(&spec).unwrap().connect(&url).unwrap();
    let first = open();
    let second = open();
    first
        .initialize(
            ["sku", "other"]
                .into_iter()
                .map(|key| {
                    (
                        "stock",
                        key.into(),
                        json!({"sku":key,"partition":"local","available":5}),
                    )
                })
                .collect(),
        )
        .await
        .unwrap();
    second.verify().await.unwrap();

    // The partial document omits orders. Its inventory row must still
    // resolve to the right gate and identity route, not root zero.
    let vectors: Json =
        serde_json::from_str(include_str!("../../plan/import_vectors.json")).unwrap();
    let mut delivery = spec.clone();
    let mut counts = vectors[0][1].clone();
    counts["mode"] = json!("upsert");
    delivery["infrastructure"]["imports"] = json!([counts]);
    let importer = load(&delivery).unwrap().connect(&url).unwrap();
    let mut gate = first.pool.begin().await.unwrap();
    concurrency::lock(&mut gate, first.partition(), INVENTORY, "sku")
        .await
        .unwrap();
    let document = br#"{"counts":[{"code":"sku","counted":5,"incoming":1,"held":1}]}"#;
    let (imported, ()) = tokio::join!(importer.import_json(document), async {
        blocked(&first.pool, WAITING_FOR_LOCK).await;
        gate.rollback().await.unwrap();
    });
    imported.unwrap();
    assert_eq!(
        sqlx::query_scalar::<_, i64>("SELECT version FROM cohesive.entities WHERE key='sku'")
            .fetch_one(&first.pool)
            .await
            .unwrap(),
        1
    );
    let mut moved = spec.clone();
    moved["infrastructure"]["placements"][0]["components"] = json!(["scope", "identity"]);
    assert!(
        load(&moved)
            .unwrap()
            .connect(&url)
            .unwrap()
            .verify()
            .await
            .unwrap_err()
            .contains("deployment mismatch")
    );

    // Observe a role without EXECUTE, then roll back the entire fixture.
    let mut tx = first.pool.begin().await.unwrap();
    sqlx::raw_sql(
        "CREATE ROLE lock_reader;
         REVOKE EXECUTE ON FUNCTION pg_catalog.pg_advisory_xact_lock(bigint) FROM PUBLIC;
         SET LOCAL ROLE lock_reader;",
    )
    .execute(&mut *tx)
    .await
    .unwrap();
    assert!(!Settings::read(&mut tx).await.unwrap().transaction_locks);
    tx.rollback().await.unwrap();

    let take = |id: &'static str, key: &'static str| {
        second.command_once(id, "take", key, json!({"quantity":1}))
    };
    let mut tx = first.pool.begin().await.unwrap();
    concurrency::lock(&mut tx, first.partition(), INVENTORY, "sku")
        .await
        .unwrap();
    let release = async {
        blocked(&first.pool, WAITING_FOR_LOCK).await;
        // The unrelated key progresses while sku is waiting.
        timeout(Duration::from_secs(3), take("other", "other"))
            .await
            .unwrap()
            .unwrap()
            .unwrap();
        // Change the observation while the command waits. A late lock would
        // have decided on 5 and either failed the fence or overwritten 3.
        sqlx::query("UPDATE cohesive.entities SET body=jsonb_set(body,'{available}','3'), version=version+1 WHERE key='sku'")
            .execute(&mut *tx).await.unwrap();
        tx.commit().await.unwrap();
    };
    let (result, ()) = tokio::join!(take("first", "sku"), release);
    let result = result.unwrap().unwrap();
    assert_eq!(result["after"]["available"], 2);
    let (a, b) = tokio::join!(
        first.command_once("same", "take", "sku", json!({"quantity":1})),
        take("same", "sku")
    );
    assert_eq!(a.unwrap().unwrap(), b.unwrap().unwrap());
    assert_eq!(take("first", "sku").await.unwrap().unwrap(), result);
    assert_eq!(
        second.get("stock", "sku").await.unwrap().unwrap()["available"],
        1
    );

    // A receipt SELECT can proceed under SHARE, but INSERT must wait.
    // The publishing backend itself must still hold the advisory lock.
    let mut tx = first.pool.begin().await.unwrap();
    sqlx::query("LOCK TABLE cohesive.receipts IN SHARE MODE")
        .execute(&mut *tx)
        .await
        .unwrap();
    let (published, ()) = tokio::join!(take("publish", "other"), async {
        blocked(&first.pool, HOLDING_LOCK_AT_PUBLICATION).await;
        tx.rollback().await.unwrap();
    });
    assert_eq!(published.unwrap().unwrap()["after"]["available"], 3);

    // The same fence also serializes an absent subject and a rejection.
    let record = |id: &'static str, n: i64| {
        second.command_once(
            id,
            "record",
            "order",
            json!({"orderId":"order","sku":"sku","quantity":n}),
        )
    };
    let mut tx = first.pool.begin().await.unwrap();
    concurrency::lock(&mut tx, first.partition(), LINES, "order")
        .await
        .unwrap();
    let (refusal, ()) = tokio::join!(record("invalid", 0), async {
        blocked(&first.pool, WAITING_FOR_LOCK).await;
        tx.rollback().await.unwrap();
    });
    let refusal = refusal.unwrap().unwrap();
    assert_eq!(refusal["applied"], false);
    assert_eq!(record("valid", 1).await.unwrap().unwrap()["applied"], true);
    assert_eq!(record("invalid", 0).await.unwrap().unwrap(), refusal);

    let physical: Vec<(String, Vec<String>)> =
        sqlx::query_as("SELECT key,route FROM cohesive.entities ORDER BY ordinal")
            .fetch_all(&first.pool)
            .await
            .unwrap();
    assert_eq!(
        physical,
        vec![
            ("sku".into(), vec!["sku".into()]),
            ("other".into(), vec!["other".into()]),
            ("order".into(), vec!["local".into(), "order".into()])
        ]
    );

    // Rollback must release the lock and undo the tentative state change.
    sqlx::query("ALTER TABLE cohesive.receipts ADD CONSTRAINT fault CHECK (instance <> 'fault')")
        .execute(&first.pool)
        .await
        .unwrap();
    assert!(take("fault", "sku").await.unwrap_err().contains("23514"));
    assert_eq!(
        take("last", "sku").await.unwrap().unwrap()["after"]["available"],
        0
    );
}
