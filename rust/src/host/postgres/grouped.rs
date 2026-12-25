//! One SQL statement per grouped read. Stream a bounded result, then project
//! list or detail without changing the inputs to any window.
use super::{Application, Binding, PostgresApplication, Result, Row, infra::GroupPolicy};
use crate::{
    host::http,
    plan::{
        query::sql::ordered,
        runtime::ProblemCode,
        valid_id,
        view::{Projected, grouped::Groups},
    },
};
use axum::response::Response;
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

    // SQLSTATE class 22 includes checked arithmetic overflow. Decoding
    // failures and data exceptions are independent of repository availability.
    fn sql_failure(&self, error: sqlx::Error) -> ProblemCode {
        let code = match &error {
            sqlx::Error::ColumnDecode { .. } | sqlx::Error::Decode(_) => {
                ProblemCode::ExecutionFailed
            }
            sqlx::Error::Database(db) if db.code().is_some_and(|c| c.starts_with("22")) => {
                ProblemCode::ExecutionFailed
            }
            _ => ProblemCode::RepositoryUnavailable,
        };
        eprintln!(
            "grouped read {} failed: {}",
            self.policy.name,
            super::database(error)
        );
        code
    }

    async fn execute(
        &self,
        host: &PostgresApplication,
        (key, detail): (String, Option<String>),
    ) -> std::result::Result<Projected, ProblemCode> {
        let invalid = |reason: &str| {
            eprintln!("grouped read {} failed: {reason}", self.policy.name);
            ProblemCode::ExecutionFailed
        };
        let mut result = sqlx::query_scalar::<_, Option<Json<Box<RawValue>>>>(self.sql.clone())
            .bind(key)
            .fetch(&host.pool);
        let mut rows = Vec::<Row>::new();
        let mut remaining = self.policy.max_bytes;
        while let Some(payload) = result.try_next().await.map_err(|e| self.sql_failure(e))? {
            let Json(raw) = payload.ok_or_else(|| invalid("non-unique window order"))?;
            if rows.len() as u64 >= self.policy.max_rows || raw.get().len() as u64 > remaining {
                return Ok(Projected::TooLarge);
            }
            remaining -= raw.get().len() as u64;
            rows.push(serde_json::from_str(raw.get()).map_err(|_| invalid("invalid result row"))?);
        }
        self.groups
            .project(&self.policy, &rows, detail.as_deref())
            .map_err(|e| invalid(&e))
    }

    pub(super) async fn respond(
        &self,
        host: &PostgresApplication,
        rev: &str,
        keys: (String, Option<String>),
    ) -> Response {
        match self.execute(host, keys).await {
            Ok(projected) => super::http::view_reply(projected, self.policy.max_bytes, rev),
            Err(code) => http::failure(code, rev),
        }
    }
}
