//! One publication lease covers the entire request. Each step drops its row
//! guard before the next step, so another request can observe prior commits.
use super::{Host, Repository, http, queries::Queries};
use crate::{
    Plan,
    plan::{
        Artifact, Row,
        application::{Action, Application},
        valid_id,
    },
};
use axum::{
    Router,
    body::Bytes,
    extract::State,
    http::{HeaderMap, Method, StatusCode as Status, Uri},
    response::Response,
};
use serde::Deserialize;
use serde_json::{Value as Json, json};
use std::{
    io::{BufRead, Read, Write},
    sync::{Arc, RwLock},
    time::Instant,
};
use tokio::sync::RwLock as Lease;

#[cfg(unix)]
mod durable;

struct Live {
    app: Application,
    stores: Vec<Repository>,
    queries: Queries,
}

#[derive(Clone)]
enum Mode {
    Single(Host),
    Linked(Arc<Lease<Live>>),
}

/// Native entry point for standalone operations and linked applications.
/// Clones share one live plan and in-memory state.
#[derive(Clone)]
pub struct Runtime(Mode);

const UNAVAILABLE: &str = "repository unavailable";

impl Runtime {
    /// Check the artifact, link all endpoint and workflow targets and seed each root once.
    /// # Errors
    /// Rejects an invalid digest, unsupported model, unsafe seeds or inconsistent links.
    pub fn load(bytes: &[u8]) -> Result<Self, String> {
        #[derive(Deserialize)]
        struct Header {
            application: Option<serde::de::IgnoredAny>,
        }
        let start = Instant::now();
        let artifact = Artifact::decode(bytes)?;
        let header: Header =
            serde_json::from_str(artifact.model.get()).map_err(|e| e.to_string())?;
        if header.application.is_none() {
            return Ok(Self(Mode::Single(Host::new(Plan::from_artifact(
                artifact,
                (bytes.len(), start),
            )?))));
        }
        let app = Application::prepare(artifact)?;
        let stores = (0..app.roots.len())
            .map(|i| Repository::new(app.root(i)))
            .collect();
        Ok(Self(Mode::Linked(Arc::new(Lease::new(Live {
            queries: Queries::default(),
            app,
            stores,
        })))))
    }

    /// Explain every embedded query against one deployment without opening a pool.
    /// The returned object maps stable operation IDs to full placement reports.
    /// Rejects standalone artifacts and invalid deployments.
    pub fn explain_queries(&self, deployment: &[u8]) -> Result<Json, String> {
        let Mode::Linked(live) = &self.0 else {
            return Err("expected linked application".into());
        };
        let live = live.try_read().map_err(|_| UNAVAILABLE)?;
        let mut reports = serde_json::Map::new();
        for (_, q) in live.app.queries() {
            reports.insert(
                q.id().to_owned(),
                q.place(Some(deployment))?.explain().clone(),
            );
        }
        if reports.is_empty() {
            return Err("application has no catalog queries".into());
        }
        Ok(Json::Object(reports))
    }

