//! Static deployment checks and operation tests against the disposable database in check.py.
use super::*;
use crate::host::storage::tests::{artifact, exercise, stock};

fn storage_fixture() -> Json {
    storage_with_serialized_roots(&[])
}

pub(super) fn storage_with_serialized_roots(roots: &[&str]) -> Json {
    // The command fixture requests host-lifetime receipts. Unlike the durable
    // benchmark it permits asynchronous acknowledgment.
    let payload: Json =
        serde_json::from_str(include_str!("../../plan/storage_vectors.json")).unwrap();
    let mut spec = json!({
        "profile": infra::DEPLOYMENT,
        "program": payload["model"],
        "witnesses": [], "publications": [], "materializedGets": [],
        "infrastructure": {
            "id": "local/test", "revision": 1,
            "resources": [{"postgres": {"connection":"primary","version": 17,
                    "isolation": "readCommitted", "durability": "asynchronous"}}],
            "placements": [], "imports": [], "materializations": [],
            "entities": "optimistic", "processes": "hostLocal",
            "admission": {"capacity": 2, "acceptLoss": {"owner": "test", "reason": "disposable"}}
        }
    });
    if !roots.is_empty() {
        spec["infrastructure"]["entities"] = json!("keyedTransactions");
    }
    for (index, module) in payload["model"]["entities"]
        .as_array()
        .unwrap()
        .iter()
        .enumerate()
    {
        let state = &module["state"];
        let entity = state["domain"]["entities"]
            .as_array()
            .unwrap()
            .iter()
            .find(|e| e["id"] == state["entity"])
            .unwrap();
        let mut witness = json!({
            "obligation":{"subject":{"id":entity["id"],"revision":entity["revision"]},
                "requirement":"atomic-receipts"},
            "resource":"primary","strategy":"transaction"
        });
        let ws = spec["witnesses"].as_array_mut().unwrap();
        ws.push(witness.clone());
        if !module["creates"].as_array().unwrap().is_empty() {
            witness["obligation"]["requirement"] = json!("create-if-absent");
            ws.push(witness.clone());
        }
        if roots.iter().any(|&name| state["entity"] == name) {
            witness["obligation"]["requirement"] = json!("serialized-commands");
            ws.push(witness);
            spec["program"]["entities"][index]["concurrency"] = json!("serialized");
        }
    }
    spec
}

pub(super) fn load(value: &Json) -> Result<PostgresDeployment> {
    let bytes = crate::package(&value.to_string()).unwrap();
    PostgresDeployment::load(bytes.as_bytes())
}

#[test]
fn stored_readers_link_by_exact_target_independently_of_route_and_table_order() {
    let mut spec = storage_fixture();
    let order = spec["program"]["entities"][0]["queries"][0].clone();
    let stock = spec["program"]["entities"][1]["queries"][0].clone();
    let orders = json!({"id": order["id"], "revision": order["revision"]});
    let inventory = json!({"id": stock["id"], "revision": stock["revision"]});
    spec["publications"] = json!([
        {"query":order, "key":"id", "maintenance":"transactional"},
        {"query":stock, "key":"sku", "maintenance":"transactional"}
    ]);
    spec["infrastructure"]["materializations"] = json!([
        {"target":inventory,"resource":"primary","table":"items","columns":[["sku","code"],["available","qty"]]},
        {"target":orders,"resource":"primary","table":"orders","columns":[["id","id"],["status","status"]]}
    ]);
    assert!(load(&spec).err().unwrap().contains("synchronous"));
    spec["infrastructure"]["resources"][0]["postgres"]["durability"] = json!("synchronous");
    load(&spec).unwrap();
    spec["materializedGets"] = json!([
        {"name":"first","path":"/items/{id}","target":inventory},
        {"name":"second","path":"/alias/{id}","target":inventory}
    ]);
    load(&spec).unwrap();
    spec["publications"][0]["maintenance"] = json!({"asynchronous":"eventual"});
    spec["publications"][1]["maintenance"] = json!({"asynchronous":{"bounded":3000}});
    load(&spec).unwrap();
    for (pointer, value) in [
        (
            "/publications/1/maintenance",
            json!({"asynchronous":{"bounded":0}}),
        ),
        (
            "/publications/1/maintenance",
            json!({"asynchronous":{"bounded":2147483648u64}}),
        ),
        ("/materializedGets/0/target/revision", json!(99)),
        ("/materializedGets/1/path", json!("/items/{id}")),
        (
            "/infrastructure/materializations/0/resource",
            json!("missing"),
        ),
        ("/infrastructure/materializations/1/target", inventory),
        ("/publications/0/maintenance", json!("eventual")),
        ("/publications/1/key", json!("available")),
    ] {
        let mut bad = spec.clone();
        *bad.pointer_mut(pointer).unwrap() = value;
        assert!(load(&bad).is_err(), "{pointer}");
    }
}

