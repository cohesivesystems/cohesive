//! One dispatcher per bound deployment. Polling is a scoped observation,
//! never a retry. Only the host-lifetime profile owns a volatile book.
use super::{Admission, PostgresApplication, Result, WorkflowStatus, opaque};
use crate::{
    host::http,
    plan::{
        application::{Action, Route, WorkflowHttp},
        strict,
    },
};
use axum::{http::StatusCode as Code, response::Response};
use serde_json::{Value as Json, json};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex, Weak},
};
use tokio::{
    sync::{Notify, mpsc},
    task::JoinHandle,
    time::{Duration, sleep},
};

#[derive(Clone, PartialEq, Eq)]
struct Intent {
    request_id: String,
    binding: String,
    operation: usize,
    input: Json,
}

struct Entry {
    request: Intent,
    id: String,
    outcome: Option<Result<String>>,
}

#[derive(Default)]
struct Book {
    requests: HashMap<String, usize>,
    operations: HashMap<String, usize>,
    entries: Vec<Entry>,
}

struct Local {
    prefix: String,
    book: Arc<Mutex<Book>>,
    sender: mpsc::Sender<usize>,
}

enum Queue {
    Local(Local),
    Durable(Arc<Notify>),
}

/// The application retains the worker, which holds only a weak reference
/// while idle. Multiple mounts share the same queue and admission bound.
pub(super) struct Dispatcher {
    queue: Queue,
    worker: JoinHandle<()>,
}

impl Drop for Dispatcher {
    fn drop(&mut self) {
        self.worker.abort();
    }
}

impl Dispatcher {
    pub(super) async fn start(pg: &Arc<PostgresApplication>) -> Result<Self> {
        let capacity = pg
            .deployment
            .as_ref()
            .ok_or("workflow HTTP requires a deployment")?
            .infrastructure
            .admission
            .capacity as usize;
        let weak = Arc::downgrade(pg);
        if !pg.automatic_recovery() {
            let (local, rx) = Local::channel(pg.identity().await?, capacity);
            let worker = tokio::spawn(Local::run(weak, local.book.clone(), rx));
            return Ok(Self {
                queue: Queue::Local(local),
                worker,
            });
        }
        let notify = Arc::new(Notify::new());
        let wake = notify.clone();
        let worker = tokio::spawn(async move {
            while let Some(pg) = weak.upgrade() {
                let next = pg.dispatch_pending().await;
                drop(pg);
                match next {
                    Ok(true) => continue,
                    Ok(false) => tokio::select! {
                        _ = wake.notified() => (),
                        _ = sleep(Duration::from_secs(1)) => (),
                    },
                    Err(reason) => {
                        eprintln!("workflow recovery deferred: {reason}");
                        sleep(Duration::from_millis(250)).await;
                    }
                }
            }
        });
        Ok(Self {
            queue: Queue::Durable(notify),
            worker,
        })
    }

    pub(super) async fn admit(
        &self,
        pg: &PostgresApplication,
        route: &Route,
        policy: &WorkflowHttp,
        bytes: &[u8],
    ) -> Result<Response> {
        let rev = &pg.app.revision;
        let Some(intent) = decode(&pg.app, route, policy, bytes) else {
            return Ok(http::reply(
                Code::BAD_REQUEST,
                json!({"code":"InvalidRequest"}),
                rev,
            ));
        };
        let admitted = match &self.queue {
            Queue::Local(local) => local.admit(intent),
            Queue::Durable(wake) => {
                let result = pg
                    .admit_at(
                        intent.operation,
                        &intent.binding,
                        &intent.request_id,
                        intent.input,
                    )
                    .await?;
                if matches!(result, Admission::Accepted(_)) {
                    wake.notify_one();
                }
                result
            }
        };
        Ok(match admitted {
            Admission::Accepted(id) => http::reply(
                Code::ACCEPTED,
                json!({"operationId":id,"resultUrl":policy.poll_path.replace("{id}", &id)}),
                rev,
            ),
            Admission::Conflict => http::reply(
                Code::CONFLICT,
                json!({"code":"RequestIdentityConflict"}),
                rev,
            ),
            Admission::Full => http::empty(Code::SERVICE_UNAVAILABLE, rev),
        })
    }

    pub(super) async fn poll(
        &self,
        pg: &PostgresApplication,
        policy: &WorkflowHttp,
        id: &str,
    ) -> Result<Response> {
        let rev = &pg.app.revision;
        let status = match &self.queue {
            Queue::Local(local) => local.result(&policy.key, id),
            Queue::Durable(_) => pg.status_for(id, Some(&policy.key)).await?,
        };
        let fault = || {
            http::reply(
                Code::INTERNAL_SERVER_ERROR,
                json!({"code":"ExecutionFailed"}),
                rev,
            )
        };
        Ok(match status {
            None => http::not_found(rev),
            Some(WorkflowStatus::Pending) => http::empty(Code::ACCEPTED, rev),
            Some(WorkflowStatus::Cancelling) => {
                http::reply(Code::ACCEPTED, json!({"status":"Cancelling"}), rev)
            }
            Some(WorkflowStatus::Cancelled) => {
                http::reply(Code::OK, json!({"status":"Cancelled"}), rev)
            }
            Some(WorkflowStatus::Failed) => fault(),
            Some(WorkflowStatus::Completed(outcome)) => {
                match policy.results.iter().find(|(token, _)| token == &outcome) {
                    Some((_, Some(status))) => {
                        http::reply(Code::OK, json!({"status":status,"outcome":outcome}), rev)
                    }
                    _ => fault(),
                }
            }
        })
    }
}

