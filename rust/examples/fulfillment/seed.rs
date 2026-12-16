//! Trusted offline provisioning. The application validates each full state.
//! This format additionally requires all reservation references to resolve.
use cohesive_host::PostgresApplication;
use serde::Deserialize;
use serde_json::json;
use std::collections::HashSet;

#[derive(Deserialize)]
struct Seed {
    orders: Vec<Order>,
    inventory: Vec<Stock>,
    reservations: Vec<Line>,
}
#[derive(Deserialize)]
struct Order {
    id: String,
    status: String,
}
#[derive(Deserialize)]
struct Stock {
    sku: String,
    available: i32,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Line {
    id: String,
    order_id: String,
    sku: String,
    quantity: i32,
}

pub async fn initialize(pg: &PostgresApplication, file: &str) -> Result<(), String> {
    let data = std::fs::read(file).map_err(|e| e.to_string())?;
    let seed: Seed = serde_json::from_slice(&data).map_err(|e| e.to_string())?;
    let part = pg.partition();
    let mut rows = Vec::new();
    let mut orders = HashSet::new();
    let mut inventory = HashSet::new();
    for o in seed.orders {
        orders.insert(o.id.clone());
        let body = json!({"id":o.id,"status":o.status,"partition":part});
        rows.push(("order", o.id, body));
    }
    for i in seed.inventory {
        inventory.insert(i.sku.clone());
        let body = json!({"sku":i.sku,"available":i.available,"partition":part});
        rows.push(("stock", i.sku, body));
    }
    for r in seed.reservations {
        if !orders.contains(&r.order_id) || !inventory.contains(&r.sku) {
            return Err("unresolved reservation reference".into());
        }
        let body = json!({"id":r.id,"orderId":r.order_id,"sku":r.sku,"quantity":r.quantity,"released":false,"partition":part});
        rows.push(("reservation", r.id, body));
    }
    pg.initialize(rows).await
}
