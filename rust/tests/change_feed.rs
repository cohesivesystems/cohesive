//! A downstream adapter using only the public host surface.
#![cfg(feature = "databases")]
use cohesive_host::{
    ChangeFeedCatalog, ChangeFeedCursor, ChangeFeedReader, FeedMapping, FeedSource,
    PostgresSubscription, RootedChange, package,
};
use futures_util::future::BoxFuture;
use serde::Deserialize;
use serde_json::{Value, json};
use std::{collections::BTreeMap, env};

// Lean exports a trusted profile, a deployment, then admission cases.
// CI regenerates this fixture before running the database-free comparison.
const VECTORS: &str = include_str!("feed_vectors.jsonl");

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct AdmissionCase {
    delivery: Value,
    requirements: Option<Value>,
    registration_error: Option<String>,
    load_error: Option<String>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Fixture {
    reference: String,
}

fn prepare(mapping: &mut FeedMapping<'_>, settings: Fixture) -> Result<Fixture, String> {
    assert_eq!(mapping.key(), "id");
    assert!(!mapping.columns()?.is_empty());
    Ok(settings)
}

impl ChangeFeedReader for Fixture {
    fn baseline<'a>(
        &'a self,
        _: &'a FeedSource,
        _: &'a str,
    ) -> BoxFuture<'a, Result<(Vec<Value>, ChangeFeedCursor), String>> {
        Box::pin(async {
            Ok((
                vec![],
                ChangeFeedCursor {
                    scope: "fixture".into(),
                    token: "0".into(),
                },
            ))
        })
    }

    fn next<'a>(
        &'a self,
        source: &'a FeedSource,
        _: &'a str,
        cursor: &'a ChangeFeedCursor,
    ) -> BoxFuture<'a, Result<(Vec<RootedChange>, String), String>> {
        Box::pin(async move {
            assert_eq!(cursor.scope, "fixture");
            if source.input != "loads" || cursor.token == "1" {
                return Ok((vec![], cursor.token.clone()));
            }
            let change = RootedChange {
                input: source.input.clone(),
                before: None,
                after: Some(json!({"id":"X","reference":self.reference})),
            };
            let mut changes = vec![change];
            if self.reference == "oversized" {
                changes.push(RootedChange {
                    input: source.input.clone(),
                    before: None,
                    after: Some(json!({"id":"Y","reference":"extra"})),
                });
            }
            Ok((changes, "1".into()))
        })
    }
}

#[test]
fn admission_matches_lean() -> Result<(), String> {
    let mut lines = VECTORS.lines();
    let original = lines.next().unwrap();
    let mut profile: Value = serde_json::from_str(original).unwrap();
    let mut model: Value = serde_json::from_str(lines.next().unwrap()).unwrap();
    let mut count = 0;
    for case in lines {
        count += 1;
        let vector: AdmissionCase = serde_json::from_str(case).unwrap();
        // Change the trusted registration too. Otherwise a profile forgery
        // would fail before exercising the actual capability decision.
        profile["capabilities"]["delivery"] = vector.delivery;
        let mut catalog = ChangeFeedCatalog::empty()?;
        let registration = catalog.register(&profile.to_string(), prepare);
        if let Some(expected) = vector.registration_error {
            assert_eq!(
                registration.unwrap_err(),
                format!("adapter example/fixture@1: {expected}"),
                "{case}"
            );
            // A malformed declaration must leave the provider revision free.
            catalog.register(original, prepare)?;
            continue;
        }
        registration?;
        if let Some(demand) = vector.requirements {
            model["subscription"]["requirements"] = demand;
        } else {
            model["subscription"]
                .as_object_mut()
                .unwrap()
                .remove("requirements");
        }
        for feed in model["placement"]["source"]["feeds"]
            .as_array_mut()
            .unwrap()
        {
            feed["provider"]["adapter"]["profile"] = profile.clone();
        }
        let bytes = package(&model.to_string())?;
        let result = PostgresSubscription::load_with(bytes.as_bytes(), &catalog);
        assert_eq!(result.err(), vector.load_error, "{case}");
    }
    assert!(count > 0);
    Ok(())
}

#[test]
fn catalog_rejects_invalid_registrations_before_load() -> Result<(), String> {
    let mut lines = VECTORS.lines();
    let profile = lines.next().unwrap();
    let artifact = package(lines.next().unwrap())?;
    let mut catalog = ChangeFeedCatalog::builtins()?;
    assert!(
        matches!(PostgresSubscription::load(artifact.as_bytes()), Err(e) if e.contains("unavailable adapter"))
    );
    let mut wrong: Value = serde_json::from_str(profile).unwrap();
    wrong["capabilities"]["resourceKind"] = json!(" ");
    assert!(
        catalog
            .register(&wrong.to_string(), prepare)
            .unwrap_err()
            .contains("feed.invalidEvidence resourceKind")
    );
    let mut wrong: Value = serde_json::from_str(profile).unwrap();
    wrong["family"]["revision"] = json!(1);
    assert!(
        catalog
            .register(&wrong.to_string(), prepare)
            .unwrap_err()
            .contains("expected adapter family")
    );
    catalog.register(profile, prepare)?;
    assert!(catalog.register(profile, prepare).is_err());
    PostgresSubscription::load_with(artifact.as_bytes(), &catalog)?;
    Ok(())
}

#[tokio::test]
#[ignore = "uses a disposable warehouse from native_cdc.py"]
async fn downstream_reader() -> Result<(), String> {
    let mut lines = VECTORS.lines();
    let profile = lines.next().unwrap();
    let deployment = lines.next().unwrap();
    let artifact = package(deployment)?;
    let load =
        |catalog: &ChangeFeedCatalog| PostgresSubscription::load_with(artifact.as_bytes(), catalog);
    let mut catalog = ChangeFeedCatalog::builtins()?;
    catalog.register(profile, prepare)?;
    let warehouse = env::var("COHESIVE_RESOURCE_warehouse").unwrap();
    let resources = BTreeMap::from([
        ("ops".into(), "fixture".into()),
        ("directory".into(), "fixture".into()),
    ]);
    load(&catalog)?.provision(&resources, &warehouse).await?;
    let first = load(&catalog)?.poll(&resources, &warehouse).await?;
    assert_eq!(
        first["result"]["extents"]["load/search"]["X"]["Reference"],
        "from extension"
    );
    assert_eq!(first["through"], 1);
    assert_eq!(load(&catalog)?.poll(&resources, &warehouse).await?, first);

    // This reader returns two valid changes despite advertising a maximum
    // of one. A failed turn may advance neither the cursor nor the output.
    let mut model: Value = serde_json::from_str(deployment).unwrap();
    model["subscription"]["target"]["id"] = json!("oversized");
    for feed in model["placement"]["source"]["feeds"]
        .as_array_mut()
        .unwrap()
    {
        feed["provider"]["adapter"]["settings"]["reference"] = json!("oversized");
    }
    let bytes = package(&model.to_string())?;
    let plan = PostgresSubscription::load_with(bytes.as_bytes(), &catalog)?;
    let initial = plan.provision(&resources, &warehouse).await?;
    for _ in 0..2 {
        let error = plan.poll(&resources, &warehouse).await.unwrap_err();
        assert_eq!(error, "feed loads exceeded advertised maxChanges 1");
        assert_eq!(plan.status(&warehouse).await?, initial);
    }
    Ok(())
}
