//! Compare each committed prefix with the Lean trace and a freshly loaded driver.
use super::*;
use std::{env, fs, path::PathBuf};

fn fixture(name: &str) -> Vec<u8> {
    fs::read(PathBuf::from(env::var("SCHEDULE_FIXTURES").unwrap()).join(name)).unwrap()
}

fn driver(pool: &PgPool) -> PostgresSchedule {
    PostgresSchedule::new(
        pool.clone(),
        Schedule::load(&fixture("shipping.cohesive")).unwrap(),
    )
}

fn input(pin: &str, id: &str, action: Value) -> Vec<u8> {
    serde_json::to_vec(&json!({"revision":pin,"record":{"id":id,"action":action}})).unwrap()
}

fn start(pin: &str, due: i64) -> Vec<u8> {
    input(pin, "begin", json!({"start":{"order":"42","dueAt":due}}))
}

fn signal(pin: &str, m: &Value) -> Vec<u8> {
    input(
        pin,
        "delivery",
        json!({"delivered":{"contract":m["signal"],"at":100}}),
    )
}

async fn claim(d: &PostgresSchedule) -> i64 {
    d.claim(30000).await.unwrap().unwrap()["fence"]
        .as_i64()
        .unwrap()
}

// A new OS process receives the expected reply only for comparison. It must
// reconstruct the state from the artifact and the committed PostgreSQL row.
fn restart(status: &Value) {
    let result = std::process::Command::new(env::current_exe().unwrap())
        .args([
            "--ignored",
            "--exact",
            "host::scheduled::tests::inspect_prefix",
        ])
        .env("SCHEDULE_EXPECTED", status.to_string())
        .output()
        .unwrap();
    assert!(
        result.status.success() && String::from_utf8_lossy(&result.stdout).contains("1 passed"),
        "restart failed: {} {}",
        String::from_utf8_lossy(&result.stdout),
        String::from_utf8_lossy(&result.stderr)
    );
}

#[tokio::test]
#[ignore = "child of live_schedule"]
async fn inspect_prefix() {
    let url = env::var("SCHEDULE_DATABASE_URL").unwrap();
    let db = PgPool::connect(&url).await.unwrap();
    let expected: Value = serde_json::from_str(&env::var("SCHEDULE_EXPECTED").unwrap()).unwrap();
    let id = expected["instance"].as_str().unwrap();
    assert_eq!(driver(&db).deliver(id, b"null").await.unwrap(), expected);
}