#[tokio::test]
async fn independent_publication_requires_declared_synchronous_target_and_async_policy() {
    let mut spec = storage_fixture();
    let query = spec["program"]["entities"][0]["queries"][0].clone();
    let reference = json!({"id":query["id"],"revision":query["revision"]});
    spec["publications"] =
        json!([{"query":query,"key":"id","maintenance":{"asynchronous":"eventual"}}]);
    let i = &mut spec["infrastructure"];
    i["resources"][0]["postgres"]["durability"] = json!("synchronous");
    i["resources"].as_array_mut().unwrap().push(json!({"projection":{
        "connection":"reports","version":17,"durability":"synchronous","isolation":"readCommitted"}}));
    i["materializations"] = json!([{"target":reference,"resource":"reports","table":"orders",
        "columns":[["id","id"],["status","status"]]}]);
    let deployment = load(&spec).unwrap();
    assert_eq!(
        deployment.projection_names().collect::<Vec<_>>(),
        ["reports"]
    );
    assert!(
        deployment
            .connect("unused")
            .err()
            .unwrap()
            .contains("missing projection")
    );
    use crate::PageSourceGuarantee::{AtomicCorrection, ResumableBatches, WriterIntent};
    let primary = ("primary", "postgres://localhost/unused");
    let reports = [("reports", "postgres://localhost/reports")];
    let migration = [WriterIntent, AtomicCorrection, ResumableBatches];
    let online = |dbs: &[(&str, &str)], evidence: &[crate::PageSourceGuarantee]| {
        load(&spec)
            .unwrap()
            .connect_online_databases(primary, &[], dbs, evidence)
    };
    assert!(
        online(&reports, &migration[..2])
            .err()
            .unwrap()
            .contains("ResumableBatches")
    );
    assert!(
        online(&[], &migration)
            .err()
            .unwrap()
            .contains("missing projection")
    );
    assert!(
        online(&[reports[0], reports[0]], &migration)
            .err()
            .unwrap()
            .contains("duplicate")
    );
    assert!(
        online(&reports, &migration)
            .unwrap()
            .projections
            .contains_key("reports")
    );
    for (path, value) in [
        ("/publications/0/maintenance", json!("transactional")),
        (
            "/infrastructure/resources/1/projection/durability",
            json!("asynchronous"),
        ),
        ("/infrastructure/resources/1/projection/version", json!(0)),
        (
            "/infrastructure/resources/1/projection/connection",
            json!("primary"),
        ),
        (
            "/infrastructure/materializations/0/resource",
            json!("primary"),
        ),
    ] {
        let mut bad = spec.clone();
        *bad.pointer_mut(path).unwrap() = value;
        assert!(load(&bad).is_err(), "{path}");
    }
}

#[test]
fn deployment_admission_checks_the_exact_composition() {
    let mut spec = storage_fixture();
    assert_eq!(load(&spec).unwrap().admission_capacity(), 2);
    let mut changed = spec.clone();
    changed["witnesses"].as_array_mut().unwrap().pop();
    assert!(load(&changed).err().unwrap().contains("witness mismatch"));
    let mut changed = spec.clone();
    changed["witnesses"][0]["strategy"] = json!("conditionalItem");
    assert!(load(&changed).err().unwrap().contains("witness mismatch"));
    let mut changed = spec.clone();
    changed["infrastructure"]["resources"][0]["postgres"]["isolation"] = json!("serializable");
    changed["infrastructure"]["admission"]["capacity"] = json!(infra::ADMISSION_LIMIT + 1);
    assert_eq!(
        load(&changed).err().unwrap(),
        r#"deployment blocked ["unsupportedIsolation","invalidCapacity"]"#
    );
    spec["infrastructure"]["extra"] = json!(true);
    assert!(load(&spec).is_err());
    assert!(PostgresDeployment::load(artifact().as_bytes()).is_err());
}

