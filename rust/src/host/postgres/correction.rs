//! External row corrections are separate from ledger commands. A declared
//! primary key selects one row, and PUT changes only the granted column.
//! Scale conversion and legacy writer synchronization belong to the adapter.
use super::{Application, Binding, PostgresApplication, Result, database, infra::Correction};
use crate::{
    host::http,
    plan::{
        MAX_SAFE, application::overlaps, query::tables, runtime::ProblemCode, strict, valid_id,
    },
};
use axum::{
    body::Bytes,
    http::{HeaderMap, Method, StatusCode as Status},
    response::Response,
};
use serde::Serialize;
use serde_json::{Value, json};
use sqlx::{AssertSqlSafe, SqlSafeStr, SqlStr};
use std::sync::Arc;

#[derive(Clone, Serialize)]
pub(super) struct Route {
    #[serde(flatten)]
    spec: Correction,
    #[serde(skip)]
    read: SqlStr,
    #[serde(skip)]
    write: SqlStr,
}

pub(super) fn link(
    app: &Application,
    binding: &Binding,
    specs: Option<Vec<Correction>>,
) -> Result<Vec<Route>> {
    if specs.as_ref().is_some_and(Vec::is_empty) {
        return Err("empty correction list".into());
    }
    let tables = binding
        .infrastructure
        .read_tables
        .as_deref()
        .unwrap_or_default();
    let mut routes = Vec::new();
    let mut paths = Vec::new();
    for spec in specs.unwrap_or_default() {
        let path = format!("{}{}", spec.base, "/{id}".repeat(spec.keys.len()));
        let conflicts = |other: &str| overlaps(other, &path, true);
        if !valid_id(&spec.name)
            || !valid_id(&spec.label)
            || !spec
                .base
                .strip_prefix('/')
                .is_some_and(|s| s.split('/').all(valid_id))
            || spec.minimum > spec.maximum
            || spec.minimum.unsigned_abs() > MAX_SAFE
            || spec.maximum.unsigned_abs() > MAX_SAFE
            || app
                .routes
                .iter()
                .any(|r| r.name == spec.name || conflicts(&r.path))
            || binding
                .stream_gets
                .iter()
                .flatten()
                .any(|r| r.name == spec.name)
            || binding.controls.keys().any(|p| conflicts(p))
            || binding
                .infrastructure
                .pages()
                .any(|p| p.control.as_deref().is_some_and(conflicts))
            || binding
                .backfill
                .iter()
                .any(|b| b.paths.iter().any(|p| conflicts(p)))
            || paths
                .iter()
                .any(|(n, p): &(String, String)| n == &spec.name || conflicts(p))
        {
            return Err(format!("{}: invalid or overlapping correction", spec.name));
        }
        let table = tables
            .iter()
            .find(|t| {
                t.subject == spec.subject
                    && t.keys == spec.keys
                    && t.writable.as_ref() == Some(&spec.field)
            })
            .ok_or_else(|| format!("{}: missing exact correction grant", spec.name))?;
        let (read, write) = tables::correction(table, &spec.field)?;
        let sql = |s| AssertSqlSafe(Arc::<str>::from(s)).into_sql_str();
        paths.push((spec.name.clone(), path));
        routes.push(Route {
            spec,
            read: sql(read),
            write: sql(write),
        });
    }
    for t in tables {
        if t.writable.is_some() && !routes.iter().any(|r| r.spec.subject == t.subject) {
            return Err(format!("{}: unused correction grant", t.table));
        }
    }
    Ok(routes)
}

fn replacement(spec: &Correction, bytes: &[u8]) -> Option<i64> {
    let Value::Object(data) = strict::request(bytes).ok()? else {
        return None;
    };
    let value = data.get(&spec.label)?.as_i64()?;
    (data.len() == 1 && (spec.minimum..=spec.maximum).contains(&value)).then_some(value)
}

impl Route {
    pub(super) fn keys(&self, path: &str) -> Option<Vec<String>> {
        let suffix = path.strip_prefix(&self.spec.base)?.strip_prefix('/')?;
        let mut parts = suffix.split('/');
        let mut keys = Vec::with_capacity(self.spec.keys.len());
        for _ in &self.spec.keys {
            keys.push(http::opaque_segment(parts.next()?)?);
        }
        parts.next().is_none().then_some(keys)
    }

    // The database primary key is verified before serving. Never read back
    // in a second statement where a concurrent scanner could replace our value.
    async fn execute(
        &self,
        host: &PostgresApplication,
        keys: Vec<String>,
        value: Option<i64>,
    ) -> std::result::Result<Option<i64>, ProblemCode> {
        let unavailable = |error| {
            eprintln!("correction {} failed: {}", self.spec.name, database(error));
            ProblemCode::RepositoryUnavailable
        };
        let mut query = match value {
            Some(n) => sqlx::query_scalar(self.write.clone()).bind(n),
            None => sqlx::query_scalar(self.read.clone()),
        };
        for key in keys {
            query = query.bind(key);
        }
        let Some(expected) = value else {
            return match query
                .fetch_optional(&host.pool)
                .await
                .map_err(unavailable)?
            {
                None => Ok(None),
                Some(Some(n)) if (self.spec.minimum..=self.spec.maximum).contains(&n) => {
                    Ok(Some(n))
                }
                Some(_) => {
                    eprintln!(
                        "correction {}: stored value outside declared range",
                        self.spec.name
                    );
                    Err(ProblemCode::CorrectionMismatch)
                }
            };
        };
        // A nullable precise column can be rewritten to NULL by a trigger.
        // Only commit an exact match. Release the row lock before replying.
        let mut tx = host.pool.begin().await.map_err(unavailable)?;
        let result = query.fetch_optional(&mut *tx).await;
        if matches!(result, Ok(Some(Some(n))) if n == expected) {
            tx.commit().await.map_err(unavailable)?;
            return Ok(Some(expected));
        }
        tx.rollback().await.map_err(unavailable)?;
        match result {
            Ok(None) => Ok(None),
            Ok(Some(_)) => {
                eprintln!(
                    "correction {}: database rewrote replacement",
                    self.spec.name
                );
                Err(ProblemCode::CorrectionMismatch)
            }
            Err(error) => Err(unavailable(error)),
        }
    }

