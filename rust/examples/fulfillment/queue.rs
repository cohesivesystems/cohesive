//! Admission is host-local. A single receiver owns execution independently of
//! client connections. The lifetime cap also bounds the pending channel.
use super::{Pg, error, fault, reply};
use axum::{
    http::StatusCode as Code,
    response::{IntoResponse, Response},
};
use serde::Deserialize;
use serde_json::json;
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
};
use tokio::sync::mpsc;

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
pub struct Queue {
    prefix: String,
    book: Arc<Mutex<Book>>,
    sender: mpsc::Sender<usize>,
}

impl Queue {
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
                    let req = &entry.request;
                    (
                        entry.id.clone(),
                        json!({"orderId":req.order_id,"sku":req.sku,"quantity":req.quantity}),
                    )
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

    pub fn admit(&self, request: Request) -> Response {
        if [&request.request_id, &request.order_id, &request.sku]
            .iter()
            .any(|s| s.trim().is_empty() || s.contains('\0'))
        {
            return Code::BAD_REQUEST.into_response();
        }
        let mut data = self.book.lock().expect("admission lock");
        let id = if let Some(&slot) = data.requests.get(&request.request_id) {
            let entry = &data.entries[slot];
            if entry.request != request {
                return error(Code::CONFLICT, "RequestIdentityConflict");
            }
            entry.id.clone()
        } else {
            // Reserve capacity before publishing either index. Duplicates
            // above stay readable even after the final slot is occupied.
            if data.entries.len() >= self.sender.max_capacity() {
                return Code::SERVICE_UNAVAILABLE.into_response();
            }
            let Ok(permit) = self.sender.try_reserve() else {
                return Code::SERVICE_UNAVAILABLE.into_response();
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
        reply(
            Code::ACCEPTED,
            json!({"operationId":id,"resultUrl":format!("/fulfillment/results/{id}")}),
        )
    }

    pub fn result(&self, id: &str) -> Response {
        let data = self.book.lock().expect("admission lock");
        let Some(&slot) = data.operations.get(id) else {
            return Code::NOT_FOUND.into_response();
        };
        match &data.entries[slot].outcome {
            None => Code::ACCEPTED.into_response(),
            Some(Ok(outcome)) if outcome != "ExecutionFailed" => {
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

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn capacity_preserves_identity_and_never_enqueues_a_retry() {
        const LIMIT: usize = 3;
        let (queue, mut rx) = Queue::channel("host".into(), LIMIT);
        let req = |n: usize| Request {
            request_id: n.to_string(),
            order_id: "order".into(),
            sku: "sku".into(),
            quantity: 1,
        };
        for i in 0..LIMIT {
            assert_eq!(queue.admit(req(i)).status(), Code::ACCEPTED);
        }
        assert_eq!(queue.admit(req(LIMIT)).status(), Code::SERVICE_UNAVAILABLE);
        assert_eq!(queue.admit(req(0)).status(), Code::ACCEPTED);
        assert_eq!(
            queue
                .admit(Request {
                    quantity: 2,
                    ..req(0)
                })
                .status(),
            Code::CONFLICT
        );
        for i in 0..LIMIT {
            assert_eq!(rx.try_recv().unwrap(), i);
        }
        assert!(rx.try_recv().is_err());
    }
}