    /// Bind every catalog operation before serving or sharing this runtime.
    /// The host owns the trusted deployment, approved pins, driver and limits.
    /// Rejects missing, extra or stale pins and incompatible placements atomically.
    pub fn with_queries<D: crate::QueryDriver + Send + 'static>(
        mut self,
        deployment: &[u8],
        pins: std::collections::BTreeMap<String, String>,
        driver: D,
        limits: crate::QueryLimits,
    ) -> Result<Self, String> {
        let Mode::Linked(live) = &mut self.0 else {
            return Err("expected linked application".into());
        };
        let live = Arc::get_mut(live)
            .ok_or("cannot bind a shared runtime")?
            .get_mut();
        live.queries = Queries::bind(&live.app, deployment, pins, driver, limits)?;
        Ok(self)
    }

    /// Generate the revision-pinned HTTP client for the current plan.
    /// # Errors
    /// Returns a diagnostic for unsafe browser integers or a busy or poisoned publication lock.
    pub fn typescript(&self) -> Result<String, String> {
        match &self.0 {
            Mode::Single(host) => host.0.read().map_err(|_| UNAVAILABLE)?.plan.typescript(),
            Mode::Linked(live) => live.try_read().map_err(|_| UNAVAILABLE)?.app.typescript(),
        }
    }

    /// Atomically replace all definitions, retaining rows and ID counters.
    /// # Errors
    /// Rejects a shared replacement, a change of profile, identity, scope, root order
    /// or stored contracts, or any invariant violation. No partial swap is visible.
    pub async fn publish(&self, replacement: Self) -> Result<(), String> {
        match (&self.0, replacement.0) {
            (Mode::Single(host), Mode::Single(next)) => host.publish(
                Arc::try_unwrap(next.0)
                    .map_err(|_| "shared replacement")?
                    .into_inner()
                    .map_err(|_| UNAVAILABLE)?
                    .plan,
            ),
            (Mode::Linked(live), Mode::Linked(next)) => {
                let next = Arc::try_unwrap(next)
                    .map_err(|_| "shared replacement")?
                    .into_inner();
                next.queries.ready(&next.app)?;
                let queries = next.queries;
                let next = next.app;
                let mut live = live.write().await;
                if live.app.durable {
                    return Err("journal applications require a pinned revision".into());
                }
                if live.app.id != next.id
                    || live.app.partition != next.partition
                    || live.stores.len() != next.roots.len()
                {
                    return Err("incompatible application identity, partition or roots".into());
                }
                for (i, store) in live.stores.iter().enumerate() {
                    store.validate(live.app.root(i), next.root(i))?;
                }
                live.queries = queries;
                live.app = next;
                Ok(())
            }
            _ => Err("incompatible application profile".into()),
        }
    }

    /// Serve HTTP at COHESIVE_ADDR. Startup timings are relative to `started`.
    /// # Errors
    /// Fails for a missing HTTP endpoints, unbound catalog queries or listener failure.
    pub async fn serve(self, started: Instant) -> Result<(), String> {
        match self.0 {
            Mode::Single(host) => host.serve(started).await,
            Mode::Linked(live) => {
                {
                    let current = live.read().await;
                    current.queries.ready(&current.app)?;
                    if current.app.routes.is_empty() {
                        return Err("no HTTP endpoints".into());
                    }
                }
                http::serve(Router::new().fallback(request).with_state(live), started).await
            }
        }
    }

    /// Process JSON Lines serially until EOF, flushing a response after each line.
    /// # Errors
    /// Fails for missing bindings, I/O failure or a line larger than 2 MiB.
    /// Malformed requests receive an error response and do not terminate the stream.
    pub async fn stdio(&self) -> Result<(), String> {
        let Mode::Linked(live) = &self.0 else {
            return Err("no JSON Lines endpoints".into());
        };
        {
            let current = live.read().await;
            current.queries.ready(&current.app)?;
            if current.app.lines.is_empty() {
                return Err("no JSON Lines endpoints".into());
            }
        }
        let mut input = std::io::stdin().lock();
        let mut output = std::io::stdout().lock();
        let mut line = Vec::new();
        const LIMIT: u64 = 2 * 1024 * 1024;
        loop {
            line.clear();
            let n = input
                .by_ref()
                .take(LIMIT + 1)
                .read_until(b'\n', &mut line)
                .map_err(|e| e.to_string())?;
            if n == 0 {
                return Ok(());
            }
            if n as u64 > LIMIT {
                return Err("oversize JSON Lines request".into());
            }
            let response = {
                let live = live.read().await;
                let (status, body) = live.line(&line).await;
                json!({"status":status.as_u16(),"body":body,"revision":live.app.revision})
            };
            writeln!(output, "{response}")
                .and_then(|_| output.flush())
                .map_err(|e| e.to_string())?;
        }
    }
}

