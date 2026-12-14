//! Event-sourced local repository for finite, keyed passes. A registration
//! freezes the only external observation. Dispatch and resolution are
//! separate events in application order, even across instances. The entity projection is
//! private and disposable until the journal has been atomically replaced.
use super::*;
use crate::{
    host::journal::Storage,
    plan::{
        Object,
        application::{ChildRequest, Request as Bound, Work},
        fingerprint,
    },
};
use serde::Serialize;
use std::{collections::BTreeMap, path::Path};

const FORMAT: &str = "keyed-batches-v1";

#[derive(Serialize, Deserialize, PartialEq, Clone)]
#[serde(deny_unknown_fields)]
struct Start {
    method: String,
    body: Object,
}

// Include observation identity as well as position so a ticket cannot
// advance a different instance or a different capture of the same request.
#[derive(Serialize, Deserialize, PartialEq, Clone)]
#[serde(deny_unknown_fields)]
struct Ticket {
    capture: String,
    batch: usize,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Delivery {
    Start(Start),
    Advance(Ticket),
    Execute { ticket: Ticket, position: usize },
    Drain(Ticket),
    Read { method: String, id: String },
}

#[derive(Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Event {
    Registered {
        instance: String,
        request: Start,
        rows: Vec<Json>,
        capture: String,
    },
    Dispatched {
        instance: String,
        ticket: Ticket,
        requests: Vec<ChildRequest>,
    },
    Resolved {
        instance: String,
        ticket: Ticket,
        // None selects all remaining children of this exact dispatch.
        position: Option<usize>,
        replies: Vec<(usize, String, bool)>,
        result: Option<(String, bool)>,
    },
    Committed {
        instance: String,
        ticket: Ticket,
        positions: Vec<usize>,
        result: Option<(String, bool)>,
    },
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct History {
    format: String,
    projection: String,
    revision: String,
    pins: BTreeMap<String, String>,
    events: Vec<Event>,
}

struct Instance<'a> {
    request: Start,
    capture: String,
    work: Work<'a>,
    // Keep only the current (or most recently joined) batch for inspection.
    // Earlier exact requests and replies remain in the ordered journal.
    batch: Option<Children>,
}

struct Children {
    ticket: Ticket,
    requests: Vec<ChildRequest>,
    results: Vec<Option<(String, bool)>>,
}

impl Instance<'_> {
    fn active(&self) -> bool {
        self.batch
            .as_ref()
            .is_some_and(|b| b.ticket.batch == self.work.completed)
    }

    fn ticket(&self) -> Ticket {
        Ticket {
            capture: self.capture.clone(),
            batch: self.work.completed,
        }
    }

    fn status(&self, instance: &str, revision: &str) -> Json {
        let mut reply =
            json!({"revision":revision,"instance":instance,"completed":self.work.completed});
        if let Some((outcome, failed)) = self.work.terminal {
            reply["outcome"] = json!(outcome);
            if failed {
                reply["failed"] = json!(true);
            }
        } else {
            reply["next"] = if self.active() {
                json!({"drain":self.ticket()})
            } else {
                json!({"advance":self.ticket()})
            };
            reply["positions"] = json!(self.work.next());
        }
        if let Some(batch) = &self.batch {
            let mut children = Vec::with_capacity(batch.requests.len());
            for (request, result) in batch.requests.iter().zip(&batch.results) {
                let mut child = json!({"request": request, "ticket": batch.ticket});
                if let Some((outcome, failed)) = result {
                    child["result"] = json!({"outcome": outcome, "failed": failed});
                } else {
                    child["next"] = json!({"execute": {
                        "ticket": batch.ticket, "position": request.position
                    }});
                }
                children.push(child);
            }
            reply["children"] = Json::Array(children);
        }
        reply
    }

    // Recompute the exact eligible set on replay. A caller can select a
    // position or drain the batch, never provide an outcome or redirect work.
    fn resolve(
        &mut self,
        live: &Live,
        instance: &str,
        ticket: &Ticket,
        position: Option<usize>,
    ) -> Result<Option<Event>, String> {
        let members = self
            .work
            .child_batch(ticket.batch)
            .ok_or("unknown child batch")?;
        if ticket.capture != self.capture
            || ticket.batch > self.work.completed
            || position.is_some_and(|i| members.binary_search(&i).is_err())
        {
            return Err("invalid child ticket".into());
        }
        if ticket.batch < self.work.completed {
            return Ok(None);
        }
        if !self.active() {
            return Err("children have not been dispatched".into());
        }
        let batch = self.batch.as_mut().expect("active dispatch");
        let mut selected = Vec::new();
        for (&i, result) in members.iter().zip(&batch.results) {
            if result.is_none() && position.is_none_or(|p| p == i) {
                selected.push(i);
            }
        }
        if selected.is_empty() {
            return Ok(None);
        }
        let decisions = self
            .work
            .execute_children(&live.app, &selected, |op, key, cmd| {
                live.apply(op, key, cmd)
                    .map_err(|(_, message)| message.to_string())
            })?;
        let mut replies = Vec::with_capacity(selected.len());
        for (i, (outcome, failed)) in selected.into_iter().zip(decisions) {
            let slot = members.binary_search(&i).expect("selected position");
            batch.results[slot] = Some((outcome.clone(), failed));
            replies.push((i, outcome, failed));
        }
        if batch.results.iter().all(Option::is_some) {
            self.work.join_children(&batch.results)?;
        }
        Ok(Some(Event::Resolved {
            instance: instance.into(),
            ticket: ticket.clone(),
            position,
            replies,
            result: self.work.terminal.map(|(s, f)| (s.to_owned(), f)),
        }))
    }

    async fn commit(&mut self, live: &Live, instance: &str) -> Result<Event, String> {
        if self.active() {
            return Err("duplicate dispatch".into());
        }
        let ticket = self.ticket();
        if let Some(requests) = self.work.dispatch()? {
            self.batch = Some(Children {
                ticket: self.ticket(),
                results: vec![None; requests.len()],
                requests: requests.clone(),
            });
            return Ok(Event::Dispatched {
                instance: instance.into(),
                ticket,
                requests,
            });
        }
        let positions = self
            .work
            .next()
            .ok_or("instance already terminal")?
            .to_vec();
        self.work
            .advance(&live.app, |op, key, cmd| {
                live.apply(op, key, cmd)
                    .map_err(|(_, message)| message.to_string())
            })
            .await?;
        Ok(Event::Committed {
            instance: instance.into(),
            ticket,
            positions,
            result: self.work.terminal.map(|(s, f)| (s.to_owned(), f)),
        })
    }
}

