//! The authority and the participant resolve disjoint resource aliases.
//! Each grant authorizes one role and instance independently of request data.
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

pub(super) async fn participant(
    participant: cohesive_host::ProtocolParticipant,
    args: &[String],
) -> Result<Value, String> {
    let local = || resource(participant.resource());
    match args {
        [op] if op == "explain" => Ok(participant.explain()),
        [op, id] if op == "inbox" => participant.inbox(&local()?, id).await,
        [op, id] if op == "stage" => {
            participant
                .stage(
                    &local()?,
                    id,
                    &super::read_delivery(ProtocolRuntime::REQUEST_LIMIT)?,
                )
                .await
        }
        [op, id, app @ ..] if op == "sync" && app.len() <= 1 =>
            drive(participant, id, app.first(), None).await,
        [op, id, ms, app @ ..] if op == "follow" && app.len() <= 1 => {
            let delay = ms.parse::<std::num::NonZeroU32>().map_err(|_|"expected a positive poll interval in milliseconds")?;
            drive(participant, id, app.first(), Some(std::time::Duration::from_millis(delay.get().into()))).await
        }
        _ => Err("expected participant FILE explain|inbox ID|stage ID|sync ID [APPLICATION]|follow ID MS [APPLICATION]".into())
    }
}

// One outstanding exchange per process. A failed turn stops the worker so
// the supervisor can decide when to retry. Never infer completion from an
// empty local view: another role may still be waiting for human input.
async fn drive(
    participant: cohesive_host::ProtocolParticipant,
    id: &str,
    application: Option<&String>,
    interval: Option<std::time::Duration>,
) -> Result<Value, String> {
    let name = format!("COHESIVE_CHANNEL_{}", participant.endpoint());
    let endpoint = env::var(&name).map_err(|_| format!("missing {name}"))?;
    let token = credential("COHESIVE_PROTOCOL_TOKEN")?;
    let pg = application
        .map(|path| {
            super::database::connect(cohesive_host::PostgresDeployment::load(&super::read_file(
                path,
            )?)?)
        })
        .transpose()?;
    let local = if pg.is_none() {
        Some(resource(participant.resource())?)
    } else {
        None
    };
    let mut previous = None;
    loop {
        let mailbox = if let Some(app) = &pg {
            participant
                .sync_application(app, id, &endpoint, &token)
                .await?
        } else {
            participant
                .sync(
                    local.as_deref().ok_or("missing mailbox")?,
                    id,
                    &endpoint,
                    &token,
                )
                .await?
        };
        let Some(delay) = interval else {
            return Ok(mailbox);
        };
        let latest = &mailbox["latest"];
        let progress =
            serde_json::json!({"position":latest["position"],"rejection":latest["rejection"]});
        if previous.as_ref() != Some(&progress) {
            println!("{progress}");
            previous = Some(progress);
        }
        tokio::time::sleep(delay).await;
    }
}

fn credential(name: &str) -> Result<String, String> {
    env::var(name)
        .ok()
        .filter(|v| !v.is_empty() && v.bytes().all(|b| b.is_ascii_graphic()))
        .ok_or_else(|| format!("missing or invalid {name}"))
}

pub(super) async fn run(
    runtime: ProtocolRuntime,
    args: &[String],
) -> Result<Option<Value>, String> {
    const USAGE: &str = concat!(
        "expected protocol FILE explain|start ID MS|status ID|view ID ROLE|send ID ROLE|timeout ID|",
        "inbox ID ROLE|stage ID ROLE|request ID ROLE|confirm ID ROLE|exchange ID ROLE MS|listen ID ROLE PORT|serve PORT (ID ROLE TOKEN_ALIAS)..."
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
            listen(
                authority()?,
                runtime,
                port,
                vec![(id, role, credential("COHESIVE_PROTOCOL_TOKEN")?)],
            )
            .await?;
            return Ok(None);
        }
        [op, port, grants @ ..]
            if op == "serve" && !grants.is_empty() && grants.len().is_multiple_of(3) =>
        {
            let mut scopes = Vec::new();
            for [id, role, alias] in grants.as_chunks::<3>().0 {
                if alias.is_empty()
                    || !alias
                        .bytes()
                        .all(|b| b.is_ascii_alphanumeric() || b == b'_')
                {
                    return Err("invalid token alias".into());
                }
                scopes.push((
                    id.as_str(),
                    role.as_str(),
                    credential(&format!("COHESIVE_PROTOCOL_TOKEN_{alias}"))?,
                ));
            }
            listen(authority()?, runtime, port, scopes).await?;
            return Ok(None);
        }
        _ => return Err(USAGE.into()),
    };
    Ok(Some(value))
}

async fn listen(
    db: String,
    runtime: ProtocolRuntime,
    port: &str,
    scopes: Vec<(&str, &str, String)>,
) -> Result<(), String> {
    let port = port.parse::<u16>().map_err(|_| "expected port")?;
    let mut grants = std::collections::HashMap::new();
    for (id, role, token) in scopes {
        runtime.mailbox_resource(role)?;
        runtime.status(&db, id).await?;
        let auth = HeaderValue::from_str(&format!("Bearer {token}"))
            .map_err(|_| "invalid bearer token")?;
        if grants
            .insert(auth, (id.to_owned(), role.to_owned()))
            .is_some()
        {
            return Err("duplicate protocol credential".into());
        }
    }
    let endpoint = Arc::new((runtime, db, grants));
    let router = Router::new()
        .route(
            "/exchange",
            post(move |headers: HeaderMap, body: Bytes| {
                let endpoint = endpoint.clone();
                async move {
                    let (runtime, db, grants) = endpoint.as_ref();
                    let mut headers = headers.get_all(header::AUTHORIZATION).iter();
                    let (id, role) = headers
                        .next()
                        .filter(|_| headers.next().is_none())
                        .and_then(|key| grants.get(key))
                        .ok_or(StatusCode::UNAUTHORIZED)?;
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
                    Ok::<_, StatusCode>((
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
