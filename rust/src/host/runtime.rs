//! One publication lease covers the entire request. Each step drops its row
//! guard before the next step, so another request can observe prior commits.
use super::{Repository, http, queries::Queries};
use crate::plan::{
    Failure, Row,
    application::{Action, Application, Projection, Route},
    runtime::{
        CommandResult, Created, LineReply, Message, Problem, ProblemCode, QueryResult,
        REVISION_HEADER, Rejection, WorkflowResult,
    },
    strict, valid_id,
};
use axum::{
    Router,
    body::Bytes,
    extract::State,
    http::{HeaderMap, Method, StatusCode as Status, Uri},
    response::Response,
};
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

/// Native host for one application catalog. Clones share a publication
/// lease and repositories, including across HTTP and JSON Lines endpoints.
#[derive(Clone)]
pub struct Runtime(Arc<Lease<Live>>);

const UNAVAILABLE: &str = ProblemCode::RepositoryUnavailable.message();

impl Runtime {
    /// Check the artifact, link all endpoint and workflow targets and seed each root once.
    /// # Errors
    /// Rejects an invalid digest, unsupported model, unsafe seeds or inconsistent links.
    pub fn load(bytes: &[u8]) -> Result<Self, String> {
        Self::bind(Application::load(bytes)?)
    }

    /// Bind a linked catalog to the development host. Compilation and
    /// inspection do not imply this host can meet the storage contract.
    /// # Errors
    /// Rejects receipt-backed operations, which require an occurrence-aware adapter.
    pub fn bind(app: Application) -> Result<Self, String> {
        app.check_host_local()?;
        if app.receipts.is_some() {
            return Err("this host cannot publish state and operation receipts atomically".into());
        }
        let stores = (0..app.roots.len())
            .map(|i| Repository::new(app.root(i)))
            .collect();
        Ok(Self(Arc::new(Lease::new(Live {
            queries: Queries::default(),
            app,
            stores,
        }))))
    }

    /// Explain every embedded query against one deployment without opening a pool.
    /// The returned object maps stable operation IDs to full placement reports.
    /// Rejects catalogs without embedded queries and invalid deployments.
    pub fn explain_queries(&self, deployment: &[u8]) -> Result<Json, String> {
        let live = &self.0;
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

    /// Decode an external map of approved query fingerprints. The caller
    /// chooses a trusted file. Binding checks each approval against a fresh plan.
    /// # Errors
    /// Rejects duplicate query IDs (including equivalent JSON escapes), non-string
    /// fingerprints and malformed JSON before the CLI opens a database pool.
    pub fn decode_query_pins(bytes: &[u8]) -> Result<crate::QueryPins, String> {
        use crate::plan::strict::Exact;
        serde_json::from_slice(bytes)
            .and_then(|Exact(value)| serde_json::from_value(value))
            .map_err(|e| format!("invalid query pins: {e}"))
    }

    /// Bind every catalog operation before serving or sharing this runtime.
    /// The host owns the trusted deployment, approved pins, driver and limits.
    /// Rejects missing, extra or stale pins and incompatible placements atomically.
    pub fn with_queries<D: crate::QueryDriver + Send + 'static>(
        mut self,
        deployment: &[u8],
        pins: crate::QueryPins,
        driver: D,
        limits: crate::QueryLimits,
    ) -> Result<Self, String> {
        let live = &mut self.0;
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
        self.0.try_read().map_err(|_| UNAVAILABLE)?.app.typescript()
    }

    /// Atomically replace all definitions, retaining rows and ID counters.
    /// # Errors
    /// Rejects a shared replacement, a change of profile, identity, scope, root order
    /// or stored contracts, or any invariant violation. No partial swap is visible.
    pub async fn publish(&self, replacement: Self) -> Result<(), String> {
        let live = &self.0;
        let next = replacement.0;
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

    /// Serve HTTP at COHESIVE_ADDR. Startup timings are relative to `started`.
    /// # Errors
    /// Fails for a missing HTTP endpoints, unbound catalog queries or listener failure.
    pub async fn serve(self, started: Instant) -> Result<(), String> {
        let live = self.0;
        {
            let current = live.read().await;
            current.queries.ready(&current.app)?;
            if current.app.routes.is_empty() {
                return Err("no HTTP endpoints".into());
            }
        }
        http::serve(Router::new().fallback(request).with_state(live), started).await
    }

    /// Process JSON Lines serially until EOF, flushing a response after each line.
    /// # Errors
    /// Fails for missing bindings, I/O failure or a line larger than 2 MiB.
    /// Malformed requests receive an error response and do not terminate the stream.
    pub async fn stdio(&self) -> Result<(), String> {
        let live = &self.0;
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
                LineReply {
                    status: status.as_u16(),
                    body,
                    revision: live.app.revision.clone(),
                }
            };
            serde_json::to_writer(&mut output, &response).map_err(|e| e.to_string())?;
            writeln!(output)
                .and_then(|_| output.flush())
                .map_err(|e| e.to_string())?;
        }
    }
}