impl Live {
    // Check the final entity projection as well as control flow. An
    // interpreter change could preserve the outcome but alter a slot.
    fn projection_digest(&self) -> Result<String, String> {
        use sha2::{Digest, Sha256};
        let mut digest = Sha256::new();
        for (root, repository) in self.stores.iter().enumerate() {
            let index = repository.0.read().map_err(|_| UNAVAILABLE)?;
            for (key, entry) in &index.rows {
                let row = entry.read().map_err(|_| UNAVAILABLE)?;
                serde_json::to_writer(&mut digest, &(root, key, &*row))
                    .map_err(|e| e.to_string())?;
            }
        }
        Ok(format!("{:x}", digest.finalize()))
    }

    fn bind_start(&self, instance: &str, request: &Start) -> Result<Bound<'_>, String> {
        if !valid_id(instance) || instance.len() > 128 {
            return Err("invalid instance ID".into());
        }
        let op = *self
            .app
            .lines
            .get(&request.method)
            .ok_or("unknown workflow method")?;
        let Action::Workflow(program) = &self.app.ops[op].action else {
            return Err("expected workflow method".into());
        };
        program.bind(&self.app, request.body.clone())
    }

    // Pure registration on both start and restore. Only a fresh start
    // has access to the live acquisition path.
    fn register<'a>(
        &'a self,
        instance: &str,
        request: &Start,
        bound: Bound<'a>,
        rows: &[Json],
    ) -> Result<Instance<'a>, String> {
        let capture = fingerprint(
            &serde_json::to_string(&(
                FORMAT,
                &self.app.revision,
                &self.queries.pins,
                instance,
                request,
                rows,
            ))
            .map_err(|e| e.to_string())?,
        );
        let work = bound.register(&self.app, rows)?;
        Ok(Instance {
            request: request.clone(),
            batch: None,
            capture,
            work,
        })
    }

    async fn restore(&self, history: &History) -> Result<BTreeMap<String, Instance<'_>>, String> {
        if history.format != FORMAT {
            return Err("unsupported journal format".into());
        }
        if history.revision != self.app.revision || history.pins != self.queries.pins {
            return Err("journal revision or physical pins changed".into());
        }
        let mut states = BTreeMap::new();
        for event in &history.events {
            match event {
                Event::Registered {
                    instance,
                    request,
                    rows,
                    capture,
                } => {
                    let bound = self.bind_start(instance, request)?;
                    let state = self.register(instance, request, bound, rows)?;
                    if *capture != state.capture || states.insert(instance.clone(), state).is_some()
                    {
                        return Err("invalid journal registration".into());
                    }
                }
                Event::Resolved {
                    instance,
                    ticket,
                    position,
                    ..
                } => {
                    let state = states
                        .get_mut(instance)
                        .ok_or("unregistered journal instance")?;
                    if state.resolve(self, instance, ticket, *position)?.as_ref() != Some(event) {
                        return Err("inconsistent child reply".into());
                    }
                }
                Event::Dispatched { instance, .. } | Event::Committed { instance, .. } => {
                    let state = states
                        .get_mut(instance)
                        .ok_or("unregistered journal instance")?;
                    // A forged sequence, membership or terminal decision
                    // fails before any projection can be observed.
                    if state.commit(self, instance).await? != *event {
                        return Err("inconsistent journal batch".into());
                    }
                }
            }
        }
        if !history.events.is_empty() && history.projection != self.projection_digest()? {
            return Err("journal entity projection mismatch".into());
        }
        Ok(states)
    }
}

