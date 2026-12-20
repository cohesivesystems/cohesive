//! A downstream adapter using only the public host surface.
#![cfg(feature = "databases")]
use cohesive_host::{
    ChangeFeedCatalog, ChangeFeedCursor, ChangeFeedReader, FeedMapping, FeedSource,
    PostgresSubscription, RootedChange, package,
};
use futures_util::future::BoxFuture;
use serde::Deserialize;
use serde_json::{Value, json};
use std::{collections::BTreeMap, env, fs};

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
            Ok((vec![change], "1".into()))
        })
    }
}

#[tokio::test]
#[ignore = "uses the Lean extension fixture and disposable warehouse from native_cdc.py"]
async fn downstream_reader() -> Result<(), String> {
    let fixture = fs::read_to_string(env::var("EXTENSION_FIXTURE").unwrap()).unwrap();
    let mut lines = fixture.lines();
    let profile = lines.next().unwrap();
    let artifact = package(lines.next().unwrap())?;
    let load =
        |catalog: &ChangeFeedCatalog| PostgresSubscription::load_with(artifact.as_bytes(), catalog);
    let mut catalog = ChangeFeedCatalog::builtins()?;
    assert!(matches!(load(&catalog), Err(e) if e.contains("unavailable adapter")));
    catalog.register(profile, prepare)?;
    assert!(catalog.register(profile, prepare).is_err());
    let mut wrong: Value = serde_json::from_str(profile).unwrap();
    wrong["family"]["revision"] = json!(2);
    assert!(
        ChangeFeedCatalog::empty()?
            .register(&wrong.to_string(), prepare)
            .is_err()
    );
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
    Ok(())
}
