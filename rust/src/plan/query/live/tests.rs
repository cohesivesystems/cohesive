//! Exercise the public binding and invocation path without provider I/O.
use super::*;
use std::sync::atomic::{AtomicUsize, Ordering};

fn lookup_spec() -> Json {
    let entity = json!({"id":"test/item","revision":1});
    json!({
        "query":{"id":"test/lookup","revision":1}, "source":"Test.lean:1",
        "requires":["catalog-query","ordered-bags","checked-i64"],
        "enums":[],
        "entities":[{"id":"test/item","revision":1,"identity":"id","partition":"scope",
            "fields":[["id","text"],["scope","text"]]}],
        "params":[["unused","integer"],["key","text"]],"result":[["id","text"]],
        "plan":{"project":[{"filter":[{"scan":entity},
            {"eq":[{"entity":["id"]},{"command":["key"]}]}]},[["id",{"entity":["id"]}]]]}
    })
}

fn lookup() -> QueryPlan {
    QueryPlan::prepare(
        serde_json::from_value(lookup_spec()).unwrap(),
        "synthetic".into(),
    )
    .unwrap()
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

// A single acquisition supplies both passes. Observe each row via a downstream
// query so a repeated acquisition, reordering or deduplication changes the trace.
#[tokio::test]
async fn workflow_reuses_one_ordered_bag_across_iteration_policies() {
    use crate::plan::application::{Action, Application};
    let spec = lookup_spec();
    let lookup = &spec["query"];
    let workflow = json!({"id":"test/reuse","revision":1});
    let args = |key: Json| json!({"unused":{"lit":0},"key":key});
    let visit = |policy: Json, next: Json| {
        json!({"forEach":["items",policy,
        {"perform":[{"someRows":[lookup,args(json!({"input":"$row.id"}))]},
            "advance",{"return":"missing"}]},next]})
    };
    let model = serde_json::value::to_raw_value(&json!({
        "application":{"id":"test/app","revision":1},"partition":"west",
        "entities":[],"queries":[spec],
        "endpoints":[{"jsonLines":["reuse",workflow]}],
        "workflows":[[workflow, {
            "source":"Test.lean:2","input":[["key","text"]],"outcomes":["done","missing"],
            "recovery":"ephemeral","continuations":[],
            "entry":{"fetch":["items",lookup,args(json!({"input":"key"})),
                visit(json!("sequential"),
                    visit(json!({"parallel":{"limit":2}}),
                        visit(json!({"partitioned":{"key":"id","limit":3}}),json!({"return":"done"}))))]}
        }]]
    }))
    .unwrap();
    let app = Application::prepare(Artifact {
        model: &model,
        sha256: "synthetic".into(),
    })
    .unwrap();
    let Action::Workflow(w) = &app.ops[app.lines["reuse"]].action else {
        panic!()
    };
    let input = Object::from_iter([("key".into(), json!("start"))]);
    let request = w.bind(&app, input).unwrap();
    let calls = std::sync::Mutex::new(Vec::new());
    let active = AtomicUsize::new(0);
    let peak = AtomicUsize::new(0);
    let result = request
        .run(
            &app,
            |_, _, _| panic!("unexpected entity step"),
            |_, args| {
                let Value::Text(key) = &args[1] else { panic!() };
                let key = key.clone();
                let (calls, active, peak) = (&calls, &active, &peak);
                // Suspend each read so the next poll can observe overlap.
                async move {
                    let current = active.fetch_add(1, Ordering::Relaxed) + 1;
                    calls.lock().unwrap().push((key, current));
                    peak.fetch_max(current, Ordering::Relaxed);
                    tokio::task::yield_now().await;
                    active.fetch_sub(1, Ordering::Relaxed);
                    Ok(vec![
                        json!({"id":"b"}),
                        json!({"id":"b"}),
                        json!({"id":"a"}),
                    ])
                }
            },
            std::convert::identity,
        )
        .await
        .unwrap();
    assert_eq!(result, ("done", false));
    assert_eq!(peak.load(Ordering::Relaxed), 2);
    assert_eq!(active.load(Ordering::Relaxed), 0);
    let calls = calls.into_inner().unwrap();
    let observed: Vec<_> = calls.iter().map(|(k, n)| (k.as_str(), *n)).collect();
    assert_eq!(observed[0], ("start", 1));
    assert_eq!(observed[1..4], [("b", 1), ("b", 1), ("a", 1)]);
    assert_eq!(observed[4..7], [("b", 1), ("b", 2), ("a", 1)]);
    // With a limit of three, the second b waits while a runs beside b.
    assert_eq!(observed[7..], [("b", 1), ("a", 2), ("b", 1)]);

    // All unguarded loops skip an empty bag and reach the next statement.
    let reads = AtomicUsize::new(0);
    let empty = request
        .run(
            &app,
            |_, _, _| panic!("unexpected entity step"),
            |_, _| {
                reads.fetch_add(1, Ordering::Relaxed);
                std::future::ready(Ok(Vec::new()))
            },
            std::convert::identity,
        )
        .await
        .unwrap();
    assert_eq!(empty, ("done", false));
    assert_eq!(reads.load(Ordering::Relaxed), 1);
}