#[tokio::test]
#[ignore = "requires disposable PostgreSQL and compiled Lean traces, see SCHEDULE.md"]
async fn live_schedule() {
    let url = env::var("SCHEDULE_DATABASE_URL").unwrap();
    let a = PgPool::connect(&url).await.unwrap();
    let b = PgPool::connect(&url).await.unwrap();
    PostgresSchedule::install(&a).await.unwrap();
    let doc: Value = serde_json::from_slice(&fixture("shipping.cohesive")).unwrap();
    let pin = doc["sha256"].as_str().unwrap();
    let m = &doc["model"];
    let accept = json!({"settle":{"case":m["accept"],"receipt":"receipt-42"}}).to_string();
    let traces: Vec<(Vec<String>, Vec<String>)> =
        serde_json::from_slice(&fixture("traces.json")).unwrap();
    assert!(!traces.is_empty());
    for (n, (events, phases)) in traces.iter().enumerate() {
        let id = format!("trace{n}");
        let d = driver(&a);
        let mut status = d.deliver(&id, &start(pin, 100)).await.unwrap();
        restart(&status);
        assert_eq!(phases.len(), events.len() + 1);
        for (i, event) in events.iter().enumerate() {
            assert_eq!(status["phase"], phases[i]);
            let fresh = driver(&b);
            assert_eq!(fresh.deliver(&id, b"null").await.unwrap(), status);
            status = match event.as_str() {
                "expired" => fresh.tick().await.unwrap().unwrap(),
                "delivered" => fresh.deliver(&id, &signal(pin, m)).await.unwrap(),
                "cancel" => fresh
                    .deliver(&id, &input(pin, "cancel", json!("cancel")))
                    .await
                    .unwrap(),
                name => {
                    let lease = fresh.claim(30000).await.unwrap().unwrap();
                    assert_eq!(lease["instance"], id);
                    assert!(
                        status["pending"]
                            .as_array()
                            .unwrap()
                            .contains(&lease["work"])
                    );
                    let fence = lease["fence"].as_i64().unwrap();
                    let result = match name {
                        "accept" => accept.clone(),
                        "refuse" => json!({"settle":{"case":m["refuse"]}}).to_string(),
                        "published" => json!("published").to_string(),
                        "cleaned" => json!({"finalize":m["cleanup"]["returned"]}).to_string(),
                        "reconcile" => json!({"finalize":m["cleanup"]["failed"]}).to_string(),
                        _ => panic!("unexpected Lean observation {name}"),
                    };
                    let committed = d.finish(&id, fence, result.as_bytes()).await.unwrap();
                    assert_eq!(
                        fresh.finish(&id, fence, result.as_bytes()).await.unwrap(),
                        committed
                    );
                    committed
                }
            };
            restart(&status);
            assert_eq!(status["version"], i + 2);
        }
        assert_eq!(status["phase"], *phases.last().unwrap());
        assert_eq!(status["pending"], json!([]));
        assert_eq!(d.deliver(&id, &start(pin, 100)).await.unwrap(), status);
        assert!(d.claim(1000).await.unwrap().is_none());
        assert!(d.tick().await.unwrap().is_none());
    }

    let d = driver(&a);
    let peer = driver(&b);
    let id = "failover";
    let begin = start(pin, 4_000_000_000_000);
    let (first, second) = tokio::join!(d.deliver(id, &begin), peer.deliver(id, &begin));
    assert_eq!(first.unwrap(), second.unwrap());
    assert!(d.deliver(id, &start(pin, 101)).await.is_err());
    assert!(
        d.deliver(id, &input(pin, "forged", json!("published")))
            .await
            .is_err()
    );
    let (one, two) = tokio::join!(d.claim(30000), peer.claim(30000));
    let leases: Vec<_> = [one.unwrap(), two.unwrap()].into_iter().flatten().collect();
    assert_eq!(leases.len(), 1);
    let token = leases[0]["fence"].as_i64().unwrap();
    d.retry(id, token, 0).await.unwrap();
    assert!(d.finish(id, token, accept.as_bytes()).await.is_err());
    let lost = peer.claim(1).await.unwrap().unwrap();
    tokio::time::sleep(std::time::Duration::from_millis(10)).await;
    let replacement = d.claim(30000).await.unwrap().unwrap();
    assert_eq!(lost["work"], replacement["work"]);
    assert_eq!(lost["work"], leases[0]["work"]);
    let stale = lost["fence"].as_i64().unwrap();
    let live = replacement["fence"].as_i64().unwrap();
    assert!(live > stale && stale > token);
    assert!(peer.finish(id, stale, accept.as_bytes()).await.is_err());
    assert!(peer.finish(id, live, br#""published""#).await.is_err());
    d.finish(id, live, accept.as_bytes()).await.unwrap();
    assert!(d.tick().await.unwrap().is_none());
    let publication = claim(&d).await;
    let observed = peer.deliver(id, &signal(pin, m)).await.unwrap();
    assert_eq!(d.deliver(id, &signal(pin, m)).await.unwrap(), observed);
    assert_eq!(
        d.finish(id, publication, br#""published""#).await.unwrap()["phase"],
        "confirmed"
    );

    let next = Schedule::load(&fixture("next.cohesive")).unwrap();
    let mut incompatible = m.clone();
    incompatible["workflow"]["revision"] = json!(2);
    incompatible["deliveryFirst"] = json!(false);
    let changed = Schedule::load(
        crate::package(&incompatible.to_string())
            .unwrap()
            .as_bytes(),
    )
    .unwrap();
    for id in ["cancel", "upgrade", "race"] {
        d.deliver(id, &start(pin, 100)).await.unwrap();
        d.finish(id, claim(&d).await, accept.as_bytes())
            .await
            .unwrap();
        let publication = claim(&d).await;
        assert!(d.upgrade(id, &next).await.is_err());
        if id == "cancel" {
            peer.deliver(id, &input(pin, "cancel", json!("cancel")))
                .await
                .unwrap();
            assert!(d.finish(id, publication, br#""published""#).await.is_err());
            let cleanup = peer.claim(30000).await.unwrap().unwrap();
            assert_eq!(cleanup["work"]["receipt"], "receipt-42");
            peer.finish(
                id,
                cleanup["fence"].as_i64().unwrap(),
                br#"{"finalize":"cancelled"}"#,
            )
            .await
            .unwrap();
        } else if id == "race" {
            let delivery = signal(pin, m);
            let (clock, signal) = tokio::join!(d.tick(), peer.deliver(id, &delivery));
            assert_ne!(clock.unwrap().is_some(), signal.is_ok());
            let result = d.finish(id, publication, br#""published""#).await.unwrap();
            assert_eq!(
                result["phase"],
                if signal.is_ok() {
                    "confirmed"
                } else {
                    "timedOut"
                }
            );
        } else {
            d.finish(id, publication, br#""published""#).await.unwrap();
            assert!(d.upgrade(id, &d.plan).await.is_err());
            assert!(d.upgrade(id, &changed).await.is_err());
            let upgraded = d.upgrade(id, &next).await.unwrap();
            assert_eq!(upgraded["version"], 3);
            assert!(peer.deliver(id, b"null").await.is_err());
            let v2 = PostgresSchedule::new(
                b.clone(),
                Schedule::load(&fixture("next.cohesive")).unwrap(),
            );
            assert!(v2.deliver(id, &signal(pin, m)).await.is_err());
            assert_eq!(
                v2.deliver(id, &signal(&next.revision, m)).await.unwrap()["phase"],
                "confirmed"
            );
        }
    }

    sqlx::query("UPDATE cohesive_schedule SET journal=replace(journal,'receipt-42','receipt-43') WHERE instance='failover'")
        .execute(&a).await.unwrap();
    assert!(
        d.deliver("failover", b"null")
            .await
            .unwrap_err()
            .contains("SHA-256")
    );
}