#[test]
fn reject_unroutable_partitions_before_connecting() {
    let mut spec = storage_fixture();
    let subject = spec["witnesses"][0]["obligation"]["subject"].clone();
    spec["infrastructure"]["placements"] = json!([{
        "resource":"primary","subject":subject,"components":["scope","identity"],"independent":[]
    }]);
    load(&spec).unwrap();
    for bad in [
        json!([]),
        json!(vec!["identity"; infra::PARTITION_LIMIT + 1]),
        json!(["scope",{"fixed":" "}]),
        json!([{"fixed":"other"}]),
        json!([{"field":"sku"}]),
        json!(["identity", null]),
    ] {
        spec["infrastructure"]["placements"][0]["components"] = bad;
        assert!(load(&spec).is_err());
    }
    spec["infrastructure"]["placements"][0]
        .as_object_mut()
        .unwrap()
        .remove("components");
    assert!(load(&spec).is_err());
}

#[test]
fn reject_invalid_secondary_indexes_before_connecting() {
    let mut spec = storage_fixture();
    let subject = spec["witnesses"]
        .as_array()
        .unwrap()
        .iter()
        .find(|w| w["obligation"]["subject"]["id"] == "example/reservation")
        .unwrap()["obligation"]["subject"]
        .clone();
    spec["infrastructure"]["placements"] = json!([{
        "subject":subject,"resource":"primary","components":["scope"],"independent":[],
        "indexes":["orderId","sku"]
    }]);
    load(&spec).unwrap();
    for fields in [
        json!([]),
        json!(["sku", "orderId"]),
        json!(["sku", "sku"]),
        json!(["id"]),
        json!(["partition"]),
        json!(["quantity"]),
        json!(["unknown"]),
        json!(null),
    ] {
        spec["infrastructure"]["placements"][0]["indexes"] = fields;
        assert!(load(&spec).is_err());
    }
    let mut split = split_fixture();
    split["infrastructure"]["placements"][0]["indexes"] = json!(["status"]);
    assert!(
        load(&split)
            .err()
            .unwrap()
            .contains("unsupported or noncanonical secondary indexes")
    );
}

fn split_fixture() -> Json {
    let mut spec = storage_fixture();
    // Use two pre-seeded roots. The reservation initializer stays on primary.
    spec["program"]["entities"][0]["creates"] = json!([]);
    spec["witnesses"].as_array_mut().unwrap().remove(1);
    for (index, name) in ["orders", "stock"].iter().enumerate() {
        let witness = &mut spec["witnesses"][index];
        witness["strategy"] = json!("conditionalItem");
        witness["resource"] = json!(name);
        let subject = witness["obligation"]["subject"].clone();
        let infra = &mut spec["infrastructure"];
        infra["placements"].as_array_mut().unwrap().push(json!({
            "resource":name,"subject":subject,"components":["scope"],"independent":[]
        }));
        infra["resources"]
            .as_array_mut()
            .unwrap()
            .push(json!({"cosmos":{
                "offer":{"provider":{"id":"cosmos/local","revision":1},"connection":name,
                    "provides":["conditionalReceipt","boundedRead"]},
                "database":"local","container":name,"rows":100,"bytes":65536
            }}));
    }
    spec
}

#[test]
fn split_journal_requires_durable_receipts_on_every_authority() {
    let mut spec = split_fixture();
    spec["infrastructure"]["admission"] = json!({"capacity":2});
    spec["infrastructure"]["processes"] = json!({"postgresReceiptJournal":"primary"});
    spec["infrastructure"]["resources"][0]["postgres"]["durability"] = json!("synchronous");
    assert!(load(&spec).err().unwrap().contains("schedulerUnavailable"));
    for entity in spec["program"]["entities"].as_array_mut().unwrap() {
        entity["state"]["repository"] = json!("durableReceipts");
    }
    for witness in spec["witnesses"].as_array_mut().unwrap() {
        if witness["obligation"]["requirement"] == "atomic-receipts" {
            witness["obligation"]["requirement"] = json!("durable-receipts");
        }
    }
    for index in [1, 2] {
        assert!(load(&spec).err().unwrap().contains("retainedReceipts"));
        spec["infrastructure"]["resources"][index]["cosmos"]["offer"]["provides"]
            .as_array_mut()
            .unwrap()
            .push(json!("retainedReceipts"));
    }
    load(&spec).unwrap();
    for wrong in [
        json!({"postgresJournal":"primary"}),
        json!({"postgresReceiptJournal":"stock"}),
    ] {
        let mut changed = spec.clone();
        changed["infrastructure"]["processes"] = wrong;
        assert!(
            load(&changed)
                .err()
                .unwrap()
                .contains("schedulerUnavailable")
        );
    }
    spec["infrastructure"]["resources"][0]["postgres"]["durability"] = json!("asynchronous");
    assert!(load(&spec).err().unwrap().contains("schedulerUnavailable"));
}

