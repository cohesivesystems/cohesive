//! Event-sourced local repository for finite, keyed passes. A registration
//! freezes the query. Each resume records the observation for one wait.
//! Dispatch and activation are separate events in application order, even
//! across instances. Entity writes and waits become visible together when
//! the journal has been atomically replaced.
use super::*;
use crate::{
    host::journal::Storage,
    plan::{
        Object,
        application::{ChildRequest, ChildStep, Observation, Request as Bound, Wait, Work},
        fingerprint,
    },
};
use serde::Serialize;
use std::{collections::BTreeMap, path::Path};

mod checkpoint;
use checkpoint::Checkpoint;

// Capture and wait identities stay on v1 even after a physical upgrade.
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
    Compact,
    Start(Start),
    Advance(Ticket),
    Execute {
        ticket: Ticket,
        position: usize,
    },
    Drain(Ticket),
    Resume {
        ticket: Ticket,
        position: usize,
        registration: String,
        observation: Observation,
    },
    Read {
        method: String,
        id: String,
    },
}

#[derive(Serialize, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
struct Registration {
    instance: String,
    request: Start,
    rows: Vec<Json>,
    capture: String,
}

#[derive(Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Event {
    Registered(Registration),
    Dispatched {
        instance: String,
        ticket: Ticket,
        requests: Vec<ChildRequest>,
    },
    Resolved {
        instance: String,
        ticket: Ticket,
        // None selects only unstarted children of this dispatch.
        position: Option<usize>,
        replies: Vec<(usize, String, bool)>,
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        waits: Vec<(usize, Wait<i64>)>,
        #[serde(skip_serializing_if = "Option::is_none")]
        resume: Option<(String, Observation)>,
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    checkpoint: Option<Checkpoint>,
    events: Vec<Event>,
}

struct Instance<'a> {
    request: Start,
    capture: String,
    work: Work<'a>,
    // Keep only the current (or most recently joined) batch for inspection.
    // Compacted history retains retry evidence for earlier batches.
    batch: Option<Children>,
}

// Per-position metadata belongs to the current dispatch only. The verified
// journal itself is the receipt store for retries, including older batches.
#[derive(Default, Clone)]
struct Activation {
    observed_at: Option<i64>,
    registration: Option<String>,
}

struct Children {
    ticket: Ticket,
    requests: Vec<ChildRequest>,
    results: Vec<Option<ChildStep>>,
    activations: Vec<Activation>,
}

impl Children {
    fn new(ticket: Ticket, requests: Vec<ChildRequest>) -> Self {
        Self {
            ticket,
            results: vec![None; requests.len()],
            activations: vec![Activation::default(); requests.len()],
            requests,
        }
    }

    // Both fresh execution and checkpoint restore derive the registration
    // from the same admitted wait. Untimed checkpoints preserve prior time.
    fn record(&mut self, slot: usize, step: ChildStep, at: Option<i64>) {
        let activation = &mut self.activations[slot];
        activation.observed_at = at.or(activation.observed_at);
        activation.registration = match &step {
            ChildStep::Waiting(wait) => Some(registration(
                &self.ticket,
                self.requests[slot].position,
                wait,
            )),
            ChildStep::Returned(..) => None,
        };
        self.results[slot] = Some(step);
    }
}

// The capture pins the application and parent, the position pins the child.
// Acyclic continuation graphs cannot revisit a wait within one occurrence.
// keyed-batches-v1 fixes the compact tuple encoding, including field
// order and wire names. Change it only with a journal migration. The
// compatibility vectors below pin all three wait forms.
fn registration(ticket: &Ticket, position: usize, wait: &Wait<i64>) -> String {
    fingerprint(&serde_json::to_string(&(ticket, position, wait)).expect("serializable child wait"))
}

