//! A GET binding for one deployed rooted mapping. Parse before acquiring
//! either database. Only public, declared failures contain domain data.
use super::{check_revision, cursor::Cursors, decode, failure, method_not_allowed, serve};
use crate::{
    QueryLimits, RootedPlan, SqlxDriver,
    plan::{
        Object,
        rooted::{HttpPage, Mapped, PageError, PagePosition},
        runtime::{CursorPage, PageInfo, ProblemCode},
        window::{Start, Window},
    },
};
use axum::{
    Router,
    extract::State,
    http::{HeaderMap, Method, StatusCode, Uri},
    response::Response,
};
use serde_json::{Value as Json, json};
use std::{collections::HashMap, sync::Arc, time::Instant};

struct Service {
    cursors: Option<Cursors>,
    plan: RootedPlan,
    drivers: Vec<SqlxDriver>,
    limits: QueryLimits,
}

impl RootedPlan {
    /// Serve the declared GET on COHESIVE_ADDR. Supply one read-only driver
    /// per [Self::domains] entry. Budgets apply to all inputs, even for one row.
    /// # Errors
    /// Rejects an unpublished mapping, invalid bindings or listener failure.
    pub async fn serve_pages(
        self,
        drivers: Vec<SqlxDriver>,
        limits: QueryLimits,
    ) -> Result<(), String> {
        let started = Instant::now();
        let page = self.page().ok_or("no GET page declared")?;
        let cursors = matches!(page.position, Some(PagePosition::Cursor(_)))
            .then(|| Cursors::load(&self.revision))
            .transpose()?;
        self.check_drivers(&drivers, limits)?;
        let state = Arc::new(Service {
            plan: self,
            cursors,
            drivers,
            limits,
        });
        serve(Router::new().fallback(request).with_state(state), started).await
    }
}

fn form(raw: &str) -> Option<String> {
    if raw.contains('+') {
        decode(&raw.replace('+', " "))
    } else {
        decode(raw)
    }
}

// Preserve multiplicity, including duplicate spellings after decoding.
// Validate by contract order, independent of the order on the wire.
fn bind<'a>(
    page: &'a HttpPage,
    parameters: impl Iterator<Item = &'a str>,
    raw: &str,
    cursors: Option<&Cursors>,
) -> Result<(Object, Window<i64>), &'a PageError> {
    let invalid = &page.invalid_query;
    let mut fields = HashMap::<String, Option<&str>>::new();
    for field in raw.split('&').filter(|s| !s.is_empty()) {
        let (key, value) = field.split_once('=').unwrap_or((field, ""));
        let key = form(key).ok_or(invalid)?.to_ascii_lowercase();
        fields
            .entry(key)
            .and_modify(|v| *v = None)
            .or_insert(Some(value));
    }
    if page.position.is_some() && fields.contains_key("offset") {
        return Err(invalid);
    }
    let scalar = |name: &str| match fields.get(&name.to_ascii_lowercase()) {
        None => Ok(None),
        Some(Some(value)) => form(value).map(Some).ok_or(()),
        Some(None) => Err(()),
    };
    let number = |name: &str, default: u64, min: u64, max: u64| {
        let n = match scalar(name)? {
            None => default,
            Some(s) if s.bytes().all(|b| b.is_ascii_digit()) => s.parse().map_err(|_| ())?,
            _ => return Err(()),
        };
        if (min..=max).contains(&n) {
            Ok(n as usize)
        } else {
            Err(())
        }
    };
    let bad_cursor = page.invalid_cursor.as_ref().unwrap_or(invalid);
    let mut token = None;
    let offset = match &page.position {
        None => number(&page.offset, 0, 0, page.max_offset),
        Some(PagePosition::Skip(name)) => number(name, 0, 0, page.max_offset),
        Some(PagePosition::PageNumber(name)) => {
            number(name, 1, 1, page.max_offset + 1).map(|n| n - 1)
        }
        Some(PagePosition::Cursor(name)) => {
            token = scalar(name).map_err(|_| bad_cursor)?;
            Ok(0)
        }
    }
    .map_err(|_| invalid)?;
    let size = number(&page.page_size, page.default_size, 1, page.max_size)
        .map_err(|_| page.invalid_page_size.as_ref().unwrap_or(invalid))?;
    let mut args = Object::new();
    for name in parameters {
        if let Some(value) = scalar(name).map_err(|_| invalid)? {
            args.insert(name.into(), Json::String(value));
        }
    }
    let start = match token {
        Some(token) => Start::After(
            cursors
                .and_then(|c| c.decode(&args, &token))
                .ok_or(bad_cursor)?,
        ),
        None if matches!(page.position, Some(PagePosition::PageNumber(_))) => {
            let skip = offset
                .checked_mul(size)
                .filter(|n| *n <= page.max_offset as usize)
                .ok_or(invalid)?;
            Start::Offset(skip)
        }
        None => Start::Offset(offset),
    };
    Ok((args, Window { start, limit: size }))
}

async fn request(
    State(service): State<Arc<Service>>,
    method: Method,
    uri: Uri,
    headers: HeaderMap,
) -> Response {
    let plan = &service.plan;
    let revision = &plan.revision;
    if let Err(response) = check_revision(revision, &headers) {
        return response;
    }
    let page = plan.page().expect("published page");
    if uri.path() != page.path {
        return failure(ProblemCode::UnknownRoute, revision);
    }
    if method != Method::GET {
        return method_not_allowed("GET", revision);
    }
    let status = |error: &PageError| {
        StatusCode::from_u16(error.status as u16).expect("admitted client status")
    };
    let (args, window) = match bind(
        page,
        plan.parameters(),
        uri.query().unwrap_or_default(),
        service.cursors.as_ref(),
    ) {
        Ok(bound) => bound,
        Err(e) => return super::reply(status(e), json!({"code":e.code}), revision),
    };
    let limit = window.limit;
    match plan
        .read_live(&service.drivers, service.limits, &args, window)
        .await
    {
        Ok(Mapped::Rows {
            rows,
            first,
            last,
            more,
        }) => {
            let Some(cursors) = &service.cursors else {
                return super::reply(StatusCode::OK, rows, revision);
            };
            let cursor = |ordinal| cursors.encode(&args, ordinal);
            let page_info = PageInfo {
                has_next_page: more,
                limit: limit as u64,
                start_cursor: first.map(cursor),
                end_cursor: last.map(cursor),
            };
            super::reply(
                StatusCode::OK,
                CursorPage {
                    items: rows,
                    page_info,
                },
                revision,
            )
        }
        Ok(Mapped::Missing {
            relationship,
            reference_id,
        }) => {
            let e = &page.missing_relation;
            super::reply(
                status(e),
                json!({"code":e.code,"relationship":relationship,"referenceId":reference_id}),
                revision,
            )
        }
        Err(_) => failure(ProblemCode::QueryUnavailable, revision),
    }
}