#[tokio::test]
async fn two_item_authorities_are_qualified_and_bound_by_name() {
    let mut spec = split_fixture();
    let primary = ("primary", "postgres://localhost/unused");
    let ports = [("stock", 20202), ("orders", 20201)];
    let host = load(&spec)
        .unwrap()
        .connect_resources(primary, &ports)
        .unwrap();
    assert_eq!(host.remotes["example/order"].connection, "orders");
    assert_eq!(host.remotes["example/inventory"].connection, "stock");
    assert!(
        load(&spec)
            .unwrap()
            .connect_resources(primary, &ports[..1])
            .is_err()
    );
    assert!(
        load(&spec)
            .unwrap()
            .connect_resources(primary, &[ports[0], ports[0]])
            .is_err()
    );
    let mut unsupported = spec.clone();
    unsupported["infrastructure"]["entities"] = json!("keyedTransactions");
    unsupported["program"]["entities"][1]["concurrency"] = json!("serialized");
    assert!(
        load(&unsupported)
            .err()
            .unwrap()
            .contains("transaction to own")
    );
    spec["infrastructure"]["resources"][2]["cosmos"]["offer"]["provides"] = json!(["boundedRead"]);
    let failure = load(&spec).err().unwrap();
    assert!(
        failure.contains("stock") && failure.contains("conditionalReceipt"),
        "{failure}"
    );
}

#[tokio::test]
#[ignore = "requires the isolated PostgreSQL fixture in examples/fulfillment/check.py"]
async fn live_storage_contract() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = artifact();
    let database = PostgresApplication::prepare(bytes.as_bytes(), &url).unwrap();
    database.initialize(stock()).await.unwrap();
    exercise(&database.app, || Step::new(&database)).await;

    // Fail publication after the tentative UPDATE. No state or receipt may leak.
    sqlx::query("ALTER TABLE cohesive.receipts ADD CONSTRAINT fault CHECK (instance <> 'fault')")
        .execute(&database.pool)
        .await
        .unwrap();
    let take = json!({"quantity":1});
    assert!(
        database
            .command_once("fault", "take", "sku", take.clone())
            .await
            .unwrap_err()
            .contains("23514")
    );
    assert_eq!(
        database.get("stock", "sku").await.unwrap().unwrap()["available"],
        2
    );
    assert!(
        Step::new(&database)
            .lookup(Occurrence::direct("fault"))
            .await
            .unwrap()
            .is_none()
    );

    // Lose the reply, discard the whole adapter and recover the decision by occurrence.
    database
        .command_once("lost", "take", "sku", take.clone())
        .await
        .unwrap()
        .unwrap();
    database.pool.close().await;
    drop(database);
    let fresh = PostgresApplication::prepare(bytes.as_bytes(), &url).unwrap();
    // This catalog only requires host-lifetime receipts. The durability probe
    // must not turn the benchmark's stronger demand into an adapter default.
    sqlx::query("ALTER TABLE cohesive.receipts SET UNLOGGED")
        .execute(&fresh.pool)
        .await
        .unwrap();
    fresh.verify().await.unwrap();
    let replay = fresh
        .command_once("lost", "take", "sku", take)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(replay["after"]["available"], 1);
    assert_eq!(
        replay["emissions"],
        json!([
            {"type":"fulfillment/stock-reserved","revision":1,"payload":{"sku":"sku","quantity":1}}
        ])
    );
    assert_eq!(
        fresh.get("stock", "sku").await.unwrap().unwrap()["available"],
        1
    );
    assert!(
        fresh
            .command_once("lost", "take", "sku", json!({"quantity":2}))
            .await
            .unwrap_err()
            .contains("different intent")
    );
    // Draining the last unit commits both facts. Re-evaluating on the
    // empty row would reject, so only a receipt can reproduce this reply.
    let drain = || fresh.command_once("drain", "take", "sku", json!({"quantity":1}));
    let decision = drain().await.unwrap().unwrap();
    assert_eq!(
        decision["emissions"],
        json!([
            {"type":"fulfillment/stock-reserved","revision":1,"payload":{"sku":"sku","quantity":1}},
            {"type":"fulfillment/stock-depleted","revision":1,"payload":{"sku":"sku"}}
        ])
    );
    assert_eq!(drain().await.unwrap().unwrap(), decision);
    assert_eq!(
        fresh.get("stock", "sku").await.unwrap().unwrap()["available"],
        0
    );
}

