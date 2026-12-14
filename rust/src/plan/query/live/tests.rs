//! Exercise the public binding and invocation path without provider I/O.
use super::*;
use std::sync::atomic::{AtomicUsize, Ordering};

fn lookup() -> QueryPlan {
    let entity = json!({"id":"test/item","revision":1});
    let spec = json!({
        "query":{"id":"test/lookup","revision":1}, "source":"Test.lean:1",
        "requires":["catalog-query","ordered-bags","checked-i64"],
        "enums":[],
        "entities":[{"id":"test/item","revision":1,"identity":"id","partition":"scope",
            "fields":[["id","text"],["scope","text"]]}],
        "params":[["unused","integer"],["key","text"]],"result":[["id","text"]],
        "plan":{"project":[{"filter":[{"scan":entity},
            {"eq":[{"entity":["id"]},{"command":["key"]}]}]},[["id",{"entity":["id"]}]]]}
    });
    QueryPlan::prepare(serde_json::from_value(spec).unwrap(), "synthetic".into()).unwrap()
}

fn binding(q: &QueryPlan) -> Vec<u8> {
    serde_json::to_vec(&json!({
        "policy":"databaseOnly","consistency":"singleSnapshot",
        "bindings":[{
            "id":"test/item","schema":q.schema(0),"domain":"local","relation":"items",
            "indexes":[["scope","id"]],
            "guarantees":["partitionScope","complete","orderedBag","binaryText","statementSnapshot"],
            "adapter":{"profile":"sqliteOrderedV1","namespace":"main",
                "ordinal":{"column":"pos","uniqueWithinPartition":true,"nullable":false},
                "columns":[{"field":"id","column":"id","encoding":"text","nullable":false},
                           {"field":"scope","column":"scope","encoding":"text","nullable":false}]}
        }]
    })).unwrap()
}

struct Driver {
    domain: &'static str,
    dialect: QueryDialect,
    calls: AtomicUsize,
}

impl QueryDriver for Driver {
    fn domain(&self) -> &str {
        self.domain
    }
    fn dialect(&self) -> QueryDialect {
        self.dialect
    }
    async fn read(
        &self,
        cmd: QueryCommand<'_>,
        mut accept: impl FnMut(&[u8]) -> Check<()> + Send,
    ) -> Check<()> {
        self.calls.fetch_add(1, Ordering::Relaxed);
        let [QueryParameter::Text("west"), QueryParameter::Text(key)] = cmd.parameters() else {
            panic!("wrong slot order")
        };
        assert!(!cmd.sql().contains("O'Brien"));
        accept(br#"{"id":"first"}"#)?;
        match *key {
            "timeout" => std::future::pending().await,
            "failure" => Err("driver failed".into()),
            "invalid" => {
                let _ = accept(br#"{"id":1}"#);
                Ok(())
            }
            "O'Brien" => accept(br#"{"id":"second"}"#),
            _ => panic!("unexpected binding"),
        }
    }
}

#[tokio::test]
async fn admission_precedes_io_and_a_failed_read_never_publishes_a_prefix() {
    let q = lookup();
    let plan = q.place(Some(&binding(&q))).unwrap();
    let pin = plan.fingerprint();
    let mut driver = Driver {
        domain: "remote",
        dialect: QueryDialect::Sqlite,
        calls: AtomicUsize::new(0),
    };
    let limits = QueryLimits {
        timeout: Duration::from_millis(50),
        ..Default::default()
    };
    assert!(plan.live(pin, &driver, limits).is_err());
    driver.domain = "local";
    driver.dialect = QueryDialect::Postgres;
    assert!(plan.live(pin, &driver, limits).is_err());
    driver.dialect = QueryDialect::Sqlite;
    assert!(plan.live("stale", &driver, limits).is_err());
    let memory = q.place(None).unwrap();
    assert!(memory.live(memory.fingerprint(), &driver, limits).is_err());
    let reader = plan.live(pin, &driver, limits).unwrap();
    let input = |key: &str| serde_json::to_vec(&json!({"args":{"key":key,"unused":1}})).unwrap();
    assert!(reader.execute("", &input("x")).await.is_err());
    for bad in [
        r#"{"args":{"key":"x"}}"#,
        r#"{"args":{"unused":false,"key":"x"}}"#,
        r#"{"args":{"unused":1,"key":"x"},"rows":{}}"#,
    ] {
        assert!(reader.execute("west", bad.as_bytes()).await.is_err());
    }
    assert_eq!(driver.calls.load(Ordering::Relaxed), 0);
    for (key, reason) in [
        ("timeout", "timed out"),
        ("failure", "driver failed"),
        ("invalid", "contract"),
    ] {
        assert!(
            reader
                .execute("west", &input(key))
                .await
                .unwrap_err()
                .contains(reason)
        );
    }
    assert_eq!(
        reader.execute("west", &input("O'Brien")).await.unwrap(),
        json!({"rows":[{"id":"first"},{"id":"second"}]})
    );
}
