//! Native HTTP listener and common revision-pinned replies.
#[cfg(feature = "databases")]
mod cursor;
#[cfg(feature = "databases")]
mod pages;

use super::runtime::problem;
use crate::plan::{runtime::REVISION_HEADER, valid_id};
use crate::{
    Application,
    plan::{application::Route, runtime::ProblemCode},
};
use axum::{
    Router,
    http::{HeaderMap, Method, StatusCode, Uri},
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

/// Keep transport failures distinct from syntax errors in a fully read body.
pub(super) fn body_problem(error: axum::extract::rejection::BytesRejection) -> ProblemCode {
    if error.status() == StatusCode::PAYLOAD_TOO_LARGE {
        ProblemCode::BodyTooLarge
    } else {
        ProblemCode::UnreadableBody
    }
}

pub(super) fn reply(code: StatusCode, body: impl Serialize, revision: &str) -> Response {
    reply_bytes(
        code,
        serde_json::to_vec(&body).expect("scalar response"),
        revision,
    )
}

pub(super) fn reply_bytes(
    code: StatusCode,
    bytes: impl Into<axum::body::Body>,
    revision: &str,
) -> Response {
    (
        code,
        [
            ("content-type", "application/json"),
            (REVISION_HEADER, revision),
            ("cache-control", "no-store"),
        ],
        bytes.into(),
    )
        .into_response()
}

// Split before decoding. An escaped separator belongs to the opaque key,
// never to route syntax. The development profile uses ASCII keys throughout.
pub(super) fn opaque_segment(raw: &str) -> Option<String> {
    let value = decode(raw)?;
    (super::storage::opaque(&value) && !matches!(value.as_str(), "." | "..")).then_some(value)
}

fn decode(raw: &str) -> Option<String> {
    let mut bytes = raw.bytes();
    let mut decoded = Vec::with_capacity(raw.len());
    while let Some(b) = bytes.next() {
        decoded.push(if b == b'%' {
            let high = (bytes.next()? as char).to_digit(16)?;
            let low = (bytes.next()? as char).to_digit(16)?;
            (high * 16 + low) as u8
        } else {
            b
        });
    }
    String::from_utf8(decoded).ok()
}

// Match complete segments only. The planner checks placeholder order and uniqueness.
pub(super) fn key(route: &str, path: &str, opaque: bool) -> Option<(String, String)> {
    let mut parts = path.split('/');
    let (mut partition, mut id) = ("", "");
    for segment in route.split('/') {
        let part = parts.next()?;
        match segment {
            "{partition}" if valid_id(part) => partition = part,
            "{id}" if opaque || valid_id(part) => id = part,
            "{partition}" | "{id}" => return None,
            literal if literal == part => (),
            _ => return None,
        }
    }
    if parts.next().is_some() {
        return None;
    }
    let id = if opaque && route.contains("{id}") {
        opaque_segment(id)?
    } else {
        id.to_owned()
    };
    Some((partition.to_owned(), id))
}

// Receipt-backed resource APIs hide both missing rows and unknown routes
// behind the same empty 404. Keep the revision pin on this response too.
pub(super) fn not_found(revision: &str) -> Response {
    empty(StatusCode::NOT_FOUND, revision)
}

pub(super) fn empty(status: StatusCode, revision: &str) -> Response {
    (
        status,
        [(REVISION_HEADER, revision), ("cache-control", "no-store")],
    )
        .into_response()
}

pub(super) fn failure(code: ProblemCode, rev: &str) -> Response {
    let (status, body) = problem(code);
    reply(status, body, rev)
}

pub(super) fn check_revision(rev: &str, headers: &HeaderMap) -> Result<(), Response> {
    let mut pins = headers.get_all(REVISION_HEADER).iter();
    let pin = pins.next();
    if pins.next().is_some() {
        return Err(failure(ProblemCode::DuplicateRevision, rev));
    }
    if pin.is_some_and(|value| value.as_bytes() != rev.as_bytes()) {
        return Err(failure(ProblemCode::RevisionMismatch, rev));
    }
    Ok(())
}

// Only explicitly declared verbs participate, including when two verbs share a path.
pub(super) fn select<'a>(
    app: &'a Application,
    headers: &HeaderMap,
    method: &Method,
    uri: &Uri,
) -> Result<(&'a Route, String, String), Response> {
    let mut rev = app.revision.as_str();
    let mut get = false;
    let mut post = false;
    for route in &app.routes {
        let Some((partition, id)) = key(&route.path, uri.path(), app.receipts.is_some()) else {
            continue;
        };
        rev = route.revision(app);
        get |= route.get;
        post |= !route.get;
        if method != if route.get { Method::GET } else { Method::POST } {
            continue;
        }
        check_revision(rev, headers)?;
        return Ok((route, partition, id));
    }
    check_revision(rev, headers)?;
    if !get && !post {
        return Err(if app.receipts.is_some() {
            not_found(rev)
        } else {
            failure(ProblemCode::UnknownRoute, rev)
        });
    }
    let allow = if get && post {
        "GET, POST"
    } else if get {
        "GET"
    } else {
        "POST"
    };
    Err(method_not_allowed(allow, rev))
}

pub(super) fn method_not_allowed(allow: &'static str, rev: &str) -> Response {
    let mut response = failure(ProblemCode::MethodNotAllowed, rev);
    response
        .headers_mut()
        .insert("allow", allow.parse().unwrap());
    response
}

#[tokio::test]
async fn body_failures_preserve_the_transport_status() {
    use axum::{
        body::{Body, Bytes},
        extract::{FromRequest, Request},
    };
    use futures_util::stream;
    let broken = Body::from_stream(stream::once(async {
        Err::<Bytes, _>(std::io::Error::from(std::io::ErrorKind::UnexpectedEof))
    }));
    for (body, code) in [
        (broken, ProblemCode::UnreadableBody),
        (
            Body::from(vec![0; 2 * 1024 * 1024 + 1]),
            ProblemCode::BodyTooLarge,
        ),
    ] {
        let rejection = Bytes::from_request(Request::new(body), &())
            .await
            .unwrap_err();
        assert_eq!(rejection.status().as_u16(), code.status());
        assert_eq!(body_problem(rejection), code);
    }
}
