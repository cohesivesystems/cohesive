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

#[derive(clap::Subcommand)]
pub(super) enum Participant {
    /// Describe the local participant contract.
    Explain,
    /// Inspect the local inbox.
    Inbox { id: String },
    /// Stage a local message from stdin.
    Stage { id: String },
    /// Perform one exchange, optionally with an application binding.
    Sync {
        id: String,
        application: Option<String>,
    },
    /// Repeat exchanges at a positive interval in milliseconds.
    Follow {
        id: String,
        ms: std::num::NonZeroU32,
        application: Option<String>,
    },
}

pub(super) async fn participant(
    participant: cohesive_host::ProtocolParticipant,
    action: Participant,
) -> Result<Value, String> {
    let local = || resource(participant.resource());
    match action {
        Participant::Explain => Ok(participant.explain()),
        Participant::Inbox { id } => participant.inbox(&local()?, &id).await,
        Participant::Stage { id } => {
            participant
                .stage(
                    &local()?,
                    &id,
                    &super::read_delivery(ProtocolRuntime::REQUEST_LIMIT)?,
                )
                .await
        }
        Participant::Sync { id, application } => {
            drive(participant, &id, application.as_deref(), None).await
        }
        Participant::Follow {
            id,
            ms,
            application,
        } => {
            let delay = std::time::Duration::from_millis(ms.get().into());
            drive(participant, &id, application.as_deref(), Some(delay)).await
        }
    }
}

// One outstanding exchange per process. A failed turn stops the worker so
// the supervisor can decide when to retry. Never infer completion from an
// empty local view: another role may still be waiting for human input.
async fn drive(
    participant: cohesive_host::ProtocolParticipant,
    id: &str,
    application: Option<&str>,
    interval: Option<std::time::Duration>,
) -> Result<Value, String> {
    let name = format!("COHESIVE_CHANNEL_{}", participant.endpoint());
    let endpoint = env::var(&name).map_err(|_| format!("missing {name}"))?;
    let token = credential("COHESIVE_PROTOCOL_TOKEN")?;
    let pg = application.map(super::database::open).transpose()?;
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

#[derive(clap::Subcommand)]
pub(super) enum Authority {
    /// Describe the protocol and its participants.
    Explain,
    /// Begin an instance at the given logical time in milliseconds.
    Start { id: String, ms: u64 },
    /// Inspect the current protocol instance.
    Status { id: String },
    /// Read the state visible to one role.
    View { id: String, role: String },
    /// Submit a role message from stdin.
    Send { id: String, role: String },
    /// Apply a timeout observation from stdin.
    Timeout { id: String },
    /// Inspect a local participant inbox.
    Inbox { id: String, role: String },
    /// Stage a request for the role.
    Stage { id: String, role: String },
    /// Read a staged request.
    Request { id: String, role: String },
    /// Confirm a reply from stdin.
    Confirm { id: String, role: String },
    /// Exchange a request at the given logical time.
    Exchange { id: String, role: String, ms: u64 },
    /// Serve one instance and role over loopback HTTP.
    Listen { id: String, role: String, port: u16 },
    /// Serve one or more grants, each given as ID ROLE TOKEN_ALIAS.
    Serve {
        port: u16,
        #[arg(required=true, num_args=3.., value_name="GRANT")]
        grants: Vec<String>,
    },
}

pub(super) async fn run(
    runtime: ProtocolRuntime,
    action: Authority,
) -> Result<Option<Value>, String> {
    let authority = || resource(runtime.resource());
    let local = |role: &str| resource(runtime.mailbox_resource(role)?);
    let value = match &action {
        Authority::Explain => runtime.explain(),
        Authority::Start { id, ms } => runtime.start(&authority()?, id, *ms).await?,
        Authority::Status { id } => runtime.status(&authority()?, id).await?,
        Authority::View { id, role } => runtime.view(&authority()?, id, role).await?,
        Authority::Send { id, role } => {
            runtime
                .send(&authority()?, id, role, &super::delivery()?)
                .await?
        }
        Authority::Timeout { id } => {
            runtime
                .timeout(&authority()?, id, &super::delivery()?)
                .await?
        }
        Authority::Inbox { id, role } => runtime.inbox(&local(role)?, id, role).await?,
        Authority::Stage { id, role } => {
            runtime
                .stage(
                    &local(role)?,
                    id,
                    role,
                    &super::read_delivery(ProtocolRuntime::REQUEST_LIMIT)?,
                )
                .await?
        }
        Authority::Request { id, role } => runtime.request(&local(role)?, id, role).await?,
        Authority::Confirm { id, role } => {
            runtime
                .confirm(
                    &local(role)?,
                    id,
                    role,
                    &super::read_delivery(ProtocolRuntime::REPLY_LIMIT)?,
                )
                .await?
        }
        Authority::Exchange { id, role, ms } => {
            runtime
                .exchange(
                    &authority()?,
                    id,
                    role,
                    *ms,
                    &super::read_delivery(ProtocolRuntime::REQUEST_LIMIT)?,
                )
                .await?
        }
        Authority::Listen { id, role, port } => {
            listen(
                authority()?,
                runtime,
                *port,
                vec![(
                    id.as_str(),
                    role.as_str(),
                    credential("COHESIVE_PROTOCOL_TOKEN")?,
                )],
            )
            .await?;
            return Ok(None);
        }
        Authority::Serve { port, grants } => {
            let (grants, rest) = grants.as_chunks::<3>();
            if !rest.is_empty() {
                return Err("expected one or more ID ROLE TOKEN_ALIAS triples".into());
            }
            let mut scopes = Vec::with_capacity(grants.len());
            for [id, role, alias] in grants {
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
            listen(authority()?, runtime, *port, scopes).await?;
            return Ok(None);
        }
    };
    Ok(Some(value))
}

async fn listen(
    db: String,
    runtime: ProtocolRuntime,
    port: u16,
    scopes: Vec<(&str, &str, String)>,
) -> Result<(), String> {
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
