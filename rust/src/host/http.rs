//! HTTP routing, revision pinning and single-key command execution.
use super::Host;
use crate::plan::{Failure, valid_id};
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
    /// Serve the declared routes at `COHESIVE_ADDR` (default `127.0.0.1:8787`).
    ///
    /// `started` is the caller's start instant for the startup timing log. This
    /// future runs the listener until it stops. Keep a clone of [`Host`] to publish
    /// revisions concurrently. The prototype provides no authentication or TLS.
    ///
    /// # Errors
    ///
    /// Returns a diagnostic if binding the listener or serving the application
    /// fails. Individual application errors are returned as HTTP responses.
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
    bytes: Result<Bytes, axum::extract::rejection::BytesRejection>,
) -> Response {
    let live = match host.0.read() {
        Ok(live) => live,
        Err(poison) => {
            return reply(
                StatusCode::SERVICE_UNAVAILABLE,
                json!({"error":"application unavailable"}),
                &poison.get_ref().plan.revision,
            );
        }
    };
    let plan = &live.plan;
    let error = |code, message: &str| reply(code, json!({"error":message}), &plan.revision);
    // Clients that supply a revision pin it through commit. The header identifies
    // the model, so two reads with the same header can still see different stock.
    if let Some(expected) = headers.get("x-cohesive-revision")
        && expected.as_bytes() != plan.revision.as_bytes()
    {
        return error(
            StatusCode::PRECONDITION_FAILED,
            "application revision changed",
        );
    }
    // Route identity includes the method. A GET and POST may match the same URL.
    let path = uri.path();
    let get = plan
        .read
        .as_ref()
        .and_then(|read| key(&read.path, path).map(|(_, id)| (read, id)));
    let id = match (method, get, key(&plan.route, path)) {
        (Method::GET, Some((read, id)), _) => {
            let Some(entry) = live.rows.get(&(read.partition.clone(), id)) else {
                return error(StatusCode::NOT_FOUND, "unknown entity");
            };
            // Borrow one committed snapshot through serialization. Readers can share it.
            let Ok(row) = entry.read() else {
                return error(StatusCode::SERVICE_UNAVAILABLE, "repository unavailable");
            };
            return reply(StatusCode::OK, read.project(&row), &plan.revision);
        }
        (Method::POST, _, Some(id)) => id,
        (_, None, None) => return error(StatusCode::NOT_FOUND, "unknown route"),
        (_, get, post) => {
            let allow = match (get.is_some(), post.is_some()) {
                (true, true) => "GET, POST",
                (true, false) => "GET",
                _ => "POST",
            };
            let mut response = error(StatusCode::METHOD_NOT_ALLOWED, "method not allowed");
            response
                .headers_mut()
                .insert("allow", allow.parse().unwrap());
            return response;
        }
    };
    let Some(entry) = live.rows.get(&id) else {
        return error(StatusCode::NOT_FOUND, "unknown entity");
    };
    let bytes = match bytes {
        Ok(bytes) => bytes,
        Err(e) => return error(e.status(), &e.body_text()),
    };
    let raw = match serde_json::from_slice(&bytes) {
        Ok(raw) => raw,
        Err(e) => return error(StatusCode::BAD_REQUEST, &e.to_string()),
    };
    let (mut row, decision) = match plan.execute(raw, || {
        entry.write().map_err(|_| "repository unavailable".into())
    }) {
        Ok(result) => result,
        Err(Failure::Input(issues)) => {
            return reply(StatusCode::UNPROCESSABLE_ENTITY, issues, &plan.revision);
        }
        Err(Failure::Malformed(e)) => return error(StatusCode::BAD_REQUEST, &e),
        Err(Failure::Snapshot(e)) => return error(StatusCode::SERVICE_UNAVAILABLE, &e),
        Err(Failure::Execution(e)) => return error(StatusCode::INTERNAL_SERVER_ERROR, &e),
    };
    // Serialize while the decision still owns its candidate, then move that row
    // into storage before releasing the write lock. Network delivery happens later.
    // A lost HTTP response does not imply rollback. Never await I/O here.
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
