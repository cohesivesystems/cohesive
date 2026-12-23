//! Whole-result replacement per text argument. Only the optional serving
//! binding needs a route. The prepared evaluator never consults a router.
use super::{
    Check, Kind, Row, Target, Value,
    application::{Action, Application, HttpBinding},
    infra::{KeyedPlan, KeyedResult},
    model::check_target,
    publication::PagePublication,
    query::QueryPlan,
    view::{Projected, View},
};
use serde_json::Value as Json;
use std::sync::Arc;

/// Prepared relational computation over trusted, complete source snapshots.
/// Cloning shares the immutable query and all prepared projection paths.
#[derive(Clone)]
pub struct KeyedEvaluator {
    pub(crate) query: Arc<QueryPlan>,
    target: Option<Target>,
    output: Output,
}

#[derive(Clone)]
enum Output {
    Rows { max_rows: u64, max_bytes: u64 },
    Ordered(Arc<View>),
}

impl KeyedEvaluator {
    fn prepare(query: Arc<QueryPlan>, plan: &KeyedPlan) -> Check<Self> {
        check_target(&plan.target)?;
        if plan.target.id.trim_ascii().is_empty()
            || plan.target.id.contains('\0')
            || query.target != plan.query
        {
            return Err("invalid materialization identity or query reference".into());
        }
        if query.params.0.is_empty()
            || !query
                .params
                .0
                .iter()
                .all(|(_, k)| matches!(k, Kind::Text | Kind::Flag | Kind::Integer | Kind::Enum(_)))
        {
            return Err("expected a nonempty key of scalar query parameters".into());
        }
        let output = match &plan.result {
            KeyedResult::Rows(0, _) | KeyedResult::Rows(_, 0) => {
                return Err("keyed result budgets must be positive".into());
            }
            KeyedResult::Rows(rows, bytes) => Output::Rows {
                max_rows: *rows,
                max_bytes: *bytes,
            },
            KeyedResult::Ordered(policy) => {
                Output::Ordered(Arc::new(View::projector(&query.result, policy.clone())?))
            }
        };
        Ok(Self {
            query,
            target: Some(plan.target.clone()),
            output,
        })
    }

    pub(crate) fn standalone(query: &str, plan: &KeyedPlan) -> Check<Self> {
        Self::prepare(Arc::new(QueryPlan::embedded(query)?), plan)
    }

    // Older artifacts define the computation through a route. Resolve once
    // and require the destination's restricted document layout.
    pub(crate) fn reader(app: &Application, name: &str) -> Check<(usize, Self)> {
        let route = app
            .routes
            .iter()
            .find(|r| r.name == name)
            .ok_or("missing publication endpoint")?;
        match (&route.binding, &app.ops[route.operation].action) {
            (HttpBinding::View(view), Action::Catalog(query)) if view.publishable() => Ok((
                route.operation,
                Self {
                    query: query.clone(),
                    target: None,
                    output: Output::Ordered(view.clone()),
                },
            )),
            _ => Err("expected a bounded ordered catalog view".into()),
        }
    }

    pub(crate) fn link(app: &Application, publication: &PagePublication) -> Check<(usize, Self)> {
        let reader = publication
            .endpoint
            .as_deref()
            .map(|name| Self::reader(app, name))
            .transpose()?;
        let Some(plan) = &publication.computation else {
            return reader.ok_or_else(|| "missing keyed computation".into());
        };
        let (operation, query) = app
            .queries()
            .find(|(_, q)| q.target == plan.query)
            .ok_or("missing publication query")?;
        let prepared = Self::prepare(query.clone(), plan)?;
        if let Output::Ordered(view) = &prepared.output
            && !view.publishable()
        {
            return Err("expected bounded flat array view".into());
        }
        if let Some((read_op, read)) = reader {
            if operation != read_op
                || !matches!((&prepared.output, &read.output),
                (Output::Ordered(a), Output::Ordered(b)) if a == b)
            {
                return Err("publication reader mismatch".into());
            }
            return Ok((
                operation,
                Self {
                    output: read.output,
                    ..prepared
                },
            ));
        }
        Ok((operation, prepared))
    }

    /// Logical materialization name and revision. Older route-only bindings
    /// carry no independent materialization identity.
    pub fn identity(&self) -> Option<(&str, u64)> {
        self.target.as_ref().map(|t| (t.id.as_str(), t.revision))
    }

    pub(crate) fn text_key(&self) -> bool {
        matches!(self.query.params.0.as_slice(), [(_, Kind::Text)])
    }

    pub(crate) fn arguments(key: String) -> Row {
        vec![Value::Text(key)]
    }

    // The catalog argument decoder owns field names, enum membership and i64 bounds.
    pub(crate) fn key_row(&self, partition: &str, key: Json) -> Check<Row> {
        let Json::Object(fields) = key else {
            return Err("expected named key arguments".into());
        };
        self.query.arguments(partition, fields)
    }

    /// Return the complete value and its byte budget. The destination
    /// measures its actual encoding before accepting the replacement.
    pub(crate) fn result(&self, rows: Vec<Row>) -> Check<(Json, u64)> {
        match &self.output {
            Output::Rows {
                max_rows,
                max_bytes,
            } => {
                if rows.len() as u64 > *max_rows {
                    return Err("keyed result exceeds row budget".into());
                }
                Ok((Json::Array(self.query.normalized_rows(rows)), *max_bytes))
            }
            Output::Ordered(view) => {
                let Projected::Body(body) = view.project(rows)? else {
                    return Err("missing or oversized keyed result".into());
                };
                Ok((body, view.max_bytes))
            }
        }
    }
}