impl Event {
    // Only an incoming delivery can be a retry. A repeated journal event
    // must still pass normal replay, which rejects a consumed registration.
    fn is_retry(&self, owner: &str, delivery: &Delivery) -> Result<bool, String> {
        let (
            Self::Resolved {
                instance,
                ticket,
                position: Some(slot),
                resume: Some((id, accepted)),
                ..
            },
            Delivery::Resume {
                ticket: incoming,
                position,
                registration,
                observation,
            },
        ) = (self, delivery)
        else {
            return Ok(false);
        };
        if registration != id {
            return Ok(false);
        }
        if instance != owner || incoming != ticket || position != slot || observation != accepted {
            return Err("conflicting child observation".into());
        }
        Ok(true)
    }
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
            if !self.active() {
                reply["next"] = json!({"advance":self.ticket()});
            }
            reply["positions"] = json!(self.work.next());
        }
        if let Some(batch) = &self.batch {
            let mut children = Vec::with_capacity(batch.requests.len());
            for ((request, result), activation) in batch
                .requests
                .iter()
                .zip(&batch.results)
                .zip(&batch.activations)
            {
                let mut child = json!({"request": request, "ticket": batch.ticket});
                match result {
                    Some(ChildStep::Returned(outcome, failed)) => {
                        child["result"] = json!({"outcome": outcome, "failed": failed});
                    }
                    Some(ChildStep::Waiting(wait)) => {
                        child["wait"] = json!(wait);
                        let mut target = json!({"ticket": batch.ticket, "position": request.position,
                            "registration": activation.registration});
                        if matches!(wait, Wait::Checkpoint { .. }) {
                            target["observation"] = json!(Observation::Continue);
                            child["next"] = json!({"resume": target});
                            if reply.get("next").is_none() {
                                reply["next"] = child["next"].clone();
                            }
                        } else {
                            child["resume"] = target;
                        }
                    }
                    None => {
                        child["next"] = json!({"execute": {
                            "ticket": batch.ticket, "position": request.position
                        }});
                        reply["next"] = json!({"drain":batch.ticket});
                    }
                }
                children.push(child);
            }
            reply["children"] = Json::Array(children);
            if self.active() && reply.get("next").is_none() {
                reply["waiting"] = json!(true);
            }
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
        resume: Option<(String, Observation)>,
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
            if resume.is_some() {
                return Err("stale child registration".into());
            }
            return Ok(None);
        }
        if !self.active() {
            return Err("children have not been dispatched".into());
        }
        let batch = self.batch.as_mut().expect("active dispatch");
        let mut selected = Vec::new();
        let mut continuation = None;
        if let Some((id, observation)) = &resume {
            let i = position.ok_or("missing child position")?;
            let slot = members.binary_search(&i).expect("validated position");
            let Some(ChildStep::Waiting(wait)) = &batch.results[slot] else {
                return Err("child is not waiting".into());
            };
            let activation = &batch.activations[slot];
            if activation.registration.as_ref() != Some(id) {
                return Err("invalid child registration".into());
            }
            continuation = Some(
                wait.resume(activation.observed_at, observation)
                    .ok_or("observation does not match child wait or deadline")?,
            );
            selected.push(i);
        } else {
            for (&i, result) in members.iter().zip(&batch.results) {
                if result.is_none() && position.is_none_or(|p| p == i) {
                    selected.push(i);
                }
            }
        }
        if selected.is_empty() {
            return Ok(None);
        }
        let decisions =
            self.work
                .execute_children(&live.app, &selected, continuation, |op, key, cmd| {
                    live.apply(op, key, cmd)
                        .map_err(|(_, message)| message.to_string())
                })?;
        let mut replies = Vec::new();
        let mut waits = Vec::new();
        for (i, decision) in selected.into_iter().zip(decisions) {
            let slot = members.binary_search(&i).expect("selected position");
            // Never advance the clock or retire a registration before all
            // selected continuations have executed successfully.
            match &decision {
                ChildStep::Returned(outcome, failed) => replies.push((i, outcome.clone(), *failed)),
                ChildStep::Waiting(wait) => waits.push((i, wait.clone())),
            }
            batch.record(
                slot,
                decision,
                resume
                    .as_ref()
                    .and_then(|(_, observation)| observation.at()),
            );
        }
        self.work.join_children(&batch.results)?;
        Ok(Some(Event::Resolved {
            instance: instance.into(),
            ticket: ticket.clone(),
            position,
            replies,
            waits,
            resume,
            result: self.work.terminal.map(|(s, f)| (s.to_owned(), f)),
        }))
    }

    async fn commit(&mut self, live: &Live, instance: &str) -> Result<Event, String> {
        if self.active() {
            return Err("duplicate dispatch".into());
        }
        let ticket = self.ticket();
        if let Some(requests) = self.work.dispatch()? {
            self.batch = Some(Children::new(ticket.clone(), requests.clone()));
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

    fn reopen<'a>(&'a self, saved: &Registration) -> Result<Instance<'a>, String> {
        let bound = self.bind_start(&saved.instance, &saved.request)?;
        let state = self.register(&saved.instance, &saved.request, bound, &saved.rows)?;
        if saved.capture != state.capture {
            return Err("invalid journal registration".into());
        }
        Ok(state)
    }

    async fn restore(
        &self,
        history: &History,
        owner: &str,
        delivery: &mut Option<Delivery>,
    ) -> Result<BTreeMap<String, Instance<'_>>, String> {
        if history.format != history.expected_format() {
            return Err("unsupported journal format".into());
        }
        if history.revision != self.app.revision || history.pins != self.queries.pins {
            return Err("journal revision or physical pins changed".into());
        }
        let mut states = history.restore_checkpoint(self, owner, delivery)?;
        for event in &history.events {
            match event {
                Event::Registered(saved) => {
                    if states
                        .insert(saved.instance.clone(), self.reopen(saved)?)
                        .is_some()
                    {
                        return Err("duplicate journal registration".into());
                    }
                }
                Event::Resolved {
                    instance,
                    ticket,
                    position,
                    resume,
                    ..
                } => {
                    let state = states
                        .get_mut(instance)
                        .ok_or("unregistered journal instance")?;
                    if state
                        .resolve(self, instance, ticket, *position, resume.clone())
                        .map_err(|e| format!("inconsistent child reply: {e}"))?
                        .as_ref()
                        != Some(event)
                    {
                        return Err("inconsistent child reply".into());
                    }
                    // Match just the incoming receipt during verified replay.
                    // An exact retry becomes a status read. Keep replaying
                    // through the final projection even after a match.
                    if let Some(input) = delivery
                        && event.is_retry(owner, input)?
                    {
                        *delivery = None;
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
        if !states.is_empty() && history.projection != self.projection_digest()? {
            return Err("journal entity projection mismatch".into());
        }
        Ok(states)
    }
}

impl Runtime {
    /// Accept one durable workflow delivery on a private Unix filesystem.
    /// Use a fresh, query-bound runtime per call. Pass JSON null for status,
    /// a start envelope to capture work, a returned ticket to advance a batch,
    /// execute or resume one child, drain unstarted siblings, or a point read
    /// to inspect the shared entity projection. A waiting child accepts only
    /// observations for its exact registration.
    ///
    /// Pass the JSON string `"compact"` to checkpoint all instances and
    /// enable periodic compaction for this directory. This upgrades the file
    /// format and discards covered events. Older hosts cannot read it.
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
        let mut delivery: Option<Delivery> =
            serde_json::from_slice(input).map_err(|e| e.to_string())?;
        let storage = Storage::lock(dir, "application")?;
        let mut history = match storage.read::<History>()? {
            Some(stored) if stored.checkpoint.is_none() && stored.events.is_empty() => {
                return Err("empty journal".into());
            }
            Some(stored) => stored,
            None => History {
                format: FORMAT.to_owned(),
                projection: String::new(),
                revision: live.app.revision.clone(),
                pins: live.queries.pins.clone(),
                checkpoint: None,
                events: vec![],
            },
        };
        let mut states = live.restore(&history, instance, &mut delivery).await?;
        let compact = matches!(delivery, Some(Delivery::Compact));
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
                    history.events.push(Event::Registered(Registration {
                        instance: instance.into(),
                        request,
                        rows,
                        capture: state.capture.clone(),
                    }));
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
            Some(
                action @ (Delivery::Execute { .. } | Delivery::Drain(_) | Delivery::Resume { .. }),
            ) => {
                let (ticket, position, resume) = match action {
                    Delivery::Execute { ticket, position } => (ticket, Some(position), None),
                    Delivery::Drain(ticket) => (ticket, None, None),
                    Delivery::Resume {
                        ticket,
                        position,
                        registration,
                        observation,
                    } => (ticket, Some(position), Some((registration, observation))),
                    _ => unreachable!(),
                };
                let state = states.get_mut(instance).ok_or("unknown instance")?;
                if let Some(event) = state.resolve(&live, instance, &ticket, position, resume)? {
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
            Some(Delivery::Compact) | None => {}
        }
        let state = states.get(instance).ok_or("unknown instance")?;
        let appended = history.events.len() != count;
        if appended || (compact && count > 0) {
            history.projection = live.projection_digest()?;
            if compact || history.checkpoint_due() {
                history.compact(&live, &states)?;
            }
            storage.replace(&history)?;
        }
        storage.sync()?;
        let mut reply = state.status(instance, &live.app.revision);
        if compact {
            reply["compaction"] = history
                .checkpoint
                .as_ref()
                .ok_or("missing checkpoint")?
                .report();
        }
        if let Some(value) = projection {
            reply["read"] = value;
        }
        Ok(reply)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_receipt_requires_the_exact_occurrence_and_observation() {
        let ticket = Ticket {
            capture: "capture".into(),
            batch: 1,
        };
        let event = Event::Resolved {
            instance: "a".into(),
            ticket: ticket.clone(),
            position: Some(2),
            resume: Some(("id".into(), Observation::Clock(10))),
            waits: vec![],
            replies: vec![],
            result: None,
        };
        let resume = |batch, position, id: &str, at| Delivery::Resume {
            ticket: Ticket {
                batch,
                ..ticket.clone()
            },
            position,
            registration: id.into(),
            observation: Observation::Clock(at),
        };
        assert!(event.is_retry("a", &resume(1, 2, "id", 10)).unwrap());
        assert!(!event.is_retry("a", &resume(1, 2, "new", 10)).unwrap());
        assert!(event.is_retry("b", &resume(1, 2, "id", 10)).is_err());
        assert!(event.is_retry("a", &resume(2, 2, "id", 10)).is_err());
        assert!(event.is_retry("a", &resume(1, 3, "id", 10)).is_err());
        assert!(event.is_retry("a", &resume(1, 2, "id", 11)).is_err());
    }

    #[test]
    fn keyed_batches_v1_registration_vectors() {
        let ticket = Ticket {
            capture: "c".repeat(64),
            batch: 1,
        };
        for (wire, digest) in [
            (
                r#"{"checkpoint":{"next":"go"}}"#,
                "519821b6636395dd984d3dd3d2904d5d41ad2224d707297f282ebb55d59ee37b",
            ),
            (
                r#"{"timer":{"dueAt":-1,"next":"go"}}"#,
                "833a2d1c2b6e79552d8e4e50b0e2d3886fa39dc89acfc1eec0be934a4979a7ff",
            ),
            (
                r#"{"signal":{"contract":{"id":"scan","revision":2},"dueAt":20,"retentionMs":86400000,"received":"yes","expired":"no"}}"#,
                "49abc368e51e43ea1aecc12eed184377cff0249cccbb8309cb108f308e28ca26",
            ),
        ] {
            let wait = serde_json::from_str(wire).unwrap();
            assert_eq!(registration(&ticket, 2, &wait), digest);
        }
    }
}
