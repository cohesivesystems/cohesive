//! The shared extension contract also works without a database driver.
#![cfg(feature = "host")]
use cohesive_host::AdapterCatalog;
use serde_json::json;

#[test]
fn exact_profiles_are_independent_of_registration_order() {
    let family = json!({"id":"example/transport","revision":1});
    let profile = |revision| {
        json!({
            "family":family,
            "provider":{"id":"example/queue","revision":revision},
            "schema":{"id":"example/settings","revision":1},
            "capabilities":{"maxItems":10}
        })
    };
    for order in [[1, 2], [2, 1]] {
        let mut catalog =
            AdapterCatalog::<std::collections::BTreeMap<String, u64>, _>::new(&family.to_string())
                .unwrap();
        for rev in order {
            catalog.register(&profile(rev).to_string(), rev).unwrap();
        }
        let mut altered = profile(1);
        altered["capabilities"]["maxItems"] = json!(20);
        assert!(catalog.register(&altered.to_string(), 3).is_err());
        let select = |p| {
            catalog.select(
                json!({"profile":p,"settings":{"queue":"orders"}})
                    .to_string()
                    .as_bytes(),
            )
        };
        assert_eq!(select(profile(1)).unwrap(), (&1, json!({"queue":"orders"})));
        assert_eq!(*select(profile(2)).unwrap().0, 2);
        assert!(select(profile(3)).is_err());
        assert!(select(altered).is_err());
        let mut incompatible = profile(1);
        incompatible["schema"]["revision"] = json!(2);
        assert!(select(incompatible).is_err());
    }
}