// Reopen the HTTP test's database after its queue has gone away. The
// failed traversal has two committed steps and no reservation.
#[tokio::test]
#[ignore = "requires the completed and interrupted invocations from check.py"]
async fn live_workflow_replay() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let bytes = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let pg = PostgresDeployment::load(&bytes)
        .unwrap()
        .connect(&url)
        .unwrap();
    pg.verify().await.unwrap();
    let rows: Vec<(String, Json, Option<String>)> =
        sqlx::query_as("SELECT instance,input,outcome FROM cohesive.invocations")
            .fetch_all(&pg.pool)
            .await
            .unwrap();
    assert_eq!(rows.len(), 4);
    let mut incomplete = 0;
    for (id, mut args, outcome) in rows {
        let route = pg.app.routes.iter().find(|r| r.name == "fulfill").unwrap();
        let key = &route.admission().unwrap().key;
        let replay = pg
            .workflow_at(route.operation, key, &id, args.clone())
            .await;
        match outcome {
            Some(expected) => assert_eq!(replay.unwrap(), expected),
            None => {
                incomplete += 1;
                assert_eq!(args["orderId"], "fault");
                assert!(replay.unwrap_err().contains("recovery required"));
            }
        }
        args["quantity"] = json!(1);
        assert!(
            pg.workflow_at(route.operation, key, &id, args)
                .await
                .unwrap_err()
                .contains("different intent")
        );
    }
    assert_eq!(incomplete, 1);
    assert_eq!(
        pg.get("stock", "widget").await.unwrap().unwrap()["available"],
        1
    );
}

#[tokio::test]
#[ignore = "requires the mixed deployment and injected lost reply in examples/realization.py"]
async fn live_mixed_replay() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let model = std::fs::read(std::env::var("COHESIVE_STORAGE_TEST_MODEL").unwrap()).unwrap();
    let port = std::env::var("COHESIVE_RESOURCE_inventory")
        .unwrap()
        .parse()
        .unwrap();
    let open = || {
        PostgresDeployment::load(&model)
            .unwrap()
            .connect_resources(("primary", &url), &[("inventory", port)])
            .unwrap()
    };
    let database = open();
    database.verify().await.unwrap();
    let inventory = &database.remotes["example/inventory"];
    let (key, before) = inventory
        .snapshot()
        .await
        .unwrap()
        .into_iter()
        .find(|(_, row)| row["available"].as_i64().unwrap() > 0)
        .unwrap();
    // The inventory transition is intentionally private to the workflow.
    // Exercise the same operation under a direct occurrence for this fault test.
    let (index, plan) = database
        .app
        .ops
        .iter()
        .enumerate()
        .find_map(|(i, op)| match &op.action {
            Action::Command(plan) if plan.operation == "fulfillment/reserve" => Some((i, plan)),
            _ => None,
        })
        .unwrap();
    let adjust = |n| plan.command_row(json!({"quantity":n})).unwrap();
    let one = adjust(1);
    let two = adjust(2);
    let id = Occurrence::direct("lost-mixed");
    let error = database
        .execute_step(id, index, &key, &one)
        .await
        .unwrap_err()
        .message();
    assert!(error.contains("publication unconfirmed"), "{error}");
    database.pool.close().await;
    drop(database);

    let fresh = open();
    fresh.verify().await.unwrap();
    let result = fresh
        .execute_step(id, index, &key, &one)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        result["after"]["available"],
        before["available"].as_i64().unwrap() - 1
    );
    assert_eq!(result["emissions"][0]["type"], "fulfillment/stock-reserved");
    assert_eq!(
        fresh.remotes["example/inventory"]
            .point(&key)
            .await
            .unwrap()
            .unwrap(),
        result["after"]
    );
    assert!(
        fresh
            .execute_step(id, index, &key, &two)
            .await
            .unwrap_err()
            .message()
            .contains("different intent")
    );
    // The same direct occurrence cannot move between two partitions of one authority.
    let another = fresh.remotes["example/inventory"]
        .snapshot()
        .await
        .unwrap()
        .into_iter()
        .find(|(other, _)| *other != key)
        .unwrap()
        .0;
    assert!(
        fresh
            .execute_step(id, index, &another, &one)
            .await
            .unwrap_err()
            .message()
            .contains("different authority")
    );
    assert!(
        fresh
            .command_once(id.instance, "submit", "order", json!({}))
            .await
            .unwrap_err()
            .contains("different authority")
    );
}

