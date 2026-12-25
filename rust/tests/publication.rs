//! Recheck Lean's actual authoring decisions without opening a database.
#![cfg(feature = "databases")]
use cohesive_host::{
    ChangeFeedCatalog, PublicationAccess, PublicationCatalog, PublicationRecord, PublicationStore,
    PublicationTurn, SubscriptionWorker, package,
};
use futures_util::future::BoxFuture;
use serde::Deserialize;
use serde_json::{Value, json};

const VECTORS: &str = include_str!("publication_vectors.jsonl");

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Fixture {}

impl PublicationStore for Fixture {
    fn inspect<'a>(
        &'a self,
        _: &'a str,
        _: &'a str,
    ) -> BoxFuture<'a, Result<PublicationRecord, String>> {
        panic!("inspection during admission")
    }
    fn acquire<'a>(
        &'a self,
        _: &'a str,
        _: &'a str,
        _: PublicationAccess,
    ) -> BoxFuture<'a, Result<PublicationTurn, String>> {
        panic!("publication during admission")
    }
}

fn load(model: &Value, catalog: &PublicationCatalog) -> Result<SubscriptionWorker, String> {
    let bytes = package(&model.to_string())?;
    SubscriptionWorker::load_with_catalogs(bytes.as_bytes(), &ChangeFeedCatalog::empty()?, catalog)
}

fn profile(model: &Value) -> &Value {
    &model["placement"]["publication"]["binding"]["adapter"]["profile"]
}

#[test]
fn publication_admission_matches_lean() -> Result<(), String> {
    let mut lines = VECTORS.lines();
    let mut graphs = 0;
    let mut shared = vec![];
    while let Some(line) = lines.next() {
        graphs += 1;
        let base: Value = serde_json::from_str(line).unwrap();
        let mut full = PublicationCatalog::empty()?;
        assert!(load(&base, &full).is_err());
        full.register(&profile(&base).to_string(), Ok::<Fixture, String>)?;
        let expected: Value = serde_json::from_str(lines.next().unwrap()).unwrap();
        assert_eq!(load(&base, &full)?.streams(), expected);
        if let Some(schema) = base["subscription"].get("sourceSchema") {
            shared.push(expected);
            for invalid in [
                Value::Null,
                json!({"id":"  ","revision":1}),
                json!({"id":"x\u{0}","revision":1}),
                json!({"id":"x","revision":0}),
            ] {
                let mut forged = base.clone();
                forged["subscription"]["sourceSchema"] = invalid;
                assert!(load(&forged, &full).is_err());
            }
            let mut next = base.clone();
            next["subscription"]["sourceSchema"]["revision"] =
                json!(schema["revision"].as_u64().unwrap() + 1);
            assert_ne!(load(&next, &full)?.streams(), *shared.last().unwrap());
        } else if base["subscription"]["maintain"].get("migration").is_some() {
            let mut forged = base.clone();
            forged["subscription"]["sourceSchema"] = json!({"id":"other","revision":1});
            assert!(
                matches!(load(&forged, &full), Err(e) if e.contains("migration already declares"))
            );
        }
        for fact in profile(&base)["capabilities"]["guarantees"]
            .as_array()
            .unwrap()
        {
            let (removed, expected): (Value, Option<String>) =
                serde_json::from_str(lines.next().unwrap()).unwrap();
            assert_eq!(&removed, fact);
            let mut model = base.clone();
            model["placement"]["publication"]["binding"]["adapter"]["profile"]["capabilities"]["guarantees"]
                .as_array_mut().unwrap().retain(|f|f!=fact);
            // A modified deployment is never evidence. Only the matching
            // independently registered weaker profile can reach the rules.
            assert!(
                load(&model, &full)
                    .err()
                    .unwrap()
                    .contains("capabilities differ")
            );
            let mut weaker = PublicationCatalog::empty()?;
            weaker.register(&profile(&model).to_string(), Ok::<Fixture, String>)?;
            assert_eq!(
                load(&model, &weaker).err(),
                expected,
                "{line} without {fact}"
            );
        }
    }
    assert_eq!(graphs, 6);
    assert_eq!(shared.len(), 2);
    assert_eq!(shared[0], shared[1]);
    Ok(())
}

#[test]
fn publication_registration_and_settings_are_strict() -> Result<(), String> {
    let mut model: Value = serde_json::from_str(VECTORS.lines().next().unwrap()).unwrap();
    let mut catalog = PublicationCatalog::empty()?;
    for bad in [
        json!(["exclusiveWriter", "atomicCheckpoint"]),
        json!(["snapshotRead", "snapshotRead"]),
        json!([{"pendingReceipt":null}]),
    ] {
        let mut invalid = profile(&model).clone();
        invalid["capabilities"]["guarantees"] = bad;
        assert!(
            catalog
                .register(&invalid.to_string(), Ok::<Fixture, String>)
                .is_err()
        );
    }
    let p = profile(&model).to_string();
    catalog.register(&p, Ok::<Fixture, String>)?;
    assert!(catalog.register(&p, Ok::<Fixture, String>).is_err());
    for bad in [json!([]), json!({"extra":42})] {
        model["placement"]["publication"]["binding"]["adapter"]["settings"] = bad;
        assert_eq!(
            load(&model, &catalog).err().as_deref(),
            Some("invalid publication settings")
        );
    }
    Ok(())
}
