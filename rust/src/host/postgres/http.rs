//! HTTP over the same receipt authority used by direct calls and workflow
//! steps. A request gets one fresh occurrence. No retry of an uncertain write.
use super::{Action, Application, Json, Occurrence, PostgresApplication, Result, TaskError, json};
use crate::{
    host::{
        http,
        runtime::{failure_reply, problem},
    },
    plan::{
        ErrorBody, Failure,
        application::{Projection, Route},
        runtime::{Created, ProblemCode, Rejection},
        strict,
    },
};
use axum::{
    Router,
    body::Bytes,
    extract::{State, rejection::BytesRejection},
    http::{HeaderMap, Method, StatusCode as Status, Uri, header::CONTENT_TYPE},
    response::{IntoResponse, Response},
};
use std::sync::Arc;

type Reply = (Status, Json);

/// This profile cannot expose arbitrary decisions, workflows or raw catalogs.
/// In particular, a workflow's private initializer cannot become a create API.
pub(super) fn check(app: &Application) -> Result<()> {
    for route in &app.routes {
        match &app.ops[route.operation].action {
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

impl PostgresApplication {
    /// Mount the application's declared HTTP routes as the fallback of an
    /// Axum service. Explicit host routes have priority. Verify the deployment
    /// before serving. Every POST is a new occurrence, including client retries.
    pub fn http_router<S: Clone + Send + Sync + 'static>(self: &Arc<Self>) -> Router<S> {
        Router::new().fallback(request).with_state(self.clone())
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
                        json!(query.project(&row))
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

// Fail before allocating an occurrence or opening a transaction. Structured
// validation issues keep their field paths independently of guard outcomes.
fn decode(
    plan: &super::Plan,
    headers: &HeaderMap,
    bytes: &[u8],
) -> std::result::Result<super::Row, Reply> {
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
    let (route, _, key) = match http::select(&host.app, &headers, &method, &uri) {
        Ok(found) => found,
        Err(response) => return response,
    };
    let rev = &host.app.revision;
    let (status, body) = match bytes {
        Err(e) if e.status() == Status::PAYLOAD_TOO_LARGE => problem(ProblemCode::BodyTooLarge),
        Err(_) => problem(ProblemCode::UnreadableBody),
        Ok(bytes) => match host.dispatch_http(route, &key, &headers, &bytes).await {
            Ok(Some(reply)) => reply,
            Ok(None) => {
                return (
                    Status::NOT_FOUND,
                    [
                        (crate::plan::runtime::REVISION_HEADER, rev.as_str()),
                        ("cache-control", "no-store"),
                    ],
                )
                    .into_response();
            }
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
