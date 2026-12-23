//! Exercise the actual Lean exports through the same verified envelope as a deployment.
#![cfg(feature = "databases")]
use cohesive_host::{
    Application, KeyedEvaluator, PageCommit, PageSchedule, PageSnapshot, PageSource,
    PageSourceGuarantee::{self, *},
    PageWriter, PostgresDeployment, package,
};
use serde_json::{Value, json};
use std::process::Command;

const SOURCE: &[PageSourceGuarantee] = &[
    ConsistentPage,
    CommittedCapture,
    FencedProgress,
    PersistentKeys,
    PreviousAndCurrentKeys,
    BoundedLookup,
];

fn snapshot() -> Value {
    let mut assignments = Vec::new();
    let mut orders = Vec::new();
    let mut lines = Vec::new();
    for priority in 1..=51 {
        let id = priority.to_string();
        assignments.push(
            json!({"key":id,"partition":"local","location":"X","order_id":id,"priority":priority}),
        );
        orders.push(json!({"id":id,"partition":"local","status":"Packed","held":false,"remaining":1,"released":0,"cancelledQuantity":0}));
        lines.push(
            json!({"key":id,"partition":"local","id":id,"order_id":id,"sku":"Z","quantity":1}),
        );
    }
    json!({"warehouse/assignment":assignments, "example/order":orders,
           "warehouse/line":lines, "warehouse/stock":[{"key":"x-z","partition":"local","location":"X","sku":"Z","units":10}]})
}

fn bind(v: &Value) -> Result<KeyedEvaluator, String> {
    KeyedEvaluator::bind(package(&v.to_string())?.as_bytes(), 1, SOURCE)
}

fn deployment(v: &Value) -> Result<PostgresDeployment, String> {
    PostgresDeployment::load(package(&v.to_string())?.as_bytes())
}