type Reply = (Status, Json);
fn error(status: Status, message: &str) -> Reply {
    (status, json!({"error":message}))
}
fn bad(message: &str) -> Reply {
    error(Status::BAD_REQUEST, message)
}
fn unavailable(message: &str) -> Reply {
    error(Status::SERVICE_UNAVAILABLE, message)
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Message {
    method: String,
    id: Option<String>,
    revision: Option<String>,
    #[serde(default, deserialize_with = "present")]
    body: Option<Json>,
}

// Preserve the difference between an omitted body and explicit JSON null.
fn present<'de, D: serde::Deserializer<'de>>(decoder: D) -> Result<Option<Json>, D::Error> {
    Json::deserialize(decoder).map(Some)
}

impl Live {
    async fn line(&self, line: &[u8]) -> Reply {
        let msg: Message = match serde_json::from_slice(line) {
            Ok(v) => v,
            Err(e) => return bad(&e.to_string()),
        };
        if msg.revision.is_some_and(|r| r != self.app.revision) {
            return error(Status::PRECONDITION_FAILED, "application revision changed");
        }
        let Some(&i) = self.app.lines.get(&msg.method) else {
            return error(Status::NOT_FOUND, "unknown method");
        };
        self.dispatch(i, msg.id, msg.body, None)
            .await
            .unwrap_or_else(|r| r)
    }

    fn lookup(&self, root: usize, id: &str) -> Result<Option<Arc<RwLock<Row>>>, Reply> {
        self.stores[root]
            .lookup(&(self.app.partition.clone(), id.to_owned()))
            .map_err(unavailable)
    }

    async fn dispatch(
        &self,
        i: usize,
        id: Option<String>,
        body: Option<Json>,
        statuses: Option<&[u16]>,
    ) -> Result<Reply, Reply> {
        let op = &self.app.ops[i];
        let keyed = matches!(op.action, Action::Command(_) | Action::Query(_));
        if keyed != id.is_some() || id.as_deref().is_some_and(|s| !valid_id(s)) {
            return Err(bad("invalid key"));
        }
        let id = id.unwrap_or_default();
        match &op.action {
            Action::Create(create) => {
                if body.is_some() {
                    return Err(bad("expected empty body"));
                }
                let id = self.stores[op.root]
                    .create(&self.app.partition, |id| {
                        create.candidate(self.app.root(op.root), id)
                    })
                    .map_err(unavailable)?;
                Ok((Status::CREATED, json!({"id":id})))
            }
            Action::Catalog(q) => {
                let Some(Json::Object(fields)) = body else {
                    return Err(bad("expected named query arguments"));
                };
                let args = q
                    .arguments(&self.app.partition, fields)
                    .map_err(|e| error(Status::UNPROCESSABLE_ENTITY, &e))?;
                Ok((Status::OK, self.read_query(i, &args).await?))
            }
            Action::Query(q) => {
                if body.is_some() {
                    return Err(bad("expected empty body"));
                }
                let entry = self
                    .lookup(op.root, &id)?
                    .ok_or_else(|| error(Status::NOT_FOUND, "unknown entity"))?;
                let row = entry.read().map_err(|_| unavailable(UNAVAILABLE))?;
                Ok((Status::OK, json!(q.project(&row))))
            }
            Action::Command(plan) => {
                let cmd = plan
                    .command_row(body.unwrap_or_else(|| json!({})))
                    .map_err(|issues| (Status::UNPROCESSABLE_ENTITY, json!(issues)))?;
                let (applied, index, outcome) = self
                    .commit(i, &id, &cmd)?
                    .ok_or_else(|| error(Status::NOT_FOUND, "unknown entity"))?;
                // JSON Lines reports a completed decision as 200 even when a guard
                // rejected it. Only HTTP has a route-specific status table.
                let status = statuses.map_or(Status::OK, |codes| {
                    Status::from_u16(codes[index]).expect("admitted status")
                });
                Ok((status, json!({"applied":applied,"outcome":outcome})))
            }
            Action::Workflow(program) => {
                let Some(Json::Object(args)) = body else {
                    return Err(bad("expected workflow input"));
                };
                let request = program.bind(&self.app, args).map_err(|e| bad(&e))?;
                let (outcome, failed) = request
                    .run(
                        &self.app,
                        |op, key, command| self.apply(op, key, command),
                        |op, args| async move {
                            let mut result = self.read_query(op, &args).await?;
                            let Json::Array(rows) = result["rows"].take() else {
                                unreachable!("validated rows")
                            };
                            Ok(rows)
                        },
                        |message| error(Status::UNPROCESSABLE_ENTITY, &message),
                    )
                    .await?;
                let mut body = json!({"outcome":outcome});
                if failed {
                    body["failed"] = Json::Bool(true);
                }
                Ok((Status::OK, body))
            }
        }
    }

    // A named query failure is an observation, never an empty bag. Do not
    // expose adapter diagnostics (which can contain credentials) over HTTP.
    async fn read_query(&self, i: usize, args: &Row) -> Result<Json, Reply> {
        let body = self
            .queries
            .execute(i, &self.app.partition, args)
            .await
            .map_err(|_| unavailable("database query unavailable"))?;
        if body.get("error").is_some() {
            return Err((Status::UNPROCESSABLE_ENTITY, body));
        }
        Ok(body)
    }

    fn apply(&self, op: usize, key: &str, command: Option<&Row>) -> Result<bool, Reply> {
        match command {
            None => Ok(self.lookup(self.app.ops[op].root, key)?.is_some()),
            Some(cmd) => Ok(self.commit(op, key, cmd)?.is_some_and(|r| r.0)),
        }
    }

    // None means the key was absent. A poisoned lock or execution error stops
    // the workflow, preserving any previous independent commits.
    fn commit(&self, i: usize, id: &str, cmd: &Row) -> Result<Option<(bool, usize, &str)>, Reply> {
        let op = &self.app.ops[i];
        let Action::Command(plan) = &op.action else {
            unreachable!("linked command")
        };
        let Some(entry) = self.lookup(op.root, id)? else {
            return Ok(None);
        };
        let mut row = entry.write().map_err(|_| unavailable(UNAVAILABLE))?;
        let decision = plan
            .decide(&row, cmd)
            .map_err(|e| error(Status::INTERNAL_SERVER_ERROR, &e))?;
        let result = (
            decision.applied,
            decision.outcome_index(),
            decision.outcome(),
        );
        if decision.applied {
            *row = decision.after;
        }
        Ok(Some(result))
    }
}

async fn request(
    State(live): State<Arc<Lease<Live>>>,
    method: Method,
    uri: Uri,
    headers: HeaderMap,
    bytes: Result<Bytes, axum::extract::rejection::BytesRejection>,
) -> Response {
    let live = live.read().await;
    let rev = &live.app.revision;
    let reply = |(status, body)| http::reply(status, body, rev);
    if headers
        .get("x-cohesive-revision")
        .is_some_and(|v| v.as_bytes() != rev.as_bytes())
    {
        return reply(error(
            Status::PRECONDITION_FAILED,
            "application revision changed",
        ));
    }
    let mut get = false;
    let mut post = false;
    for route in &live.app.routes {
        let Some((_, id)) = http::key(&route.path, uri.path()) else {
            continue;
        };
        get |= route.get;
        post |= !route.get;
        if method != if route.get { Method::GET } else { Method::POST } {
            continue;
        }
        let body = match bytes {
            Ok(bytes) if bytes.is_empty() => None,
            Ok(bytes) => match serde_json::from_slice(&bytes) {
                Ok(value) => Some(value),
                Err(e) => return reply(bad(&e.to_string())),
            },
            Err(e) => return reply(error(e.status(), &e.body_text())),
        };
        return reply(
            live.dispatch(
                route.operation,
                (!id.is_empty()).then_some(id),
                body,
                Some(&route.statuses),
            )
            .await
            .unwrap_or_else(|r| r),
        );
    }
    if !get && !post {
        return reply(error(Status::NOT_FOUND, "unknown route"));
    }
    let allow = if get && post {
        "GET, POST"
    } else if get {
        "GET"
    } else {
        "POST"
    };
    let mut response = reply(error(Status::METHOD_NOT_ALLOWED, "method not allowed"));
    response
        .headers_mut()
        .insert("allow", allow.parse().unwrap());
    response
}
