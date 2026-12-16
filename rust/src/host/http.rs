//! Native HTTP listener and common revision-pinned replies.
use crate::plan::{runtime::REVISION_HEADER, valid_id};
use axum::{
    Router,
    http::StatusCode,
    response::{IntoResponse, Response},
};
use serde::Serialize;
use std::time::Instant;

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
            (REVISION_HEADER, revision),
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
