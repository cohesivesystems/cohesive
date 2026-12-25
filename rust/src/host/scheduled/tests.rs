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

fn managed(pool: &PgPool) -> PostgresSchedule {
    PostgresSchedule::new(
        pool.clone(),
        Schedule::load(&fixture("effects.cohesive")).unwrap(),
    )
}

async fn leased(driver: &PostgresSchedule) -> EffectLease {
    driver
        .claim_effect(30000)
        .await
        .unwrap()
        .expect("eligible effect")
}

#[tokio::test]
#[ignore = "requires an empty PostgreSQL database and the Lean effects fixture"]
async fn live_schedule_effects() {
    use EffectResult::*;
    let url = env::var("SCHEDULE_DATABASE_URL").unwrap();
    let a = PgPool::connect(&url).await.unwrap();
    let b = PgPool::connect(&url).await.unwrap();
    PostgresSchedule::install(&a).await.unwrap();
    let d = managed(&a);
    let peer = managed(&b);
    let pin = &d.plan.revision;
    let doc: Value = serde_json::from_slice(&fixture("effects.cohesive")).unwrap();
    let model = &doc["model"];
    let mut legacy = model.clone();
    legacy["activities"] = legacy.as_object_mut().unwrap().remove("effects").unwrap();
    let bytes = crate::package(&legacy.to_string()).unwrap();
    let loaded = Schedule::load(bytes.as_bytes()).unwrap();
    assert!(loaded.managed());
    assert_ne!(&loaded.revision, pin);
    for bad in [
        json!({"maxAttempts":0}),
        json!({"initialDelayMs":0}),
        json!({"maxDelayMs":1}),
        json!({"retryable":["timeout","timeout"]}),
        json!({"maxAttempts":65}),
    ] {
        let mut invalid = model.clone();
        invalid["effects"]["request"]
            .as_object_mut()
            .unwrap()
            .extend(bad.as_object().unwrap().clone());
        assert!(Schedule::load(crate::package(&invalid.to_string()).unwrap().as_bytes()).is_err());
    }
    let mut unsupported = model.clone();
    unsupported["effects"]["idempotency"] = json!("repeat");
    assert!(Schedule::load(crate::package(&unsupported.to_string()).unwrap().as_bytes()).is_err());
    let id = "retry";
    let initial = d.deliver(id, &start(pin, 4_000_000_000_000)).await.unwrap();
    assert!(matches!(
        d.effect_state(id).await.unwrap(),
        Some(EffectState::Ready)
    ));
    let mut lease = leased(&d).await;
    let key = lease.key().to_owned();
    assert!(matches!(
        lease.effect(),
        Effect::Request {
            contract: ("shipping/request", 1),
            ..
        }
    ));
    assert!(d.retry(id, lease.fence(), 0).await.is_err());
    assert!(d.complete_effect(&lease, Published).await.is_err());
    assert!(d.reconcile_effect(&lease, Refused).await.is_err());
    for (i, delay) in [250, 500, 750].into_iter().enumerate() {
        assert_eq!(lease.attempt(), i as i32 + 1);
        assert_eq!(lease.key(), key);
        assert_eq!(d.fail_effect(&lease, "timeout").await.unwrap(), Some(delay));
        assert_eq!(
            peer.fail_effect(&lease, "timeout").await.unwrap(),
            Some(delay)
        );
        assert!(peer.fail_effect(&lease, "unavailable").await.is_err());
        assert!(matches!(
            peer.effect_state(id).await.unwrap(),
            Some(EffectState::Backoff)
        ));
        assert!(peer.claim_effect(1000).await.unwrap().is_none());
        assert!(d.complete_effect(&lease, Refused).await.is_err());
        tokio::time::sleep(std::time::Duration::from_millis(delay as u64 + 10)).await;
        let next = leased(&managed(&b)).await;
        assert!(next.fence() > lease.fence());
        lease = next;
    }
    assert_eq!(lease.attempt(), 4);
    assert!(matches!(
        peer.effect_state(id).await.unwrap(),
        Some(EffectState::Leased)
    ));
    assert_eq!(d.fail_effect(&lease, "timeout").await.unwrap(), None);
    assert!(d.claim_effect(1000).await.unwrap().is_none());
    assert_eq!(peer.deliver(id, b"null").await.unwrap(), initial);
    let Some(EffectState::Reconcile {
        lease: parked,
        code,
    }) = peer.effect_state(id).await.unwrap()
    else {
        panic!()
    };
    assert_eq!(code.as_deref(), Some("timeout"));
    assert_eq!(parked.key(), key);
    let accepted = peer
        .reconcile_effect(&parked, Accepted("receipt-42".into()))
        .await
        .unwrap();
    assert_eq!(
        d.reconcile_effect(&parked, Accepted("receipt-42".into()))
            .await
            .unwrap(),
        accepted
    );
    assert!(d.reconcile_effect(&parked, Refused).await.is_err());
    let publication = leased(&d).await;
    assert_eq!(publication.attempt(), 1);
    assert!(matches!(
        publication.effect(),
        Effect::Publish {
            receipt: "receipt-42",
            ..
        }
    ));
    assert_eq!(
        peer.fail_effect(&publication, "unavailable").await.unwrap(),
        Some(500)
    );
    d.deliver(id, &input(pin, "cancel", json!("cancel")))
        .await
        .unwrap();
    assert!(d.complete_effect(&publication, Published).await.is_err());
    let cleanup = leased(&peer).await;
    assert_ne!(cleanup.key(), publication.key());
    assert_eq!(cleanup.attempt(), 1);
    assert!(matches!(
        cleanup.effect(),
        Effect::Compensate {
            receipt: "receipt-42",
            scope: "shipment",
            ..
        }
    ));
    assert_eq!(
        d.fail_effect(&cleanup, "timeout").await.unwrap(),
        Some(1000)
    );
    tokio::time::sleep(std::time::Duration::from_millis(1020)).await;
    let retried = leased(&peer).await;
    assert_eq!(cleanup.key(), retried.key());
    assert_eq!(
        peer.complete_effect(&retried, Compensated).await.unwrap()["phase"],
        "cancelled"
    );
    assert!(d.effect_state(id).await.unwrap().is_none());

    let id = "cleanup-refusal";
    d.deliver(id, &start(pin, 100)).await.unwrap();
    let request = leased(&d).await;
    assert!(
        d.complete_effect(&request, Accepted(String::new()))
            .await
            .is_err()
    );
    d.complete_effect(&request, Accepted("receipt-43".into()))
        .await
        .unwrap();
    d.deliver(id, &input(pin, "cancel", json!("cancel")))
        .await
        .unwrap();
    let correction = leased(&peer).await;
    assert!(peer.complete_effect(&correction, Published).await.is_err());
    let rejected = peer
        .complete_effect(&correction, CompensationRejected)
        .await
        .unwrap();
    assert_eq!(rejected["outcome"], "reconcile");
    assert_eq!(
        d.complete_effect(&correction, CompensationRejected)
            .await
            .unwrap(),
        rejected
    );

    // A permanent failure is parked immediately, even with attempts left.
    let id = "permanent";
    d.deliver(id, &start(pin, 100)).await.unwrap();
    let request = leased(&d).await;
    assert_eq!(
        peer.fail_effect(&request, "unsupported").await.unwrap(),
        None
    );
    assert_eq!(
        d.reconcile_effect(&request, Refused).await.unwrap()["phase"],
        "refused"
    );

    // The receiver committed before the worker crashed. The next invocation
    // uses exactly the same key and can retrieve the same receipt.
    let id = "crash";
    d.deliver(id, &start(pin, 100)).await.unwrap();
    EffectLease::install_receiver(&b).await.unwrap();
    sqlx::query("CREATE TABLE receiver_writes (id integer)")
        .execute(&b)
        .await
        .unwrap();
    let lost = d.claim_effect(200).await.unwrap().unwrap();
    async fn record(conn: &mut PgConnection) -> Result<EffectResult> {
        sqlx::query("INSERT INTO receiver_writes VALUES (1)")
            .execute(conn)
            .await
            .map_err(db)?;
        Ok(EffectResult::Accepted("prior-receipt".into()))
    }
    // Reject a mismatched result before committing either the write or inbox entry.
    assert!(
        lost.receive_once(&b, async |conn| {
            record(conn).await?;
            Ok(Published)
        })
        .await
        .is_err()
    );
    let (one, two) = tokio::join!(lost.receive_once(&a, record), lost.receive_once(&b, record));
    assert_eq!(one.unwrap(), two.unwrap());
    tokio::time::sleep(std::time::Duration::from_millis(200)).await;
    tokio::time::sleep(std::time::Duration::from_millis(12)).await;
    assert!(peer.claim_effect(30000).await.unwrap().is_none());
    tokio::time::sleep(std::time::Duration::from_millis(260)).await;
    let next = leased(&peer).await;
    assert_eq!(next.attempt(), 2);
    assert!(d.complete_effect(&lost, Refused).await.is_err());
    let recovered = next.receive_once(&b, record).await.unwrap();
    assert_eq!(recovered, Accepted("prior-receipt".into()));
    let writes: i64 = sqlx::query_scalar("SELECT count(*) FROM receiver_writes")
        .fetch_one(&a)
        .await
        .unwrap();
    assert_eq!(writes, 1);
    peer.complete_effect(&next, recovered).await.unwrap();
    let lost = d.claim_effect(1).await.unwrap().unwrap();
    d.deliver(id, &signal(pin, model)).await.unwrap();
    tokio::time::sleep(std::time::Duration::from_millis(520)).await;
    let last = peer.claim_effect(1).await.unwrap().unwrap();
    assert_eq!(last.key(), lost.key());
    assert_eq!(last.attempt(), 2);
    tokio::time::sleep(std::time::Duration::from_millis(10)).await;
    assert!(d.claim_effect(1000).await.unwrap().is_none());
    let Some(EffectState::Reconcile { lease, code: None }) =
        managed(&a).effect_state(id).await.unwrap()
    else {
        panic!()
    };
    assert_eq!(
        d.reconcile_effect(&lease, Published).await.unwrap()["phase"],
        "confirmed"
    );
}
