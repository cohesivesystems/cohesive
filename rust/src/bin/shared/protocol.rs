//! The authority and the participant resolve disjoint resource aliases.
//! The HTTP example binds exactly one trusted role and instance per listener.
use axum::{
    Router,
    body::Bytes,
    http::{HeaderMap, HeaderValue, StatusCode, header},
    routing::post,
};
use cohesive_host::ProtocolRuntime;
use serde_json::Value;
use std::{
    env,
    sync::Arc,
    time::{SystemTime, UNIX_EPOCH},
};

fn resource(alias: &str) -> Result<String, String> {
    env::var(format!("COHESIVE_RESOURCE_{alias}"))
        .map_err(|_| format!("missing protocol resource {alias}"))
}

pub(super) async fn run(
    runtime: ProtocolRuntime,
    args: &[String],
) -> Result<Option<Value>, String> {
    const USAGE: &str = concat!(
        "expected protocol FILE explain|start ID MS|status ID|view ID ROLE|send ID ROLE|timeout ID|",
        "inbox ID ROLE|stage ID ROLE|request ID ROLE|confirm ID ROLE|exchange ID ROLE MS|listen ID ROLE PORT"
    );
    let authority = || resource(runtime.resource());
    let local = |role: &str| resource(runtime.mailbox_resource(role)?);
    let ms = |s: &str| s.parse::<u64>().map_err(|_| "expected milliseconds");
    let value = match args {
        [op] if op == "explain" => runtime.explain(),
        [op, id, t] if op == "start" => runtime.start(&authority()?, id, ms(t)?).await?,
        [op, id] if op == "status" => runtime.status(&authority()?, id).await?,
        [op, id, role] if op == "view" => runtime.view(&authority()?, id, role).await?,
        [op, id, role] if op == "send" => {
            runtime
                .send(&authority()?, id, role, &super::delivery()?)
                .await?
        }
        [op, id] if op == "timeout" => {
            runtime
                .timeout(&authority()?, id, &super::delivery()?)
                .await?
        }
        [op, id, role] if op == "inbox" => runtime.inbox(&local(role)?, id, role).await?,
        [op, id, role] if op == "stage" => {
            runtime
                .stage(
                    &local(role)?,
                    id,
                    role,
                    &super::read_delivery(ProtocolRuntime::REQUEST_LIMIT)?,
                )
                .await?
        }
        [op, id, role] if op == "request" => runtime.request(&local(role)?, id, role).await?,
        [op, id, role] if op == "confirm" => {
            runtime
                .confirm(
                    &local(role)?,
                    id,
                    role,
                    &super::read_delivery(ProtocolRuntime::REPLY_LIMIT)?,
                )
                .await?
        }
        [op, id, role, t] if op == "exchange" => {
            runtime
                .exchange(
                    &authority()?,
                    id,
                    role,
                    ms(t)?,
                    &super::read_delivery(ProtocolRuntime::REQUEST_LIMIT)?,
                )
                .await?
        }
        [op, id, role, port] if op == "listen" => {
            let db = authority()?;
            listen(
                runtime,
                db,
                id.clone(),
                role.clone(),
                port.parse().map_err(|_| "expected port")?,
            )
            .await?;
            return Ok(None);
        }
        _ => return Err(USAGE.into()),
    };
    Ok(Some(value))
}

async fn listen(
    runtime: ProtocolRuntime,
    db: String,
    id: String,
    role: String,
    port: u16,
) -> Result<(), String> {
    runtime.mailbox_resource(&role)?;
    runtime.status(&db, &id).await?;
    let token = env::var("COHESIVE_PROTOCOL_TOKEN")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .ok_or("set COHESIVE_PROTOCOL_TOKEN for the loopback example")?;
    let auth =
        HeaderValue::from_str(&format!("Bearer {token}")).map_err(|_| "invalid bearer token")?;
    let endpoint = Arc::new((runtime, db, id, role, auth));
    let router = Router::new()
        .route(
            "/exchange",
            post(move |headers: HeaderMap, body: Bytes| {
                let endpoint = endpoint.clone();
                async move {
                    let (runtime, db, id, role, auth) = endpoint.as_ref();
                    if headers.get(header::AUTHORIZATION) != Some(auth) {
                        return Err(StatusCode::UNAUTHORIZED);
                    }
                    let ms = SystemTime::now()
                        .duration_since(UNIX_EPOCH)
                        .map_err(|_| StatusCode::SERVICE_UNAVAILABLE)?
                        .as_millis();
                    let result = runtime
                        .exchange(
                            db,
                            id,
                            role,
                            ms.try_into().map_err(|_| StatusCode::SERVICE_UNAVAILABLE)?,
                            &body,
                        )
                        .await
                        .map_err(|e| {
                            if e.starts_with("protocol.") || e.starts_with("protocol:") {
                                StatusCode::UNPROCESSABLE_ENTITY
                            } else {
                                StatusCode::SERVICE_UNAVAILABLE
                            }
                        })?;
                    Ok((
                        [
                            (header::CONTENT_TYPE, "application/json"),
                            (header::CACHE_CONTROL, "no-store"),
                        ],
                        result.to_string(),
                    ))
                }
            }),
        )
        .layer(axum::extract::DefaultBodyLimit::max(
            ProtocolRuntime::REQUEST_LIMIT,
        ));
    let socket = tokio::net::TcpListener::bind(("127.0.0.1", port))
        .await
        .map_err(|e| e.to_string())?;
    println!(
        "http://{}/exchange",
        socket.local_addr().map_err(|e| e.to_string())?
    );
    axum::serve(socket, router).await.map_err(|e| e.to_string())
}
