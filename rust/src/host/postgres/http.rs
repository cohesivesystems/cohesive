//! HTTP over the same receipt authority used by direct calls and workflow
//! steps. Direct commands get fresh occurrences. Workflow bindings retain
//! admission identities and expose only the declared result projection.
use super::{Action, Application, Json, Occurrence, PostgresApplication, Result, TaskError, json};
use crate::host::encoding;
use crate::{
    host::{
        http,
        runtime::{failure_reply, problem},
    },
    plan::{
        ErrorBody, Failure,
        application::{HttpBinding, Projection, Route},
        runtime::{Created, ProblemCode, Rejection},
        strict,
        view::{Projected, View},
    },
};
use axum::{
    Router,
    body::Bytes,
    extract::{State, rejection::BytesRejection},
    http::{HeaderMap, Method, StatusCode as Status, Uri, header::CONTENT_TYPE},
    response::Response,
};
use std::sync::Arc;

type Reply = (Status, Json);

/// This profile excludes raw decisions, unscoped workflows and raw catalogs.
/// In particular, a workflow's private initializer cannot become a create API.
pub(super) fn check(app: &Application) -> Result<()> {
    for route in &app.routes {
        match &app.ops[route.operation].action {
            Action::Workflow(_) if matches!(route.binding, HttpBinding::Transaction { .. }) => (),
            Action::Workflow(_) if route.admission().is_some() => (),
            Action::Catalog(_) if matches!(route.binding, HttpBinding::View(_)) => (),
            Action::Query(_) => (),
            Action::Create(_)
                if !app
                    .receipts
                    .as_ref()
                    .is_some_and(|r| r.creates.values().any(|&i| i == route.operation)) => {}
            Action::Command(_) if matches!(route.projection, Projection::Row(_)) => (),
            _ => return Err(format!("{}: unsupported receipt HTTP binding", route.name)),
        }
    }
    Ok(())
}

// All catalog views enforce the response budget on the bytes actually sent.
pub(super) fn view_reply(projected: Projected, max_bytes: u64, rev: &str) -> Response {
    let too_large = || {
        http::reply(
            Status::UNPROCESSABLE_ENTITY,
            json!({"code":"ReadResultTooLarge"}),
            rev,
        )
    };
    match projected {
        Projected::Missing => http::not_found(rev),
        Projected::TooLarge => too_large(),
        Projected::Body(body) => {
            let bytes = encoding::web(&body);
            if bytes.len() as u64 > max_bytes {
                too_large()
            } else {
                http::reply_bytes(Status::OK, bytes, rev)
            }
        }
    }
}

