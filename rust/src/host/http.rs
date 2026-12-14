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
        serve(Router::new().fallback(request).with_state(self), started).await
    }
}

pub(super) async fn serve(router: Router, started: Instant) -> Result<(), String> {
    let address = std::env::var("COHESIVE_ADDR").unwrap_or_else(|_| "127.0.0.1:8787".to_owned());
    let listener = tokio::net::TcpListener::bind(&address)
        .await
        .map_err(|e| e.to_string())?;
    eprintln!(
        "listening http://{} startup={:?}",
        listener.local_addr().unwrap(),
        started.elapsed()
    );
    axum::serve(listener, router)
        .await
        .map_err(|e| e.to_string())
}

pub(super) fn reply(code: StatusCode, body: impl Serialize, revision: &str) -> Response {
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
pub(super) fn key(route: &str, path: &str) -> Option<(String, String)> {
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
    let create = plan.collection.as_ref().is_some_and(|c| c.path == path);
    let post = key(&plan.route, path);
    let lookup = |key| match live.index.lookup(key) {
        Ok(Some(row)) => Ok(row),
        Ok(None) => Err(error(StatusCode::NOT_FOUND, "unknown entity")),
        Err(e) => Err(error(StatusCode::SERVICE_UNAVAILABLE, e)),
    };
    if method == Method::GET
        && let Some((read, ref id)) = get
    {
        let entry = match lookup(&(read.partition.clone(), id.clone())) {
            Ok(entry) => entry,
            Err(response) => return response,
        };
        let Ok(row) = entry.read() else {
            return error(StatusCode::SERVICE_UNAVAILABLE, "repository unavailable");
        };
        return reply(StatusCode::OK, read.project(&row), &plan.revision);
    }
    if method != Method::POST || !(create || post.is_some()) {
        let allow = match (get.is_some(), create || post.is_some()) {
            (true, true) => "GET, POST",
            (true, false) => "GET",
            (false, true) => "POST",
            _ => return error(StatusCode::NOT_FOUND, "unknown route"),
        };
        let mut response = error(StatusCode::METHOD_NOT_ALLOWED, "method not allowed");
        response
            .headers_mut()
            .insert("allow", allow.parse().unwrap());
        return response;
    }
    let body = || match bytes {
        Ok(bytes) if plan.collection.is_some() && !bytes.is_empty() => {
            Err(error(StatusCode::BAD_REQUEST, "expected an empty body"))
        }
        Ok(bytes) => Ok(bytes),
        Err(e) => Err(error(e.status(), &e.body_text())),
    };
    if create {
        if let Err(response) = body() {
            return response;
        }
        let create = plan.collection.as_ref().expect("admitted initializer");
        let read = plan.read.as_ref().expect("admitted read");
        return match live
            .index
            .create(&read.partition, |id| create.candidate(plan, id))
        {
            Ok(id) => reply(StatusCode::CREATED, json!({"id":id}), &plan.revision),
            Err(e) => error(StatusCode::SERVICE_UNAVAILABLE, e),
        };
    }
    let mut key = post.expect("matched command");
    let projection = plan.collection.as_ref().and(plan.read.as_ref());
    if let Some(read) = projection {
        key.0.clone_from(&read.partition);
    }
    let entry = match lookup(&key) {
        Ok(entry) => entry,
        Err(response) => return response,
    };
    let raw = match body() {
        Err(response) => return response,
        Ok(_) if projection.is_some() => json!({}),
        Ok(bytes) => match serde_json::from_slice(&bytes) {
            Ok(raw) => raw,
            Err(e) => return error(StatusCode::BAD_REQUEST, &e.to_string()),
        },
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
    let status = StatusCode::from_u16(plan.statuses[decision.outcome_index()]).unwrap();
    let response = match projection {
        Some(read) if decision.applied => {
            reply(status, read.project(&decision.after), &plan.revision)
        }
        Some(_) => reply(status, json!({"code": decision.outcome()}), &plan.revision),
        None => reply(status, decision.response(plan), &plan.revision),
    };
    if decision.applied {
        *row = decision.after
    }
    response
}
