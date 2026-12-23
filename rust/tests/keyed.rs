//! Exercise the actual Lean exports through the same verified envelope as a deployment.
#![cfg(feature = "databases")]
use cohesive_host::{
    Application, KeyedEvaluator,
    PageSourceGuarantee::{self, *},
    PostgresDeployment, package,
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

#[test]
#[ignore = "requires the Lean example library"]
fn lean_keyed_materializations() -> Result<(), String> {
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
    let [all, ranked, worker, served, legacy, cutover] = exports.as_slice() else {
        panic!("expected six Lean artifacts")
    };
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