type Reply = (Status, Json);

// Classify at the failing operation. Never parse a message or infer a
// domain outcome from an HTTP status. Both transports use the Lean table.
fn problem(code: ProblemCode) -> Reply {
    detail(code, code.message())
}

// Only operation-specific, public explanations may override the default.
fn detail(code: ProblemCode, message: impl Into<String>) -> Reply {
    (
        Status::from_u16(code.status()).expect("generated diagnostic status"),
        json!(Problem {
            code,
            error: message.into()
        }),
    )
}

fn failure_reply(failure: Failure) -> Reply {
    match failure {
        Failure::Input(issues) => (Status::UNPROCESSABLE_ENTITY, json!(issues)),
        Failure::Malformed(message) => detail(ProblemCode::InvalidInput, message),
        Failure::Snapshot(message) => unavailable(&message),
        Failure::Execution(message) => detail(ProblemCode::ExecutionFailed, message),
    }
}

fn unavailable(message: &str) -> Reply {
    detail(ProblemCode::RepositoryUnavailable, message)
}

impl Live {
    async fn line(&self, line: &[u8]) -> Reply {
        let msg: Message = match strict::request_object(line) {
            Ok(v) => v,
            Err(e) => return detail(ProblemCode::MalformedRequest, e.to_string()),
        };
        if msg.revision.is_some_and(|r| r != self.app.revision) {
            return problem(ProblemCode::RevisionMismatch);
        }
        let Some(&i) = self.app.lines.get(&msg.method) else {
            return problem(ProblemCode::UnknownMethod);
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
        http: Option<(&Route, String)>,
    ) -> Result<Reply, Reply> {
        let op = &self.app.ops[i];
        let keyed = matches!(op.action, Action::Command(_) | Action::Query(_));
        if keyed != id.is_some() || id.as_deref().is_some_and(|s| !valid_id(s)) {
            return Err(problem(ProblemCode::InvalidKey));
        }
        let id = id.unwrap_or_default();
        match &op.action {
            Action::Create(create) => {
                if body.is_some() {
                    return Err(problem(ProblemCode::UnexpectedBody));
                }
                let id = self.stores[op.root]
                    .create(&self.app.partition, |id| {
                        create.candidate(self.app.root(op.root), id)
                    })
                    .map_err(unavailable)?;
                Ok((Status::CREATED, json!(Created { id })))
            }
            Action::Catalog(q) => {
                let Some(Json::Object(fields)) = body else {
                    return Err(detail(
                        ProblemCode::InvalidInput,
                        "expected named query arguments",
                    ));
                };
                let args = q
                    .arguments(&self.app.partition, fields)
                    .map_err(|e| detail(ProblemCode::InvalidQueryArguments, e))?;
                let rows = self.read_query(i, &args).await?;
                Ok((Status::OK, QueryResult::Rows(rows).into()))
            }
            Action::Query(q) => {
                if body.is_some() {
                    return Err(problem(ProblemCode::UnexpectedBody));
                }
                let entry = self
                    .lookup(op.root, &id)?
                    .ok_or_else(|| problem(ProblemCode::UnknownEntity))?;
                let row = entry.read().map_err(|_| unavailable(UNAVAILABLE))?;
                Ok((Status::OK, json!(q.project(&row))))
            }
            Action::Command(plan) => {
                let projection = http
                    .as_ref()
                    .map_or(Projection::Standard, |(route, _)| route.projection);
                let partition = match (&projection, &http) {
                    (Projection::Decision, Some((_, partition))) => partition.as_str(),
                    _ => &self.app.partition,
                };
                if matches!(projection, Projection::Row(_)) && body.is_some() {
                    return Err(problem(ProblemCode::UnexpectedBody));
                }
                let entry = self.stores[op.root]
                    .lookup(&(plan.scope(partition).to_owned(), id))
                    .map_err(unavailable)?
                    .ok_or_else(|| problem(ProblemCode::UnknownEntity))?;
                let (mut row, decision) = plan
                    .execute(body.unwrap_or_else(|| json!({})), || {
                        entry.write().map_err(|_| UNAVAILABLE.into())
                    })
                    .map_err(failure_reply)?;
                let status = http.map_or(Status::OK, |(route, _)| {
                    Status::from_u16(route.statuses[decision.outcome_index()])
                        .expect("admitted status")
                });
                // Project the same candidate that commits, including under
                // concurrent requests. No second read can race the response.
                let result = match projection {
                    Projection::Standard => {
                        json!(CommandResult {
                            applied: decision.applied,
                            outcome: decision.outcome().into()
                        })
                    }
                    Projection::Decision => json!(decision.response(plan)),
                    Projection::Row(query) if decision.applied => {
                        let Action::Query(read) = &self.app.ops[query].action else {
                            unreachable!("linked projection")
                        };
                        json!(read.project(&decision.after))
                    }
                    Projection::Row(_) => json!(Rejection {
                        code: decision.outcome().into()
                    }),
                };
                if decision.applied {
                    *row = decision.after;
                }
                Ok((status, result))
            }
            Action::Workflow(program) => {
                let Some(Json::Object(args)) = body else {
                    return Err(detail(ProblemCode::InvalidInput, "expected workflow input"));
                };
                let request = program.bind_input(&self.app, args).map_err(failure_reply)?;
                let (outcome, failed) = request
                    .run(
                        &self.app,
                        |op, key, command| self.apply(op, key, command),
                        |op, args| async move { self.read_query(op, &args).await },
                        |message| detail(ProblemCode::WorkflowBinding, message),
                    )
                    .await?;
                let body = json!(WorkflowResult {
                    outcome: outcome.into(),
                    failed: failed.then_some(true)
                });
                Ok((Status::OK, body))
            }
        }
    }

    // A named query failure is an observation, never an empty bag. Do not
    // expose adapter diagnostics (which can contain credentials) over HTTP.
    async fn read_query(&self, i: usize, args: &Row) -> Result<Vec<Json>, Reply> {
        let body = self
            .queries
            .execute(i, &self.app.partition, args)
            .await
            .map_err(|_| problem(ProblemCode::QueryUnavailable))?;
        match body {
            QueryResult::Rows(rows) => Ok(rows),
            failure @ QueryResult::Error(_) => Err((Status::UNPROCESSABLE_ENTITY, failure.into())),
        }
    }

    fn apply(&self, op: usize, key: &str, command: Option<&Row>) -> Result<bool, Reply> {
        match command {
            None => Ok(self.lookup(self.app.ops[op].root, key)?.is_some()),
            Some(cmd) => Ok(self.commit(op, key, cmd)?),
        }
    }

    // None means the key was absent. A poisoned lock or execution error stops
    // the workflow, preserving any previous independent commits.
    fn commit(&self, i: usize, id: &str, cmd: &Row) -> Result<bool, Reply> {
        let op = &self.app.ops[i];
        let Action::Command(plan) = &op.action else {
            unreachable!("linked command")
        };
        let Some(entry) = self.stores[op.root]
            .lookup(&(plan.scope(&self.app.partition).to_owned(), id.to_owned()))
            .map_err(unavailable)?
        else {
            return Ok(false);
        };
        let mut row = entry.write().map_err(|_| unavailable(UNAVAILABLE))?;
        let decision = plan
            .decide(&row, cmd)
            .map_err(|e| detail(ProblemCode::ExecutionFailed, e))?;
        let result = decision.applied;
        if decision.applied {
            *row = decision.after;
        }
        Ok(result)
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
    let mut pins = headers.get_all(REVISION_HEADER).iter();
    let pin = pins.next();
    if pins.next().is_some() {
        return reply(problem(ProblemCode::DuplicateRevision));
    }
    if pin.is_some_and(|value| value.as_bytes() != rev.as_bytes()) {
        return reply(problem(ProblemCode::RevisionMismatch));
    }
    let mut get = false;
    let mut post = false;
    for route in &live.app.routes {
        let Some((partition, id)) = http::key(&route.path, uri.path()) else {
            continue;
        };
        get |= route.get;
        post |= !route.get;
        if method != if route.get { Method::GET } else { Method::POST } {
            continue;
        }
        let body = match bytes {
            Ok(bytes) if bytes.is_empty() => None,
            Ok(bytes) => match strict::request(&bytes) {
                Ok(value) => Some(value),
                Err(e) => return reply(detail(ProblemCode::MalformedRequest, e.to_string())),
            },
            Err(e) if e.status() == Status::PAYLOAD_TOO_LARGE => {
                return reply(problem(ProblemCode::BodyTooLarge));
            }
            Err(_) => {
                return reply(problem(ProblemCode::UnreadableBody));
            }
        };
        return reply(
            live.dispatch(
                route.operation,
                (!id.is_empty()).then_some(id),
                body,
                Some((route, partition)),
            )
            .await
            .unwrap_or_else(|r| r),
        );
    }
    if !get && !post {
        return reply(problem(ProblemCode::UnknownRoute));
    }
    let allow = if get && post {
        "GET, POST"
    } else if get {
        "GET"
    } else {
        "POST"
    };
    let mut response = reply(problem(ProblemCode::MethodNotAllowed));
    response
        .headers_mut()
        .insert("allow", allow.parse().unwrap());
    response
}