#[test]
fn change_bindings_are_exact_and_separate_from_page_refresh() {
    let mut spec = storage_fixture();
    spec["infrastructure"]["incrementalPages"] = json!({});
    assert!(
        load(&spec)
            .err()
            .unwrap()
            .contains("requires page publication")
    );
    spec["infrastructure"]
        .as_object_mut()
        .unwrap()
        .remove("incrementalPages");
    spec["streamGets"] =
        json!([{"name":"list","path":"/changes","target":{"id":"events","revision":1}}]);
    assert!(
        load(&spec)
            .err()
            .unwrap()
            .contains("missing exact stream store")
    );
    spec["infrastructure"]["resources"][0]["postgres"]["durability"] = json!("synchronous");
    spec["infrastructure"]["streamStores"] = json!([{"view":{
        "maintenance":{"asynchronous":"eventual"},
        "stream":{"updates":{"target":{"id":"events","revision":1},"subject":{"id":"absent","revision":1},
            "changed":"site","columns":[{"label":"oldSite","image":"before","field":"site"}]}}
    }}]);
    assert!(load(&spec).err().unwrap().contains("invalid change source"));
    spec["infrastructure"]["streamStores"][0]["view"]["stream"]["unchecked"] = json!(true);
    assert!(load(&spec).is_err());
}

fn event_fixture() -> Json {
    let mut spec = storage_fixture();
    spec["infrastructure"]["resources"][0]["postgres"]["durability"] = json!("synchronous");
    let store = |id: &str, producer: Json| {
        json!({"view":{
            "maintenance":{"asynchronous":"eventual"},
            "stream":{"published":[{"id":id,"revision":1}, producer]}
        }})
    };
    spec["infrastructure"]["streamStores"] = json!([
        store("fulfillment/stock-reserved", Json::Null),
        store(
            "fulfillment/stock-depleted",
            json!({"id":"fulfillment/reserve","revision":2})
        )
    ]);
    spec
}

#[test]
fn publication_requires_an_exact_named_output() {
    let spec = event_fixture();
    load(&spec).unwrap();
    for (field, value) in [
        ("/0/id", json!("missing")),
        ("/0/revision", json!(2)),
        ("/1/revision", json!(1)),
        ("/1", json!({"id":"orders/submit","revision":1})),
    ] {
        let mut bad = spec.clone();
        *bad["infrastructure"]["streamStores"][1]["view"]["stream"]["published"]
            .pointer_mut(field)
            .unwrap() = value;
        assert!(
            load(&bad)
                .err()
                .unwrap()
                .contains("no matching named event"),
            "{field}"
        );
    }
}

fn with_archive() -> Json {
    let mut spec = event_fixture();
    let stores = spec["infrastructure"]["streamStores"]
        .as_array_mut()
        .unwrap();
    let mut archive = stores[0].clone();
    archive["view"]["subscription"] = json!({"id":"archive","revision":1});
    stores.push(archive);
    spec
}

#[test]
fn separate_subscriptions_require_consistent_sources_and_unique_targets() {
    let spec = with_archive();
    load(&spec).unwrap();
    for (path, bad) in [
        ("/subscription/id", json!("fulfillment/stock-reserved")),
        ("/subscription/revision", json!(0)),
        (
            "/stream/published/1",
            json!({"id":"fulfillment/reserve","revision":2}),
        ),
    ] {
        let mut bad_spec = spec.clone();
        *bad_spec["infrastructure"]["streamStores"][2]["view"]
            .pointer_mut(path)
            .unwrap() = bad;
        assert!(load(&bad_spec).is_err(), "{path}");
    }
    let mut bad = spec;
    bad["infrastructure"]["outboxes"] = json!([]);
    assert!(load(&bad).is_err());
}

