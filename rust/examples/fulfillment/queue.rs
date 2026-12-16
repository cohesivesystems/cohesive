//! The Lean deployment selects the home of admissions and polling results.
//! The host starts one dispatcher after deployment verification. A notification
//! only reduces latency. PostgreSQL remains authoritative across restarts.
use super::{Pg, error, fault, reply};
use axum::{
    http::StatusCode as Code,
    response::{IntoResponse, Response},
};
use cohesive_host::{Admission, WorkflowStatus};
use serde::Deserialize;
use serde_json::json;
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
};
use tokio::sync::mpsc;
use tokio::{
    sync::Notify,
    time::{Duration, sleep},
};

#[derive(Deserialize, Clone, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Request {
    request_id: String,
    order_id: String,
    sku: String,
    quantity: i32,
}

struct Entry {
    request: Request,
    id: String,
    outcome: Option<Result<String, String>>,
}

#[derive(Default)]
struct Book {
    requests: HashMap<String, usize>,
    operations: HashMap<String, usize>,
    entries: Vec<Entry>,
}

#[derive(Clone)]
pub(super) struct Local {
    prefix: String,
    book: Arc<Mutex<Book>>,
    sender: mpsc::Sender<usize>,
}

impl Request {
    fn input(&self) -> serde_json::Value {
        json!({"orderId":self.order_id, "sku":self.sku, "quantity":self.quantity})
    }
}

#[derive(Clone)]
pub enum Queue {
    Local(Local),
    Durable(Pg, Arc<Notify>),
}

impl Queue {
    pub async fn start(pg: Pg, capacity: usize) -> Result<Self, String> {
        if !pg.automatic_recovery() {
            let prefix = pg.identity().await?;
            return Ok(Self::Local(Local::start(pg, prefix, capacity)));
        }
        let notify = Arc::new(Notify::new());
        let wake = notify.clone();
        let worker = pg.clone();
        tokio::spawn(async move {
            loop {
                match worker.dispatch_pending().await {
                    Ok(true) => continue,
                    Ok(false) => {
                        tokio::select! {
                            _ = wake.notified() => (),
                            _ = sleep(Duration::from_secs(1)) => (),
                        }
                    }
                    Err(reason) => {
                        eprintln!("workflow recovery deferred: {reason}");
                        sleep(Duration::from_millis(250)).await;
                    }
                }
            }
        });
        Ok(Self::Durable(pg, notify))
    }

    pub async fn admit(&self, request: Request) -> Response {
        if [&request.request_id, &request.order_id, &request.sku]
            .iter()
            .any(|s| s.trim().is_empty() || s.contains('\0'))
        {
            return Code::BAD_REQUEST.into_response();
        }
        let admitted = match self {
            Self::Local(local) => local.admit(request),
            Self::Durable(pg, wake) => {
                match pg
                    .admit_workflow("fulfill", &request.request_id, request.input())
                    .await
                {
                    Ok(result) => {
                        if matches!(result, Admission::Accepted(_)) {
                            wake.notify_one();
                        }
                        result
                    }
                    Err(error) => return super::failed(error),
                }
            }
        };
        match admitted {
            Admission::Accepted(id) => reply(
                Code::ACCEPTED,
                json!({"operationId":id,"resultUrl":format!("/fulfillment/results/{id}")}),
            ),
            Admission::Conflict => error(Code::CONFLICT, "RequestIdentityConflict"),
            Admission::Full => Code::SERVICE_UNAVAILABLE.into_response(),
        }
    }

    pub async fn result(&self, id: &str) -> Response {
        let status = match self {
            Self::Local(local) => local.result(id),
            Self::Durable(pg, _) => match pg.workflow_status(id).await {
                Ok(status) => status,
                Err(error) => {
                    eprintln!("workflow status unavailable: {error}");
                    return Code::SERVICE_UNAVAILABLE.into_response();
                }
            },
        };
        match status {
            None => Code::NOT_FOUND.into_response(),
            Some(WorkflowStatus::Pending) => Code::ACCEPTED.into_response(),
            Some(WorkflowStatus::Completed(outcome)) if outcome != "ExecutionFailed" => {
                let status = if outcome == "ReservedAndSubmitted" {
                    "Submitted"
                } else {
                    "Rejected"
                };
                reply(Code::OK, json!({"status":status,"outcome":outcome}))
            }
            _ => fault(),
        }
    }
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

    pub fn start(pg: Pg, prefix: String, capacity: usize) -> Self {
        let (queue, mut receiver) = Self::channel(prefix, capacity);
        let book = queue.book.clone();
        tokio::spawn(async move {
            while let Some(slot) = receiver.recv().await {
                let (id, args) = {
                    let data = book.lock().expect("admission lock");
                    let entry = &data.entries[slot];
                    (entry.id.clone(), entry.request.input())
                };
                // The public polling ID lives only in this book. Allocate
                // a separate durable occurrence before invoking any steps.
                let result = match pg.identity().await {
                    Ok(instance) => pg.workflow("fulfill", &instance, args).await,
                    Err(error) => Err(error),
                };
                if let Err(reason) = &result {
                    eprintln!("operation {id} failed: {reason}");
                }
                book.lock().expect("admission lock").entries[slot].outcome = Some(result);
            }
        });
        queue
    }

    fn admit(&self, request: Request) -> Admission {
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

    fn result(&self, id: &str) -> Option<WorkflowStatus> {
        let data = self.book.lock().expect("admission lock");
        let slot = *data.operations.get(id)?;
        Some(match &data.entries[slot].outcome {
            None => WorkflowStatus::Pending,
            Some(Ok(outcome)) => WorkflowStatus::Completed(outcome.clone()),
            Some(Err(_)) => WorkflowStatus::Failed,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn capacity_preserves_identity_and_never_enqueues_a_retry() {
        const LIMIT: usize = 3;
        let (local, mut rx) = Local::channel("host".into(), LIMIT);
        let queue = Queue::Local(local);
        let req = |n: usize| Request {
            request_id: n.to_string(),
            order_id: "order".into(),
            sku: "sku".into(),
            quantity: 1,
        };
        for i in 0..LIMIT {
            assert_eq!(queue.admit(req(i)).await.status(), Code::ACCEPTED);
        }
        assert_eq!(
            queue.admit(req(LIMIT)).await.status(),
            Code::SERVICE_UNAVAILABLE
        );
        assert_eq!(queue.admit(req(0)).await.status(), Code::ACCEPTED);
        assert_eq!(
            queue
                .admit(Request {
                    quantity: 2,
                    ..req(0)
                })
                .await
                .status(),
            Code::CONFLICT
        );
        for i in 0..LIMIT {
            assert_eq!(rx.try_recv().unwrap(), i);
        }
        assert!(rx.try_recv().is_err());
    }
}