#[tokio::test]
#[ignore = "requires the Lean example library"]
async fn lean_keyed_materializations() -> Result<(), String> {
    let out = Command::new("lake")
        .current_dir(concat!(env!("CARGO_MANIFEST_DIR"), "/../lean"))
        .args(["env", "lean", "-DwarningAsError=true", "Tests/Keyed.lean"])
        .output()
        .unwrap();
    assert!(
        out.status.success(),
        "{}{}",
        String::from_utf8_lossy(&out.stdout),
        String::from_utf8_lossy(&out.stderr)
    );
    let exports: Vec<Value> = std::str::from_utf8(&out.stdout)
        .unwrap()
        .lines()
        .map(|s| serde_json::from_str(s).unwrap())
        .collect();
    let [
        all,
        ranked,
        worker,
        served,
        legacy,
        cutover,
        composite,
        scalar,
        workers,
        statuses,
        corrections,
    ] = exports.as_slice()
    else {
        panic!("unexpected Lean export count")
    };
    let ddl = deployment(corrections)?.lookup_schema_sql();
    assert!(ddl.contains(r#"public."order_limits" ("sku" text PRIMARY KEY"#));
    assert!(ddl.contains("BETWEEN 1 AND 2147483647"));
    for (key, invalid) in [
        ("endpoint", json!("order")),
        ("query", json!({"id":"inventory/summary","revision":2})),
        ("key", json!("ceiling")),
        ("label", json!("available")),
        ("table", json!("picking_stock")),
        ("minimum", json!(2147483648_i64)),
        ("maximum", json!(0)),
    ] {
        let mut edited = corrections.clone();
        edited["lookups"][0][key] = invalid;
        assert!(deployment(&edited).is_err(), "accepted lookup {key}");
    }
    let mut duplicate = corrections.clone();
    duplicate["lookups"] = json!([corrections["lookups"][0], corrections["lookups"][0]]);
    assert!(deployment(&duplicate).is_err());
    duplicate["lookups"] = json!([]);
    assert!(deployment(&duplicate).is_err());
    for (key, invalid) in [
        ("key", json!(["units"])),
        ("take", json!(0)),
        ("path", json!("/stock/{id}")),
        ("name", json!("stockUnits")),
        ("orderBy", json!(["visible"])),
    ] {
        let mut edited = corrections.clone();
        edited["groupedReads"][0][0][key] = invalid;
        assert!(deployment(&edited).is_err(), "accepted grouped {key}");
    }
    for (key, invalid) in [
        ("keys", json!(["sku", "location"])),
        ("field", json!("quantity")),
        ("maximum", json!(9_007_199_254_740_992i64)),
        ("minimum", json!(2_147_483_647_001i64)),
        ("base", json!("/locations/{id}")),
        ("name", json!("picks")),
    ] {
        let mut edited = corrections.clone();
        edited["corrections"][0][key] = invalid;
        assert!(deployment(&edited).is_err(), "accepted {key}");
    }
    let mut ungranted = corrections.clone();
    ungranted["infrastructure"]["readTables"][2]
        .as_object_mut()
        .unwrap()
        .remove("writable");
    assert!(deployment(&ungranted).is_err());
    for v in [all, ranked] {
        assert!(v.get("program").is_none() && v.get("endpoint").is_none());
    }
    assert_eq!(worker["program"]["endpoints"], json!([]));
    assert!(Application::load(package(&worker["program"].to_string())?.as_bytes()).is_err());
    let source = snapshot();
    let project = |q: &KeyedEvaluator| q.project("local", "X".into(), source.clone());
    let whole = bind(all)?;
    assert_eq!(whole.identity(), Some(("warehouse/all-eligible", 1)));
    assert_eq!(bind(legacy)?.identity(), None);
    assert_eq!(
        deployment(served)?.bind_page(SOURCE, false)?.identity(),
        Some(("warehouse/ranked", 1))
    );
    let rows = project(&whole)?;
    assert_eq!(rows.as_array().unwrap().len(), 51);
    let job = deployment(worker)?;
    assert!(job.page_capture_sql()?.contains("through"));
    assert_eq!(project(&job.bind_keyed(SOURCE, false)?)?, rows);
    let expected = Value::Array(
        (2..=51)
            .rev()
            .map(|n| json!({"orderId":n.to_string(),"priority":n}))
            .collect(),
    );
    for evaluator in [
        bind(ranked)?,
        bind(legacy)?,
        deployment(served)?.bind_page(SOURCE, false)?,
        deployment(cutover)?.bind_page(SOURCE, false)?,
    ] {
        assert_eq!(project(&evaluator)?, expected);
        assert_eq!(
            evaluator.project("local", "unknown".into(), source.clone())?,
            json!([])
        );
    }
    assert_eq!(
        whole.project("local", "unknown".into(), source.clone())?,
        json!([])
    );

    check_keys(composite, scalar, workers, &source)?;
    let model = bind(statuses)?;
    let key = json!({"held":false,"status":"Packed"});
    let mut adapter = Snapshot {
        pending: Some((key.clone(), source.clone())),
        committed: None,
    };
    let progress = PageSchedule::one().publish(&model, &mut adapter).await?;
    assert_eq!(progress.completed, 1);
    let (receipt, body) = adapter.committed.unwrap();
    assert_eq!(receipt, key);
    assert_eq!(body.as_array().unwrap().len(), 51);
    for key in [
        json!({"held":0,"status":"Packed"}),
        json!({"held":false,"status":"unknown"}),
    ] {
        let mut adapter = Snapshot {
            pending: Some((key, source.clone())),
            committed: None,
        };
        assert!(
            PageSchedule::one()
                .publish(&model, &mut adapter)
                .await
                .is_err()
        );
        assert!(adapter.committed.is_none());
    }
    let bytes = package(&all.to_string())?;
    assert!(KeyedEvaluator::bind(bytes.as_bytes(), 2, SOURCE).is_err());
    assert!(KeyedEvaluator::bind(bytes.as_bytes(), 1, &[]).is_err());
    let mut edited = all.clone();
    edited["computation"]["query"]["revision"] = json!(2);
    assert!(bind(&edited).is_err());
    for budgets in [json!([50, 1000000]), json!([51, 12])] {
        let mut edited = all.clone();
        edited["computation"]["result"]["rows"] = budgets;
        assert!(project(&bind(&edited)?).is_err());
    }
    let mut edited = served.clone();
    edited["infrastructure"]["pagePublication"]["computation"]["result"]["ordered"]["take"] =
        json!(49);
    assert!(deployment(&edited).is_err());
    let mut edited = worker.clone();
    let publication = &mut edited["infrastructure"]["pagePublication"];
    publication["computation"]["query"]["revision"] = json!(2);
    assert!(deployment(&edited).is_err());
    edited["infrastructure"]["pagePublication"]
        .as_object_mut()
        .unwrap()
        .remove("computation");
    assert!(deployment(&edited).is_err());
    Ok(())
}

fn check_keys(
    composite: &Value,
    scalar: &Value,
    workers: &Value,
    source: &Value,
) -> Result<(), String> {
    let set = deployment(workers)?;
    let get = |id| set.bind_materialization(id, 1, SOURCE, false);
    assert!(
        set.bind_materialization("warehouse/site-orders", 2, SOURCE, false)
            .is_err()
    );
    assert!(deployment(workers)?.bind_keyed(SOURCE, false).is_err());
    let rows =
        |evaluator: &KeyedEvaluator, key| evaluator.project_key("local", key, source.clone());
    for plan in [bind(composite)?, get("warehouse/site-orders")?] {
        assert_eq!(
            rows(&plan, json!({"rank":4,"site":"X"}))?,
            json!([{"orderId":"4"}])
        );
        assert_eq!(rows(&plan, json!({"site":"Y","rank":4}))?, json!([]));
        assert!(plan.project("local", "X".into(), source.clone()).is_err());
        for key in [
            json!({"site":"X"}),
            json!({"site":"X","rank":"4"}),
            json!({"site":"X","rank":null}),
            json!({"site":"X","rank":4,"other":1}),
            json!({"site":"X","rank":u64::MAX}),
        ] {
            assert!(rows(&plan, key).is_err());
        }
    }
    for plan in [bind(scalar)?, get("warehouse/priority-orders")?] {
        assert_eq!(
            rows(&plan, json!({"rank":4}))?,
            json!([{"orderId":"4","location":"X"}])
        );
    }
    for mutation in 0..6 {
        let mut edited = workers.clone();
        let plans = edited["infrastructure"]["keyedPublications"]
            .as_array_mut()
            .unwrap();
        match mutation {
            0 => plans.swap(0, 1),
            1 => plans[1]["alias"] = plans[0]["alias"].clone(),
            2 => plans[2]["keyFields"][0][1] = json!("priority"),
            3 => plans[2]["keyFields"].as_array_mut().unwrap().reverse(),
            4 => plans[2]["computation"]["query"]["revision"] = json!(3),
            _ => plans.clear(),
        }
        assert!(
            deployment(&edited).is_err(),
            "mutation {mutation} was accepted"
        );
    }
    Ok(())
}

struct Snapshot {
    pending: Option<(Value, Value)>,
    committed: Option<(Value, Value)>,
}
impl PageSource<Value> for Snapshot {
    type Error = String;
    type Writer<'a> = &'a mut Self;
    async fn acquire(&mut self) -> Result<Option<PageSnapshot<Self::Writer<'_>, Value>>, String> {
        Ok(self.pending.take().map(|(key, rows)| PageSnapshot {
            key,
            partition: "local".into(),
            rows,
            writer: self,
        }))
    }
}
impl PageWriter<Value> for &mut Snapshot {
    type Error = String;
    async fn commit(self, key: Value, body: Value) -> Result<PageCommit, String> {
        self.committed = Some((key, body));
        Ok(PageCommit::Applied)
    }
}