#[test]
fn page_inboxes_and_producer_logs_have_separate_wire_contracts() {
    let subject = json!({"id":"line","revision":1});
    let inbox = json!({"poll":"poll_index","table":"dirty","key":"location"});
    let outbox = json!({"table":"events","identity":"id","before":"old","after":"new"});
    let feed = json!({"subject":subject,"config":outbox});
    let queue = json!({"subject":subject,"config":inbox});
    type Feed = infra::SourceBinding<infra::Outbox>;
    type Queue = infra::SourceBinding<infra::PageInbox>;
    assert!(serde_json::from_value::<Feed>(feed.clone()).is_ok());
    assert!(serde_json::from_value::<Queue>(queue.clone()).is_ok());
    assert!(serde_json::from_value::<Queue>(feed.clone()).is_err());
    assert!(serde_json::from_value::<Feed>(queue).is_err());
    let mut coupled = feed;
    coupled["config"]["pages"] = inbox;
    assert!(serde_json::from_value::<Feed>(coupled).is_err());
}

#[tokio::test]
#[ignore = "requires the isolated PostgreSQL fixture in examples/fulfillment/check.py"]
async fn live_transition_outbox() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    // Publish the same reservation twice within one decision. Payload hashes
    // or (receipt, type) would conflate these distinct emission positions.
    let mut fixture = with_archive();
    let emit = &mut fixture["program"]["entities"][1]["transitions"][0]["body"]["set"][2];
    *emit = json!({"emit":[emit["emit"][0],emit]});
    let connect = || load(&fixture).unwrap().connect(&url).unwrap();
    let db = connect();
    db.initialize(stock()).await.unwrap();
    db.verify().await.unwrap();
    let count = |pool: PgPool| async move {
        sqlx::query_as::<_, (i64, i64, i64)>(
            "SELECT (SELECT count(*) FROM cohesive.receipts),
                    (SELECT count(*) FROM cohesive.stream_events),
                    (SELECT count(*) FROM cohesive.stream_pending)",
        )
        .fetch_one(&pool)
        .await
        .unwrap()
    };

    // Fail the second publication after the entity and receipt writes.
    sqlx::query("ALTER TABLE cohesive.stream_events ADD CONSTRAINT fault CHECK (ordinal <> 2)")
        .execute(&db.pool)
        .await
        .unwrap();
    async fn drain(db: &PostgresApplication) -> Result<Option<Json>> {
        db.command_once("last", "take", "sku", json!({"quantity":5}))
            .await
    }
    assert!(drain(&db).await.unwrap_err().contains("23514"));
    assert_eq!(count(db.pool.clone()).await, (0, 0, 0));
    assert_eq!(
        db.get("stock", "sku").await.unwrap().unwrap()["available"],
        5
    );
    sqlx::query("ALTER TABLE cohesive.stream_events DROP CONSTRAINT fault")
        .execute(&db.pool)
        .await
        .unwrap();
    let first = drain(&db).await.unwrap().unwrap();
    db.pool.close().await;
    let db = connect();
    db.verify().await.unwrap();
    assert_eq!(drain(&db).await.unwrap().unwrap(), first);
    assert!(
        db.command_once("last", "take", "sku", json!({"quantity":1}))
            .await
            .unwrap_err()
            .contains("different intent")
    );
    assert_eq!(
        db.command_once("reject", "take", "sku", json!({"quantity":1}))
            .await
            .unwrap()
            .unwrap()["applied"],
        false
    );
    // Three emissions are retained once. Both reservations also belong
    // to the archive subscriber. A retry must leave five delivery intents.
    assert_eq!(count(db.pool.clone()).await, (2, 3, 5));
    assert_eq!(
        sqlx::query_scalar::<_, i64>(
            "SELECT count(*) FROM cohesive.stream_pending WHERE subscriber='archive'"
        )
        .fetch_one(&db.pool)
        .await
        .unwrap(),
        2
    );
    assert_eq!(first["emissions"][0], first["emissions"][1]);
    let facts: Vec<Json> = sqlx::query_scalar(
        "SELECT payload FROM cohesive.stream_events WHERE instance='last' AND step=-1 ORDER BY ordinal"
    ).fetch_all(&db.pool).await.unwrap();
    assert_eq!(Json::Array(facts), first["emissions"]);
    sqlx::query("ALTER TABLE cohesive.stream_pending SET UNLOGGED")
        .execute(&db.pool)
        .await
        .unwrap();
    assert!(db.verify().await.unwrap_err().contains("unlogged"));
}
