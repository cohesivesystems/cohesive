//! One publication lease covers the entire request. Each step drops its row
//! guard before the next step, so another request can observe prior commits.
use super::{Host, Repository, http};
use crate::{
    Plan,
    plan::{
        Artifact, Row,
        application::{Action, Application, Flow},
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

struct Live {
    app: Application,
    stores: Vec<Repository>,
}

#[derive(Clone)]
enum Mode {
    Single(Host),
    Linked(Arc<RwLock<Live>>),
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
        Ok(Self(Mode::Linked(Arc::new(RwLock::new(Live {
            app,
            stores,
        })))))
    }

    /// Generate the revision-pinned HTTP client for the current plan.
    /// # Errors
    /// Returns a diagnostic for unsafe browser integers or a poisoned publication lock.
    pub fn typescript(&self) -> Result<String, String> {
        match &self.0 {
            Mode::Single(host) => host.0.read().map_err(|_| UNAVAILABLE)?.plan.typescript(),
            Mode::Linked(live) => live.read().map_err(|_| UNAVAILABLE)?.app.typescript(),
        }
    }

    /// Atomically replace all definitions, retaining rows and ID counters.
    /// # Errors
    /// Rejects a shared replacement, a change of profile, identity, scope, root order
    /// or stored contracts, or any invariant violation. No partial swap is visible.
    pub fn publish(&self, replacement: Self) -> Result<(), String> {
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
                    .into_inner()
                    .map_err(|_| UNAVAILABLE)?
                    .app;
                let mut live = live.write().map_err(|_| UNAVAILABLE)?;
                if live.app.id != next.id
                    || live.app.partition != next.partition
                    || live.stores.len() != next.roots.len()
                {
                    return Err("incompatible application identity, partition or roots".into());
                }
                for (i, store) in live.stores.iter().enumerate() {
                    store.validate(live.app.root(i), next.root(i))?;
                }
                live.app = next;
                Ok(())
            }
            _ => Err("incompatible application profile".into()),
        }
    }

    /// Serve HTTP at COHESIVE_ADDR. Startup timings are relative to `started`.
    /// # Errors
    /// Fails for a missing HTTP binding, poisoned lock or listener failure.
    pub async fn serve(self, started: Instant) -> Result<(), String> {
        match self.0 {
            Mode::Single(host) => host.serve(started).await,
            Mode::Linked(live) => {
                if live.read().map_err(|_| UNAVAILABLE)?.app.routes.is_empty() {
                    return Err("no HTTP endpoints".into());
                }
                http::serve(Router::new().fallback(request).with_state(live), started).await
            }
        }
    }

    /// Process JSON Lines serially until EOF, flushing a response after each line.
    /// # Errors
    /// Fails for missing bindings, I/O failure, poison or a line larger than 2 MiB.
    /// Malformed requests receive an error response and do not terminate the stream.
    pub fn stdio(&self) -> Result<(), String> {
        let Mode::Linked(live) = &self.0 else {
            return Err("no JSON Lines endpoints".into());
        };
        if live.read().map_err(|_| UNAVAILABLE)?.app.lines.is_empty() {
            return Err("no JSON Lines endpoints".into());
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
                let live = live.read().map_err(|_| UNAVAILABLE)?;
                let (status, body) = live.line(&line);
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
    fn line(&self, line: &[u8]) -> Reply {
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
            .unwrap_or_else(|r| r)
    }

    fn lookup(&self, root: usize, id: &str) -> Result<Option<Arc<RwLock<Row>>>, Reply> {
        self.stores[root]
            .lookup(&(self.app.partition.clone(), id.to_owned()))
            .map_err(unavailable)
    }

    fn dispatch(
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
            Action::Workflow(keys, flow) => {
                let Some(Json::Object(args)) = body else {
                    return Err(bad("expected workflow keys"));
                };
                // Validate even keys used only on a failure edge before committing any step.
                if args.len() != keys.len()
                    || keys
                        .iter()
                        .any(|k| !args.get(k).and_then(Json::as_str).is_some_and(valid_id))
                {
                    return Err(bad("invalid workflow keys"));
                }
                let key = |k: &str| args[k].as_str().expect("checked key");
                let mut step = flow;
                loop {
                    step = match step {
                        Flow::Done(outcome) => return Ok((Status::OK, json!({"outcome":outcome}))),
                        Flow::Exists(q, k, yes, no) => {
                            if self.lookup(self.app.ops[*q].root, key(k))?.is_some() {
                                yes
                            } else {
                                no
                            }
                        }
                        Flow::Invoke(op, k, cmd, yes, no) => {
                            if self.commit(*op, key(k), cmd)?.is_some_and(|r| r.0) {
                                yes
                            } else {
                                no
                            }
                        }
                    };
                }
            }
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
    State(live): State<Arc<RwLock<Live>>>,
    method: Method,
    uri: Uri,
    headers: HeaderMap,
    bytes: Result<Bytes, axum::extract::rejection::BytesRejection>,
) -> Response {
    let live = match live.read() {
        Ok(live) => live,
        Err(p) => {
            return http::reply(
                Status::SERVICE_UNAVAILABLE,
                json!({"error":UNAVAILABLE}),
                &p.get_ref().app.revision,
            );
        }
    };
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