impl PostgresApplication {
    /// Mount the application's declared HTTP routes as the fallback of an
    /// Axum service. Explicit host routes have priority. Verify the deployment
    /// before serving. Workflow routes share a dispatcher for this host.
    /// # Errors
    /// Admission requires a deployment and a fresh local polling namespace.
    pub async fn http_router<S: Clone + Send + Sync + 'static>(
        self: &Arc<Self>,
    ) -> Result<Router<S>> {
        if self.app.routes.iter().any(|r| r.admission().is_some())
            || self
                .deployment
                .as_ref()
                .is_some_and(|b| b.flows.iter().any(|f| f.key.is_none()))
        {
            self.dispatcher
                .get_or_try_init(|| super::admission::Dispatcher::start(self))
                .await?;
        }
        self.start_publications().await?;
        self.start_publication()?;
        self.start_backfill();
        self.start_streams();
        Ok(Router::new().fallback(request).with_state(self.clone()))
    }

    async fn view_response(&self, route: &Route, view: &View, key: String) -> Result<Response> {
        let operation = route.operation;
        let Action::Catalog(query) = &self.app.ops[operation].action else {
            return Err("expected catalog view".into());
        };
        let projected = if let Some(target) = self
            .cutover
            .iter()
            .find(|p| p.plan.endpoint.as_deref() == Some(route.name.as_str()))
            && target.active()
        {
            let body = target.read(&key).await?;
            view.validate_page(&body)?;
            Projected::Body(body)
        } else {
            let rows = self
                .acquire_rows(operation, query, crate::KeyedEvaluator::arguments(key))
                .await?;
            view.project(rows)?
        };
        Ok(view_reply(projected, view.max_bytes, &self.app.revision))
    }

    async fn dispatch_http(
        &self,
        route: &Route,
        key: &str,
        headers: &HeaderMap,
        bytes: &[u8],
    ) -> Result<Option<Reply>> {
        let i = route.operation;
        let op = &self.app.ops[i];
        if !bytes.is_empty() && (route.fixed.is_some() || !matches!(op.action, Action::Command(_)))
        {
            return Ok(Some(problem(ProblemCode::UnexpectedBody)));
        }
        if let HttpBinding::Materialized { index, .. } = route.binding {
            use super::publication::PublishedRead;
            return Ok(match self.published(index, key).await? {
                PublishedRead::Snapshot(row) => row.map(|v| (Status::OK, v)),
                PublishedRead::Stale => Some(problem(ProblemCode::MaterializationStale)),
            });
        }
        if let HttpBinding::Transaction { query } = route.binding {
            let (code, body) = self.transaction_response(route, query, key).await?;
            let status = Status::from_u16(code).map_err(|_| "invalid transaction status")?;
            return Ok(Some((status, body)));
        }
        match &op.action {
            Action::Query(_) => Ok(self.point(i, key).await?.map(|v| (Status::OK, v))),
            Action::Create(_) => {
                let id = self.create_at(i, &route.name).await?;
                Ok(Some((Status::CREATED, json!(Created { id }))))
            }
            Action::Command(plan) => {
                let decoded;
                let cmd = if let Some(row) = &route.fixed {
                    row
                } else {
                    decoded = match decode(plan, headers, bytes) {
                        Ok(row) => row,
                        Err(reply) => return Ok(Some(reply)),
                    };
                    &decoded
                };
                let instance = self.identity().await?;
                let Some(mut receipt) = self
                    .execute_step(Occurrence::direct(&instance), i, key, cmd)
                    .await
                    .map_err(TaskError::message)?
                else {
                    return Ok(None);
                };
                let code = receipt["outcome"].as_str().ok_or("missing outcome")?;
                let status = Status::from_u16(route.statuses[plan.receipt_index(code)?])
                    .map_err(|_| "invalid receipt status")?;
                let body = match receipt["applied"].as_bool() {
                    Some(true) if status.is_success() => {
                        let Projection::Row(q) = route.projection else {
                            return Err("missing projection".into());
                        };
                        let Action::Query(query) = &self.app.ops[q].action else {
                            return Err("invalid projection".into());
                        };
                        // Never re-read the subject. Another command may have already committed.
                        let row = self.app.decode(plan, key, receipt["after"].take())?;
                        json!(query.project(&row)?)
                    }
                    Some(false) if status.is_client_error() => match route.errors {
                        ErrorBody::Code => json!(Rejection { code: code.into() }),
                        ErrorBody::Problem => json!({"status":status.as_u16(),"code":code}),
                    },
                    _ => return Err("inconsistent receipt".into()),
                };
                Ok(Some((status, body)))
            }
            _ => Err("unsupported receipt endpoint".into()),
        }
    }
}

pub(super) fn json_media(headers: &HeaderMap) -> std::result::Result<(), Reply> {
    let mut values = headers.get_all(CONTENT_TYPE).iter();
    let media = values
        .next()
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.split(';').next())
        .unwrap_or_default()
        .trim();
    if values.next().is_some()
        || !(media.eq_ignore_ascii_case("application/json")
            || media.split_once('/').is_some_and(|(group, subtype)| {
                group.eq_ignore_ascii_case("application")
                    && subtype.len() > 5
                    && subtype.to_ascii_lowercase().ends_with("+json")
            }))
    {
        return Err((
            Status::UNSUPPORTED_MEDIA_TYPE,
            json!({"status":415,"code":"http.unsupportedMediaType"}),
        ));
    }
    Ok(())
}

// Fail before allocating an occurrence or opening a transaction. Structured
// validation issues keep their field paths independently of guard outcomes.
fn decode(
    plan: &super::Plan,
    headers: &HeaderMap,
    bytes: &[u8],
) -> std::result::Result<super::Row, Reply> {
    json_media(headers)?;
    let invalid = || {
        (
            Status::BAD_REQUEST,
            json!({"status":400,"code":"http.invalidJson"}),
        )
    };
    let raw = strict::request(bytes).map_err(|_| invalid())?;
    plan.admit_command(raw).map_err(|error| match error {
        Failure::Malformed(_) => invalid(),
        other => failure_reply(other),
    })
}

