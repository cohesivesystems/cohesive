//! Thin G0 HTTP adapter. Domain decisions and data selection belong to
//! Examples.Benchmark, queue identity and JSON projections to this host.
mod queue;
mod seed;
mod views;

use axum::{
    Router,
    body::Bytes,
    extract::{Path, State},
    http::{StatusCode as Code, header::CONTENT_TYPE},
    response::{IntoResponse, Response},
    routing::{get, post},
};
use cohesive_host::{PostgresApplication, PostgresDeployment};
use serde_json::{Value as Json, json};
use std::{env, sync::Arc};
use views::View;

type Pg = Arc<PostgresApplication>;
#[derive(Clone)]
struct Host {
    pg: Pg,
    queue: queue::Queue,
}

fn wire(code: Code, body: Vec<u8>) -> Response {
    (code, [(CONTENT_TYPE, "application/json")], body).into_response()
}
fn reply(code: Code, body: Json) -> Response {
    wire(code, body.to_string().into_bytes())
}
fn error(code: Code, kind: &str) -> Response {
    reply(code, json!({"code":kind}))
}
fn invalid_request() -> Response {
    error(Code::BAD_REQUEST, "InvalidRequest")
}
fn fault() -> Response {
    error(Code::INTERNAL_SERVER_ERROR, "ExecutionFailed")
}
fn failed(reason: String) -> Response {
    eprintln!("request failed: {reason}");
    fault()
}

async fn draft(State(h): State<Host>) -> Response {
    match h.pg.create("draft").await {
        Ok(id) => reply(Code::CREATED, json!({"id":id})),
        Err(e) => failed(e),
    }
}
async fn submit(State(h): State<Host>, Path(id): Path<String>) -> Response {
    match h.pg.command("submit", &id, json!({})).await {
        Ok(None) => Code::NOT_FOUND.into_response(),
        Ok(Some(d)) if d["applied"] == true => {
            reply(Code::OK, json!({"id":id,"status":d["after"]["status"]}))
        }
        Ok(Some(d)) => reply(Code::CONFLICT, json!({"code":d["outcome"]})),
        Err(e) => failed(e),
    }
}
async fn point(h: Host, name: &str, key: String) -> Response {
    match h.pg.get(name, &key).await {
        Ok(Some(body)) => reply(Code::OK, body),
        Ok(None) => Code::NOT_FOUND.into_response(),
        Err(e) => failed(e),
    }
}
async fn read(h: Host, id: String, view: View) -> Response {
    h.pg.query("details", json!({"orderId":id}))
        .await
        .and_then(|rows| views::render(rows, view))
        .unwrap_or_else(failed)
}
async fn admit(State(h): State<Host>, body: Bytes) -> Response {
    match serde_json::from_slice(&body) {
        Ok(request) => h.queue.admit(request).await,
        Err(_) => invalid_request(),
    }
}

#[tokio::main]
async fn main() -> Result<(), String> {
    let args = env::args().skip(1).collect::<Vec<_>>();
    let (artifact, seed, inspect) =
        match args.as_slice() {
            [artifact] => (artifact, None, false),
            [artifact, flag] if flag == "--inspect-infra" => (artifact, None, true),
            [artifact, flag, file]
                if flag == "--seed" && env::var("FULFILLMENT_SETUP").as_deref() == Ok("1") =>
            {
                (artifact, Some(file), false)
            }
            _ => return Err(
                "usage: fulfillment ARTIFACT [--seed FILE | --inspect-infra] (setup requires FULFILLMENT_SETUP=1)"
                    .into(),
            ),
        };
    let bytes = std::fs::read(artifact).map_err(|e| e.to_string())?;
    let url = env::var("COHESIVE_POSTGRES_URL").map_err(|_| "missing COHESIVE_POSTGRES_URL")?;
    let deployment = PostgresDeployment::load(&bytes)?;
    let capacity = deployment.admission_capacity();
    let pg = Arc::new(match env::var("COHESIVE_INVENTORY_PORT") {
        Ok(port) => deployment.connect_resources(
            ("primary", &url),
            &[(
                "inventory",
                port.parse().map_err(|_| "invalid inventory port")?,
            )],
        )?,
        Err(_) => deployment.connect(&url)?,
    });
    if let Some(file) = seed {
        return seed::initialize(&pg, file).await;
    }
    if inspect {
        let report = pg.inspect_infra().await?;
        println!("{}", json!(report));
        return report.verify();
    }
    pg.verify().await?;
    let queue = queue::Queue::start(pg.clone(), capacity).await?;
    let router = Router::new()
        .route("/orders", post(draft))
        .route(
            "/orders/{id}",
            get(|State(h), Path(id)| point(h, "order", id)),
        )
        .route(
            "/orders/{id}/details",
            get(|State(h), Path(id)| read(h, id, View::Details)),
        )
        .route(
            "/orders/{id}/availability",
            get(|State(h), Path(id)| read(h, id, View::Availability)),
        )
        .route(
            "/inventory/{sku}",
            get(|State(h), Path(id)| point(h, "stock", id)),
        )
        .route("/orders/{id}/submit", post(submit))
        .route("/fulfillment", post(admit))
        .route(
            "/fulfillment/results/{id}",
            get(|State(h): State<Host>, Path(id): Path<String>| async move {
                h.queue.result(&id).await
            }),
        )
        .with_state(Host { pg, queue });
    let addr = env::var("COHESIVE_ADDR").unwrap_or_else(|_| "127.0.0.1:8080".into());
    let listener = tokio::net::TcpListener::bind(addr)
        .await
        .map_err(|e| e.to_string())?;
    println!(
        "listening http://{}",
        listener.local_addr().map_err(|e| e.to_string())?
    );
    axum::serve(listener, router)
        .await
        .map_err(|e| e.to_string())
}