    pub(super) async fn respond(
        &self,
        host: &PostgresApplication,
        rev: &str,
        method: Method,
        headers: HeaderMap,
        bytes: std::result::Result<Bytes, ProblemCode>,
        keys: Vec<String>,
    ) -> Response {
        if let Err(r) = http::check_revision(rev, &headers) {
            return r;
        }
        let body = match bytes {
            Ok(bytes) => bytes,
            Err(code) => return http::failure(code, rev),
        };
        let input = match method {
            Method::GET if body.is_empty() => None,
            Method::GET => return http::failure(ProblemCode::UnexpectedBody, rev),
            Method::PUT => {
                if let Err((status, problem)) = super::http::json_media(&headers) {
                    return http::reply(status, problem, rev);
                }
                let Some(value) = replacement(&self.spec, &body) else {
                    return http::reply(
                        Status::BAD_REQUEST,
                        json!({"code":"invalidCorrection"}),
                        rev,
                    );
                };
                Some(value)
            }
            _ => {
                let mut r = http::reply(Status::METHOD_NOT_ALLOWED, Value::Null, rev);
                r.headers_mut()
                    .insert("allow", axum::http::HeaderValue::from_static("GET, PUT"));
                return r;
            }
        };
        match self.execute(host, keys, input).await {
            Ok(Some(n)) => http::reply(Status::OK, json!({(&self.spec.label): n}), rev),
            Ok(None) => http::not_found(rev),
            Err(code) => http::failure(code, rev),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn stock() -> Correction {
        serde_json::from_value(json!({
            "name":"stock", "base":"/v2/stock", "subject":{"id":"stock","revision":1},
            "keys":["warehouse","sku"], "field":"units","label":"milli",
            "minimum":0,"maximum":2147483647000_i64
        }))
        .unwrap()
    }

    #[test]
    fn exact_one_integer_with_inclusive_limits() {
        let mut spec = stock();
        for n in [0, 375, spec.maximum] {
            assert_eq!(
                replacement(&spec, format!(r#"{{"milli":{n}}}"#).as_bytes()),
                Some(n)
            );
        }
        for body in [
            r#"{"milli":-1}"#,
            r#"{"milli":2147483647001}"#,
            r#"{"milli":1.5}"#,
            r#"{"milli":"1"}"#,
            r#"{"milli":true}"#,
            r#"{"milli":null}"#,
            r#"{"milli":1,"milli":2}"#,
            r#"{"milli":1,"other":2}"#,
            r#"{"other":1}"#,
            "[]",
            "{}",
            "",
        ] {
            assert_eq!(replacement(&spec, body.as_bytes()), None, "{body}");
        }
        spec.minimum = 1;
        assert_eq!(replacement(&spec, br#"{"milli":0}"#), None);
    }

    #[test]
    fn split_before_decoding_composite_keys() {
        let route = Route {
            spec: stock(),
            read: "".into_sql_str(),
            write: "".into_sql_str(),
        };
        assert_eq!(route.keys("/v2/stock/W37/a%2Fb").unwrap(), ["W37", "a/b"]);
        for path in [
            "/v2/stock/W37",
            "/v2/stock/W37/",
            "/v2/stock/W37/a/b",
            "/v2/stock/W37/%2E%2E",
            "/v2/stockX/W37/a",
            "/v2/stock/W37/%zz",
        ] {
            assert_eq!(route.keys(path), None, "{path}");
        }
    }

    #[test]
    fn update_only_the_exact_physical_column() {
        let mut t: crate::plan::infra::ReadTable = serde_json::from_value(json!({
            "subject":{"id":"stock","revision":1},"table":"supply","keys":["warehouse","sku"],
            "writable":"units","scaled":{"field":"units","precise":"units_milli","factor":1000}
        }))
        .unwrap();
        let (read, write) = tables::correction(&t, "units").unwrap();
        assert!(read.contains("COALESCE") && read.contains("1000"), "{read}");
        assert!(
            write.contains(r#"SET "units_milli" = $1"#) && write.contains(" RETURNING "),
            "{write}"
        );
        assert!(write.contains("$2") && write.contains("$3") && !write.contains("$4"));
        t.scaled = None;
        let (read, write) = tables::correction(&t, "units").unwrap();
        assert!(!read.contains("COALESCE") && write.contains(r#"SET "units" = $1"#));
    }
}
