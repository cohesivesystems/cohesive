//! One SQL statement per grouped read. Stream a bounded result, then project
//! list or detail without changing the inputs to any window.
use super::{Application, Binding, PostgresApplication, Result, Row, infra::GroupPolicy};
use crate::{
    host::http,
    plan::{query::sql::ordered, runtime::ProblemCode, valid_id, view::grouped::Groups},
};
use axum::{http::StatusCode as Status, response::Response};
use futures_util::TryStreamExt;
use serde::Serialize;
use serde_json::value::RawValue;
use sqlx::{AssertSqlSafe, SqlSafeStr, SqlStr, types::Json};
use std::{collections::BTreeSet, sync::Arc};

#[derive(Clone, Serialize)]
pub(super) struct Route {
    #[serde(flatten)]
    policy: GroupPolicy,
    query: String,
    revision: String,
    #[serde(skip)]
    sql: SqlStr,
    #[serde(skip)]
    groups: Arc<Groups>,
}

pub(super) fn link(
    app: &Application,
    binding: &Binding,
    paths: &mut Vec<(String, String)>,
    specs: Option<Vec<(GroupPolicy, &RawValue)>>,
) -> Result<Vec<Route>> {
    if specs.as_ref().is_some_and(Vec::is_empty) {
        return Err("empty grouped read list".into());
    }
    let stores = &binding.infrastructure;
    let mut ids = BTreeSet::new();
    let mut routes = Vec::new();
    for (policy, model) in specs.unwrap_or_default() {
        let (groups, q) = Groups::bind(app, &policy, model.get())?;
        if !ids.insert(q.id().to_owned()) {
            return Err("duplicate grouped query identity".into());
        }
        for (name, path) in [
            (policy.name.clone(), policy.path.clone()),
            (
                format!("{}-detail", policy.name),
                format!("{}/{{id}}", policy.path),
            ),
        ] {
            if !valid_id(&name) || binding.route_taken(app, paths, &name, &path) {
                return Err(format!("{name}: invalid or overlapping grouped route"));
            }
            paths.push((name, path));
        }
        let sql = ordered::compile(
            &q,
            app,
            stores.read_tables.as_deref().unwrap_or_default(),
            &stores.placements,
            policy.max_rows,
        )?;
        routes.push(Route {
            policy,
            query: q.id().to_owned(),
            revision: q.revision().into(),
            sql: AssertSqlSafe(Arc::<str>::from(sql)).into_sql_str(),
            groups: Arc::new(groups),
        });
    }
    Ok(routes)
}

impl Route {
    pub(super) fn keys(&self, path: &str) -> Option<(String, Option<String>)> {
        if let Some((_, key)) = http::key(&self.policy.path, path, true) {
            return Some((key, None));
        }
        let (base, detail) = path.rsplit_once('/')?;
        Some((
            http::key(&self.policy.path, base, true)?.1,
            Some(http::opaque_segment(detail)?),
        ))
    }

    async fn execute(
        &self,
        host: &PostgresApplication,
        (key, detail): (String, Option<String>),
    ) -> Result<Option<Vec<u8>>> {
        let mut result = sqlx::query_scalar::<_, Option<Json<Box<RawValue>>>>(self.sql.clone())
            .bind(key)
            .fetch(&host.pool);
        let mut rows = Vec::<Row>::new();
        let mut remaining = self.policy.max_bytes;
        while let Some(payload) = result.try_next().await.map_err(super::database)? {
            let Json(raw) = payload.ok_or("non-unique window order")?;
            remaining = remaining
                .checked_sub(raw.get().len() as u64)
                .ok_or("grouped read byte limit")?;
            if rows.len() as u64 >= self.policy.max_rows {
                return Err("grouped read row limit".into());
            }
            rows.push(serde_json::from_str(raw.get()).map_err(|e| e.to_string())?);
        }
        let Some(body) = self
            .groups
            .project(&self.policy, &rows, detail.as_deref())?
        else {
            return Ok(None);
        };
        let bytes = serde_json::to_vec(&body).map_err(|e| e.to_string())?;
        if bytes.len() as u64 > self.policy.max_bytes {
            return Err("grouped response byte limit".into());
        }
        Ok(Some(bytes))
    }

    pub(super) async fn respond(
        &self,
        host: &PostgresApplication,
        rev: &str,
        keys: (String, Option<String>),
    ) -> Response {
        match self.execute(host, keys).await {
            Ok(Some(bytes)) => http::reply_bytes(Status::OK, bytes, rev),
            Ok(None) => http::not_found(rev),
            Err(reason) => {
                eprintln!("grouped read {} failed: {reason}", self.policy.name);
                http::failure(ProblemCode::ExecutionFailed, rev)
            }
        }
    }
}