async fn request(
    State(host): State<Arc<PostgresApplication>>,
    method: Method,
    uri: Uri,
    headers: HeaderMap,
    bytes: std::result::Result<Bytes, BytesRejection>,
) -> Response {
    if let Some(binding) = &host.deployment {
        for route in &binding.grouped_reads {
            if let Some(keys) = route.keys(uri.path()) {
                if let Err(r) = http::check_revision(&binding.fingerprint, &headers) {
                    return r;
                }
                if method != Method::GET {
                    return http::method_not_allowed("GET", &binding.fingerprint);
                }
                match bytes {
                    Err(e) => return http::failure(http::body_problem(e), &binding.fingerprint),
                    Ok(body) if !body.is_empty() => {
                        return http::failure(ProblemCode::UnexpectedBody, &binding.fingerprint);
                    }
                    _ => return route.respond(&host, &binding.fingerprint, keys).await,
                }
            }
        }
        for route in &binding.corrections {
            if let Some(keys) = route.keys(uri.path()) {
                return route
                    .respond(
                        &host,
                        &binding.fingerprint,
                        method,
                        headers,
                        bytes.map_err(http::body_problem),
                        keys,
                    )
                    .await;
            }
        }
    }
    let publication = host
        .cutover
        .iter()
        .find(|p| p.plan.control.as_deref() == Some(uri.path()));
    if let Some(binding) = &host.deployment
        && (binding.controls.contains_key(uri.path()) || publication.is_some())
    {
        let rev = &binding.fingerprint;
        if let Err(response) = http::check_revision(rev, &headers) {
            return response;
        }
        use super::changes::Control;
        let control = binding.controls.get(uri.path()).copied();
        let allow = match control {
            None => "GET, POST",
            Some(Control::Read(_)) => "GET",
            Some(_) => "POST",
        };
        let (status, body) = match bytes {
            Err(e) => (e.status(), Json::Null),
            Ok(b) if !b.is_empty() => problem(ProblemCode::UnexpectedBody),
            Ok(_) if control.is_some() && method.as_str() != allow => {
                (Status::METHOD_NOT_ALLOWED, Json::Null)
            }
            Ok(_) if let Some(op) = control => match host.consumer_control(op).await {
                Ok(body) => {
                    let status = if matches!(op, Control::Replay(_)) {
                        Status::ACCEPTED
                    } else {
                        Status::OK
                    };
                    return http::reply_bytes(status, body, rev);
                }
                Err(reason) => {
                    eprintln!("stream control {} failed: {reason}", uri.path());
                    problem(ProblemCode::RepositoryUnavailable)
                }
            },
            Ok(_) if let Some(target) = publication => match method {
                Method::GET => (
                    Status::OK,
                    json!({"state": if target.active() {"Active"} else {"Building"}}),
                ),
                Method::POST => match target.begin(&host).await {
                    Ok(()) => (Status::ACCEPTED, Json::Null),
                    Err(reason) => {
                        eprintln!("page publication control failed: {reason}");
                        problem(ProblemCode::RepositoryUnavailable)
                    }
                },
                _ => (Status::METHOD_NOT_ALLOWED, Json::Null),
            },
            Ok(_) => problem(ProblemCode::RepositoryUnavailable),
        };
        let mut reply = http::reply(status, body, rev);
        if status == Status::METHOD_NOT_ALLOWED {
            reply.headers_mut().insert(
                axum::http::header::ALLOW,
                axum::http::HeaderValue::from_static(allow),
            );
        }
        return reply;
    }
    if let Some(plan) = host.backfill()
        && let Some((index, (_, batch))) = plan
            .paths
            .iter()
            .enumerate()
            .find_map(|(i, path)| http::key(path, uri.path(), true).map(|key| (i, key)))
    {
        use super::backfill::{Control, rate};
        let rev = &host
            .deployment
            .as_ref()
            .expect("deployed backfill")
            .fingerprint;
        if let Err(response) = http::check_revision(rev, &headers) {
            return response;
        }
        let bytes = match bytes {
            Ok(bytes) => bytes,
            Err(e) => return http::reply(e.status(), Json::Null, rev),
        };
        let command = match (index, method) {
            (0, Method::PUT) => {
                if let Err((status, body)) = json_media(&headers) {
                    return http::reply(status, body, rev);
                }
                let Some(rate) = rate(&bytes, plan.max_rate) else {
                    return http::reply(Status::BAD_REQUEST, json!({"code":"invalidRate"}), rev);
                };
                Control::Start(rate)
            }
            (0, Method::GET) => Control::Inspect,
            (1, Method::POST) => Control::Pause,
            (2, Method::POST) => Control::Resume,
            _ => {
                let mut reply = http::reply(Status::METHOD_NOT_ALLOWED, Json::Null, rev);
                reply.headers_mut().insert(
                    axum::http::header::ALLOW,
                    axum::http::HeaderValue::from_static(if index == 0 {
                        "GET, PUT"
                    } else {
                        "POST"
                    }),
                );
                return reply;
            }
        };
        if !matches!(command, Control::Start(_)) && !bytes.is_empty() {
            let (code, body) = problem(ProblemCode::UnexpectedBody);
            return http::reply(code, body, rev);
        }
        return match host.control(plan, &batch, command).await {
            Ok(Some(status)) => http::reply(Status::OK, status, rev),
            Ok(None) => http::not_found(rev),
            Err(reason) => {
                eprintln!("backfill control failed: {reason}");
                let (code, body) = problem(ProblemCode::RepositoryUnavailable);
                http::reply(code, body, rev)
            }
        };
    }
    let (route, _, key) = match http::select(&host.app, &headers, &method, &uri) {
        Ok(found) => found,
        Err(response) => return response,
    };
    let rev = route.revision(&host.app);
    let (status, body) = match bytes {
        Err(e) => problem(http::body_problem(e)),
        Ok(bytes) if route.get && !bytes.is_empty() => problem(ProblemCode::UnexpectedBody),
        Ok(_) if let HttpBinding::Lookup { index, .. } = route.binding => {
            let lookup = &host.deployment.as_ref().expect("linked lookup").lookups[index];
            return lookup.respond(&host, route.operation, &key, rev).await;
        }
        Ok(_) if let HttpBinding::View(view) = &route.binding => {
            match host.view_response(route, view, key).await {
                Ok(response) => return response,
                Err(reason) => {
                    eprintln!("HTTP view {} failed: {reason}", route.name);
                    (
                        Status::INTERNAL_SERVER_ERROR,
                        json!({"code":"ExecutionFailed"}),
                    )
                }
            }
        }
        Ok(bytes) if let Some(policy) = route.admission() => {
            let dispatcher = host.dispatcher.get().expect("initialized workflow HTTP");
            let result = if route.get {
                dispatcher.poll(&host, policy, &key).await
            } else {
                if let Err((status, body)) = json_media(&headers) {
                    return http::reply(status, body, rev);
                }
                dispatcher.admit(&host, route, policy, &bytes).await
            };
            match result {
                Ok(response) => return response,
                Err(reason) => {
                    eprintln!("workflow HTTP failed: {reason}");
                    problem(ProblemCode::RepositoryUnavailable)
                }
            }
        }
        Ok(bytes) => match host.dispatch_http(route, &key, &headers, &bytes).await {
            Ok(Some(reply)) => reply,
            Ok(None) => return http::not_found(rev),
            Err(reason) => {
                eprintln!("HTTP endpoint {} failed: {reason}", route.name);
                problem(ProblemCode::RepositoryUnavailable)
            }
        },
    };
    http::reply(status, body, rev)
}