// This HTTP profile restricts integer payloads to i32 and strings to nonblank
// PostgreSQL text. Domain guards (including quantity positivity) still run later.
fn decode(
    app: &crate::Application,
    route: &Route,
    policy: &WorkflowHttp,
    bytes: &[u8],
) -> Option<Intent> {
    let Action::Workflow(w) = &app.ops[route.operation].action else {
        return None;
    };
    let Json::Object(mut fields) = strict::request(bytes).ok()? else {
        return None;
    };
    let Json::String(request_id) = fields.remove(&policy.identity)? else {
        return None;
    };
    if !opaque(&request_id)
        || !fields.values().all(|v| match v {
            Json::String(s) => opaque(s),
            Json::Number(n) => n.as_i64().is_some_and(|n| i32::try_from(n).is_ok()),
            Json::Bool(_) => true,
            _ => false,
        })
    {
        return None;
    }
    w.bind_input(app, fields.clone()).ok()?;
    Some(Intent {
        request_id,
        binding: policy.key.clone(),
        operation: route.operation,
        input: Json::Object(fields),
    })
}

impl Local {
    fn channel(prefix: String, capacity: usize) -> (Self, mpsc::Receiver<usize>) {
        let (sender, receiver) = mpsc::channel(capacity);
        (
            Self {
                prefix,
                book: Arc::default(),
                sender,
            },
            receiver,
        )
    }

    async fn run(
        host: Weak<PostgresApplication>,
        book: Arc<Mutex<Book>>,
        mut receiver: mpsc::Receiver<usize>,
    ) {
        while let Some(slot) = receiver.recv().await {
            let Some(pg) = host.upgrade() else { break };
            let intent = book.lock().expect("admission lock").entries[slot]
                .request
                .clone();
            // Public polling IDs expire with this host. Durable step receipts
            // require a separately allocated occurrence that is never reused.
            let result = match pg.identity().await {
                Ok(instance) => {
                    pg.workflow_at(intent.operation, &intent.binding, &instance, intent.input)
                        .await
                }
                Err(error) => Err(error),
            };
            if let Err(reason) = &result {
                eprintln!("workflow failed: {reason}");
            }
            book.lock().expect("admission lock").entries[slot].outcome = Some(result);
        }
    }

    fn admit(&self, request: Intent) -> Admission {
        let mut data = self.book.lock().expect("admission lock");
        let id = if let Some(&slot) = data.requests.get(&request.request_id) {
            let entry = &data.entries[slot];
            if entry.request != request {
                return Admission::Conflict;
            }
            entry.id.clone()
        } else {
            // Reserve capacity before publishing either index. Duplicates
            // above stay readable even after the final slot is occupied.
            if data.entries.len() >= self.sender.max_capacity() {
                return Admission::Full;
            }
            let Ok(permit) = self.sender.try_reserve() else {
                return Admission::Full;
            };
            let slot = data.entries.len();
            let id = format!("{}-{slot}", self.prefix);
            data.operations.insert(id.clone(), slot);
            data.requests.insert(request.request_id.clone(), slot);
            data.entries.push(Entry {
                request,
                id: id.clone(),
                outcome: None,
            });
            permit.send(slot);
            id
        };
        Admission::Accepted(id)
    }

    fn result(&self, binding: &str, id: &str) -> Option<WorkflowStatus> {
        let data = self.book.lock().expect("admission lock");
        let slot = *data.operations.get(id)?;
        let entry = &data.entries[slot];
        if entry.request.binding != binding {
            return None;
        }
        Some(match &entry.outcome {
            None => WorkflowStatus::Pending,
            Some(Ok(outcome)) => WorkflowStatus::Completed(outcome.clone()),
            Some(Err(_)) => WorkflowStatus::Failed,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn polling_is_scoped_and_replay_precedes_capacity() {
        let (local, mut rx) = Local::channel("host".into(), 1);
        let req = Intent {
            request_id: "r".into(),
            binding: "http:a".into(),
            operation: 0,
            input: json!({"n":1}),
        };
        let Admission::Accepted(id) = local.admit(req.clone()) else {
            panic!()
        };
        assert!(matches!(local.admit(req.clone()), Admission::Accepted(other) if other == id));
        assert!(matches!(
            local.admit(Intent {
                input: json!({"n":2}),
                ..req.clone()
            }),
            Admission::Conflict
        ));
        assert!(matches!(
            local.admit(Intent {
                request_id: "new".into(),
                ..req
            }),
            Admission::Full
        ));
        assert!(local.result("http:b", &id).is_none());
        assert!(matches!(
            local.result("http:a", &id),
            Some(WorkflowStatus::Pending)
        ));
        assert_eq!(rx.try_recv().unwrap(), 0);
        assert!(rx.try_recv().is_err());
    }
}