impl Runtime {
    /// Accept one durable workflow delivery on a private Unix filesystem.
    /// Use a fresh, query-bound runtime per call. Pass JSON null for status,
    /// a start envelope to capture work, a returned ticket to advance a batch,
    /// execute one child or drain pending siblings, or a point read to inspect the shared entity projection.
    /// Exact retries return current status. All instances in a directory
    /// share one revision, repository, lock and commit order.
    ///
    /// # Errors
    /// Rejects volatile applications, shared runtimes, missing bindings,
    /// incompatible history, concurrent writers, invalid deliveries and
    /// failed reads or writes. Retry the identical delivery after uncertain I/O.
    pub async fn resume(self, dir: &Path, instance: &str, input: &[u8]) -> Result<Json, String> {
        let Mode::Linked(live) = self.0 else {
            return Err("expected linked application".into());
        };
        let live = Arc::try_unwrap(live)
            .map_err(|_| "shared runtime")?
            .into_inner();
        if !live.app.durable || live.queries.pins.is_empty() {
            return Err("resume requires a bound durable application".into());
        }
        if !valid_id(instance) || instance.len() > 128 {
            return Err("invalid instance ID".into());
        }
        let delivery: Option<Delivery> =
            serde_json::from_slice(input).map_err(|e| e.to_string())?;
        let storage = Storage::lock(dir, "application")?;
        let mut history = match storage.read::<History>()? {
            Some(stored) if stored.events.is_empty() => return Err("empty journal".into()),
            Some(stored) => stored,
            None => History {
                format: FORMAT.to_owned(),
                projection: String::new(),
                revision: live.app.revision.clone(),
                pins: live.queries.pins.clone(),
                events: vec![],
            },
        };
        let mut states = live.restore(&history).await?;
        let count = history.events.len();
        let mut projection = None;
        match delivery {
            Some(Delivery::Start(request)) => {
                if let Some(prior) = states.get(instance) {
                    if prior.request != request {
                        return Err("conflicting instance request".into());
                    }
                } else {
                    let bound = live.bind_start(instance, &request)?;
                    let (query, args) = bound.acquisition()?;
                    let mut result = live
                        .read_query(query, args)
                        .await
                        .map_err(|(_, body)| body.to_string())?;
                    let Json::Array(rows) = result["rows"].take() else {
                        return Err("missing observation".into());
                    };
                    let state = live.register(instance, &request, bound, &rows)?;
                    history.events.push(Event::Registered {
                        instance: instance.into(),
                        request,
                        rows,
                        capture: state.capture.clone(),
                    });
                    states.insert(instance.to_owned(), state);
                }
            }
            Some(Delivery::Advance(ticket)) => {
                let state = states.get_mut(instance).ok_or("unknown instance")?;
                if ticket.capture != state.capture || ticket.batch > state.work.completed {
                    return Err("invalid batch ticket".into());
                }
                if ticket.batch == state.work.completed && !state.active() {
                    history.events.push(state.commit(&live, instance).await?);
                }
            }
            Some(action @ (Delivery::Execute { .. } | Delivery::Drain(_))) => {
                let (ticket, position) = match action {
                    Delivery::Execute { ticket, position } => (ticket, Some(position)),
                    Delivery::Drain(ticket) => (ticket, None),
                    _ => unreachable!(),
                };
                let state = states.get_mut(instance).ok_or("unknown instance")?;
                if let Some(event) = state.resolve(&live, instance, &ticket, position)? {
                    history.events.push(event);
                }
            }
            Some(Delivery::Read { method, id }) => {
                let op = *live.app.lines.get(&method).ok_or("unknown point read")?;
                if !matches!(live.app.ops[op].action, Action::Query(_)) {
                    return Err("expected point read".into());
                }
                let (_, body) = live
                    .dispatch(op, Some(id), None, None)
                    .await
                    .map_err(|(_, body)| body.to_string())?;
                projection = Some(body);
            }
            None => {}
        }
        let state = states.get(instance).ok_or("unknown instance")?;
        if history.events.len() != count {
            history.projection = live.projection_digest()?;
            storage.replace(&history)?;
        }
        storage.sync()?;
        let mut reply = state.status(instance, &live.app.revision);
        if let Some(value) = projection {
            reply["read"] = value;
        }
        Ok(reply)
    }
}
