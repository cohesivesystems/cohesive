//! HTTP routing, revision pinning and single-key command execution.
use super::Host;
use crate::plan::valid_id;
use axum::{
    Router,
    body::Bytes,
    extract::State,
    http::{HeaderMap, Method, StatusCode, Uri},
    response::{IntoResponse, Response},
};
use serde::Serialize;
use serde_json::json;
use std::time::Instant;

impl Host {
    /// Serve HTTP on COHESIVE_ADDR, defaulting to loopback.
    pub async fn serve(self, started: Instant) -> Result<(), String> {
        let address =
            std::env::var("COHESIVE_ADDR").unwrap_or_else(|_| "127.0.0.1:8787".to_owned());
        let listener = tokio::net::TcpListener::bind(&address)
            .await
            .map_err(|e| e.to_string())?;
        eprintln!(
            "listening http://{} startup={:?}",
            listener.local_addr().unwrap(),
            started.elapsed()
        );
        axum::serve(listener, Router::new().fallback(request).with_state(self))
            .await
            .map_err(|e| e.to_string())
    }
}

fn reply(code: StatusCode, body: impl Serialize, revision: &str) -> Response {
    (
        code,
        [
            ("content-type", "application/json"),
            ("x-cohesive-revision", revision),
            ("cache-control", "no-store"),
        ],
        serde_json::to_vec(&body).expect("scalar response"),
    )
        .into_response()
}

// Match complete segments only. The planner checks placeholder order and uniqueness.
fn key(route: &str, path: &str) -> Option<(String, String)> {
    let mut parts = path.split('/');
    let (mut partition, mut id) = ("", "");
    for segment in route.split('/') {
        let part = parts.next()?;
        match segment {
            "{partition}" if valid_id(part) => partition = part,
            "{id}" if valid_id(part) => id = part,
            "{partition}" | "{id}" => return None,
            literal if literal == part => (),
            _ => return None,
        }
    }
    if parts.next().is_some() {
        return None;
    }
    Some((partition.to_owned(), id.to_owned()))
}

async fn request(
    State(host): State<Host>,
    method: Method,
    uri: Uri,
    headers: HeaderMap,
    bytes: Bytes,
) -> Response {
    let Ok(live) = host.0.read() else {
        return StatusCode::SERVICE_UNAVAILABLE.into_response();
    };
    let plan = &live.plan;
    let error = |code, message: &str| reply(code, json!({"error":message}), &plan.revision);
    // Compare under the same lease as the commit. A stale client cannot run new rules.
    if let Some(expected) = headers.get("x-cohesive-revision")
        && expected.as_bytes() != plan.revision.as_bytes()
    {
        return error(
            StatusCode::PRECONDITION_FAILED,
            "application revision changed",
        );
    }
    if let Some(read) = &plan.read
        && let Some((_, id)) = key(&read.path, uri.path())
    {
        if method == Method::GET {
            let Some(entry) = live.rows.get(&(read.partition.clone(), id)) else {
                return error(StatusCode::NOT_FOUND, "unknown entity");
            };
            let Ok(row) = entry.lock() else {
                return error(StatusCode::SERVICE_UNAVAILABLE, "repository unavailable");
            };
            return reply(StatusCode::OK, read.project(&row), &plan.revision);
        }
        if key(&plan.route, uri.path()).is_none() {
            return error(StatusCode::METHOD_NOT_ALLOWED, "expected GET");
        }
    }
    let Some(id) = key(&plan.route, uri.path()) else {
        return error(StatusCode::NOT_FOUND, "unknown route");
    };
    if method != Method::POST {
        return error(StatusCode::METHOD_NOT_ALLOWED, "expected POST");
    }
    let Some(entry) = live.rows.get(&id) else {
        return error(StatusCode::NOT_FOUND, "unknown entity");
    };
    let raw = match serde_json::from_slice(&bytes) {
        Ok(raw) => raw,
        Err(e) => return error(StatusCode::BAD_REQUEST, &e.to_string()),
    };
    let cmd = match plan.command_row(raw) {
        Ok(cmd) => cmd,
        Err(issues) if plan.structured_errors() => {
            return reply(StatusCode::UNPROCESSABLE_ENTITY, issues, &plan.revision);
        }
        Err(issues) => return error(StatusCode::BAD_REQUEST, &issues.first()),
    };
    let Ok(mut row) = entry.lock() else {
        return error(StatusCode::SERVICE_UNAVAILABLE, "repository unavailable");
    };
    let decision = match plan.decide(&row, &cmd) {
        Ok(d) => d,
        Err(e) => return error(StatusCode::INTERNAL_SERVER_ERROR, &e),
    };
    // The lock is the adapter's single-key transaction boundary. Never await I/O here.
    let response = reply(
        StatusCode::from_u16(decision.status()).unwrap(),
        decision.response(plan),
        &plan.revision,
    );
    if decision.applied {
        *row = decision.after
    }
    response
}
