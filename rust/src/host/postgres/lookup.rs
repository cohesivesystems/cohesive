//! A public point read with one optional, scope-exclusive keyed value.
//! The ledger owns existence. A missing lookup omits the member, while a
//! corrupt or non-unique match must never masquerade as an absent limit.
use super::{
    Action, Application, Binding, Json, PostgresApplication, Result, database, infra::LookupPlan,
    qualification,
};
use crate::{
    host::http,
    plan::{query::tables, runtime::ProblemCode},
    sql::Dialect,
};
use axum::{http::StatusCode, response::Response};
use serde::Serialize;
use sqlx::{AssertSqlSafe, SqlSafeStr, SqlStr};
use std::sync::Arc;

#[derive(Clone, Serialize)]
pub(super) struct Lookup {
    #[serde(flatten)]
    spec: LookupPlan,
    #[serde(skip)]
    sql: SqlStr,
    #[serde(skip)]
    pub(super) schema: String,
}

pub(super) fn link(
    app: &mut Application,
    binding: &Binding,
    specs: Option<Vec<LookupPlan>>,
) -> Result<Vec<Lookup>> {
    let Some(specs) = specs else {
        return Ok(Vec::new());
    };
    if specs.is_empty() {
        return Err("empty point lookup list".into());
    }
    let mut result = Vec::new();
    let mut used = std::collections::BTreeSet::new();
    for spec in specs {
        if !used.insert(spec.table.clone())
            || binding
                .infrastructure
                .read_tables
                .iter()
                .flatten()
                .any(|t| t.table == spec.table)
        {
            return Err(format!("duplicate lookup table {}", spec.table));
        }
        let sql = tables::point_lookup(app, &spec, result.len(), &binding.fingerprint)?;
        let quote = |n: &str| Dialect::Postgres.ddl_name(n).map_err(|e| e.to_string());
        let field = quote(&spec.field)?;
        let schema = format!(
            "CREATE TABLE IF NOT EXISTS public.{} ({} text PRIMARY KEY, {field} integer NOT NULL CHECK ({field} BETWEEN {} AND {}));\n",
            quote(&spec.table)?,
            quote(&spec.key)?,
            spec.minimum,
            spec.maximum
        );
        result.push(Lookup {
            spec,
            sql: AssertSqlSafe(Arc::<str>::from(sql)).into_sql_str(),
            schema,
        });
    }
    Ok(result)
}

impl Lookup {
    pub(super) async fn verify(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    ) -> Result<()> {
        let s = &self.spec;
        qualification::verify_columns(
            tx,
            "public",
            &s.table,
            vec![s.key.clone()],
            vec![
                (s.key.clone(), "text", true),
                (s.field.clone(), "int4", true),
            ],
        )
        .await
    }

    pub(super) async fn respond(
        &self,
        host: &PostgresApplication,
        operation: usize,
        key: &str,
        rev: &str,
    ) -> Response {
        let op = &host.app.ops[operation];
        let Action::Query(q) = &op.action else {
            unreachable!("linked point GET")
        };
        let plan = host.app.root(op.root);
        let invalid = |reason: &str| {
            eprintln!("point lookup {} failed: {reason}", self.spec.endpoint);
            http::failure(ProblemCode::ExecutionFailed, rev)
        };
        let rows = sqlx::query_as::<_, (Json, Option<String>, Option<i32>)>(self.sql.clone())
            .bind(key)
            .bind(&plan.entity)
            .bind(host.route(&plan.entity, key))
            .fetch_all(&host.pool)
            .await;
        let mut rows = match rows {
            Ok(rows) => rows,
            Err(e) => {
                eprintln!(
                    "point lookup {} failed: {}",
                    self.spec.endpoint,
                    database(e)
                );
                return http::failure(ProblemCode::RepositoryUnavailable, rev);
            }
        };
        let Some((body, matched, value)) = rows.pop() else {
            return http::not_found(rev);
        };
        if !rows.is_empty() {
            return invalid("non-unique key");
        }
        let mut result = match host
            .app
            .decode(plan, key, body)
            .and_then(|row| Ok(serde_json::json!(q.project(&row)?)))
        {
            Ok(body) => body,
            Err(e) => return invalid(&e),
        };
        match (matched, value) {
            (None, None) => (),
            (Some(id), Some(n))
                if id == key && (self.spec.minimum..=self.spec.maximum).contains(&i64::from(n)) =>
            {
                result[&self.spec.label] = n.into();
            }
            _ => return invalid("invalid lookup value"),
        }
        http::reply(StatusCode::OK, result, rev)
    }
}