// Exercise reader admission independently of Lean's type and link checks.
// No JSON Lines method is needed to expose an operation over HTTP.
#[cfg(test)]
mod tests {
    use super::*;
    use crate::package;

    fn catalog(body: Json) -> Json {
        let mut model =
            serde_json::from_str::<Json>(include_str!("../../plan/storage_vectors.json")).unwrap()
                ["model"]
                .take();
        let target = |i: usize| model["endpoints"][i]["jsonLines"][1].clone();
        model["endpoints"] = json!([{"action":["reserve","/items/{id}/reserve",
            target(1), [["reserved",201],["insufficient",409]], target(0), body, "problem"]}]);
        model
    }

    fn admit(model: &Json) -> Result<Application> {
        let app = Application::load(package(&model.to_string())?.as_bytes())?;
        check(&app)?;
        Ok(app)
    }

    #[test]
    fn admission_links_one_exact_workflow_without_a_line_method() {
        let mut spec = super::super::tests::storage_with_serialized_roots(&[]);
        let target = json!({"id":"jobs/run","revision":1});
        spec["program"]["workflows"] = json!([[target, {
            "input":[], "entry":{"return":"Done"}, "outcomes":["Done"], "source":"test",
            "continuations":[], "finalizer":null, "recovery":"ephemeral"
        }]]);
        let policy = json!({"identity":"retry","pollName":"inspect","pollPath":"/jobs/{id}",
            "results":[["Done","Ready"]]});
        let pair = json!({"admission":["start","/jobs",target,policy]});
        let program = &mut spec["program"];
        program["endpoints"] = json!([pair]);
        let app = admit(program).unwrap();
        assert!(app.lines.is_empty());
        assert_eq!(app.routes.len(), 2);
        assert!(!app.routes[0].get && app.routes[1].get);
        assert_eq!(app.routes[0].operation, app.routes[1].operation);
        for (key, bad) in [
            ("identity", json!("")),
            ("pollPath", json!("/jobs")),
            ("pollPath", json!("/jobs/{id}/{id}")),
            ("pollPath", json!("//jobs/{id}")),
            ("pollName", json!("start")),
            ("results", json!([])),
            ("results", json!([["Other", "Ready"]])),
            ("results", json!([["Done", " "]])),
        ] {
            let mut forged = program.clone();
            forged["endpoints"][0]["admission"][3][key] = bad;
            assert!(admit(&forged).is_err(), "accepted {forged}");
        }
        let mut forged = program.clone();
        forged["endpoints"][0]["admission"][2]["revision"] = json!(2);
        assert!(admit(&forged).is_err());
        program["endpoints"] = json!([pair, {"jsonLines":["http:start",target]}]);
        assert!(admit(program).is_err());
        let mut other = pair.clone();
        other["admission"][0] = json!("other");
        other["admission"][1] = json!("/other");
        other["admission"][3]["pollName"] = json!("second");
        program["endpoints"] = json!([pair, other]);
        assert!(admit(program).is_err());
    }

    #[test]
    fn reject_forged_http_contracts_before_connecting() {
        let good = catalog(json!({"fixed":{"quantity":1}}));
        let app = admit(&good).unwrap();
        assert!(app.lines.is_empty());
        assert!(app.routes[0].fixed.is_some());
        assert!(app.typescript().is_err());
        for (slot, bad) in [
            (3, json!([["reserved", 201], ["insufficient", 200]])),
            (4, json!({"id":"orders/summary","revision":1})),
            (5, json!({"fixed":{"quantity":2147483648_i64}})),
            (5, json!({"fixed":{"quantity":1,"extra":true}})),
            (5, json!({"fixed":null})),
            (6, json!("unknown")),
        ] {
            let mut forged = good.clone();
            forged["endpoints"][0]["action"][slot] = bad;
            assert!(admit(&forged).is_err(), "accepted {forged}");
        }
    }

    #[test]
    fn json_command_validation_precedes_any_database_work() {
        let app = admit(&catalog(json!("json"))).unwrap();
        let Action::Command(plan) = &app.ops[app.routes[0].operation].action else {
            panic!()
        };
        let mut headers = HeaderMap::new();
        let body = br#"{"quantity":1}"#;
        assert!(matches!(
            decode(plan, &headers, body),
            Err((Status::UNSUPPORTED_MEDIA_TYPE, _))
        ));
        headers.insert(
            CONTENT_TYPE,
            "application/vnd.test+json; charset=UTF-8".parse().unwrap(),
        );
        assert!(decode(plan, &headers, body).is_ok());
        assert!(matches!(
            decode(plan, &headers, br#"{"quantity":1,"quantity":2}"#),
            Err((Status::BAD_REQUEST, _))
        ));
        assert!(matches!(
            decode(plan, &headers, br#"{"quantity":2147483648}"#),
            Err((Status::UNPROCESSABLE_ENTITY, _))
        ));
        let uri = "/items/abc/reserve".parse().unwrap();
        let failure = http::select(&app, &headers, &Method::GET, &uri)
            .err()
            .unwrap();
        assert_eq!(failure.headers()["allow"], "POST");
        let pin = crate::plan::runtime::REVISION_HEADER;
        headers.insert(pin, "stale".parse().unwrap());
        assert_eq!(
            http::select(&app, &headers, &Method::POST, &uri)
                .err()
                .unwrap()
                .status(),
            Status::PRECONDITION_FAILED
        );
        headers.append(pin, "again".parse().unwrap());
        assert_eq!(
            http::select(&app, &headers, &Method::POST, &uri)
                .err()
                .unwrap()
                .status(),
            Status::BAD_REQUEST
        );
    }
}
