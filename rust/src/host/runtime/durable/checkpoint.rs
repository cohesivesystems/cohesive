//! An application checkpoint replaces a verified prefix in the same atomic
//! file as the replay tail. Captures stay intact. Schedules, requests, wait
//! identities and parent joins are derived again from the pinned application.
use super::*;
use sha2::{Digest, Sha256};

const COMPACTED: &str = "keyed-batches-v2";
// Physical policy of this opt-in local format, independent of batch width.
const INTERVAL: usize = 32;

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Checkpoint {
    covered: u64,
    instances: Vec<(Registration, Cursor)>,
    changes: Vec<Change>,
    // Sorted by registration. One digest binds the accepted delivery to
    // its exact occurrence without retaining the historical event payload.
    receipts: Vec<(String, String)>,
    digest: String,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Change {
    root: usize,
    key: (String, String),
    state: Object,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Cursor {
    Initial,
    Inline {
        completed: usize,
        exit: Option<(String, bool)>,
    },
    // The last dispatch is retained even after joining for status and retries.
    Children {
        batch: usize,
        steps: Vec<(Option<ChildStep>, Option<i64>)>,
    },
}

fn digest(value: impl Serialize) -> Result<String, String> {
    let mut hash = Sha256::new();
    serde_json::to_writer(&mut hash, &value).map_err(|e| e.to_string())?;
    Ok(format!("{:x}", hash.finalize()))
}

// The registration is the lookup key. This digest is the value that must
// match for a retry, including after an upgrade or a later batch.
fn receipt_digest(
    owner: &str,
    ticket: &Ticket,
    position: usize,
    observation: &Observation,
) -> Result<String, String> {
    digest((owner, ticket, position, observation))
}

impl Cursor {
    fn capture(state: &Instance<'_>) -> Self {
        if let Some(batch) = &state.batch {
            Self::Children {
                batch: batch.ticket.batch,
                steps: batch
                    .results
                    .iter()
                    .zip(&batch.activations)
                    .map(|(step, activation)| (step.clone(), activation.observed_at))
                    .collect(),
            }
        } else if state.work.completed == 0 {
            Self::Initial
        } else {
            Self::Inline {
                completed: state.work.completed,
                exit: state
                    .work
                    .terminal
                    .map(|(name, failed)| (name.to_owned(), failed)),
            }
        }
    }

    fn restore(&self, state: &mut Instance<'_>, checkpoint: &Checkpoint) -> Result<(), String> {
        match self {
            Self::Initial => Ok(()),
            Self::Inline { completed, exit } => state.work.restore_inline(
                *completed,
                exit.as_ref().map(|(name, failed)| (name.as_str(), *failed)),
            ),
            Self::Children { batch, steps } => {
                state.work.completed = *batch;
                let requests = state
                    .work
                    .dispatch()?
                    .ok_or("invalid checkpoint dispatch")?;
                if requests.len() != steps.len() {
                    return Err("invalid checkpoint child count".into());
                }
                let ticket = state.ticket();
                let mut children = Children::new(ticket, requests);
                for (slot, (step, observed_at)) in steps.iter().enumerate() {
                    let position = children.requests[slot].position;
                    if step
                        .as_ref()
                        .is_some_and(|s| !state.work.admits_step(position, s))
                        || (step.is_none() && observed_at.is_some())
                    {
                        return Err("invalid checkpoint child step".into());
                    }
                    if let Some(step) = step {
                        children.record(slot, step.clone(), *observed_at);
                        if let Some(id) = &children.activations[slot].registration
                            && checkpoint.receipt(id).is_some()
                        {
                            return Err("checkpoint wait was already consumed".into());
                        }
                    }
                }
                state.work.join_children(&children.results)?;
                state.batch = Some(children);
                Ok(())
            }
        }
    }
}

impl Checkpoint {
    pub(super) fn report(&self) -> Json {
        json!({"covered": self.covered, "receipts": self.receipts.len(), "interval": INTERVAL})
    }

    // Bind even the fields the tail can overwrite. The outer artifact hash
    // alone only checks the file as a whole. Neither hash authenticates a writer.
    fn seal(&self, history: &History) -> Result<String, String> {
        digest((
            COMPACTED,
            &history.revision,
            &history.pins,
            self.covered,
            &self.instances,
            &self.changes,
            &self.receipts,
        ))
    }

    fn receipt(&self, registration: &str) -> Option<&str> {
        self.receipts
            .binary_search_by(|(id, _)| id.as_str().cmp(registration))
            .ok()
            .map(|i| self.receipts[i].1.as_str())
    }
}

impl History {
    pub(super) fn expected_format(&self) -> &'static str {
        if self.checkpoint.is_some() {
            COMPACTED
        } else {
            FORMAT
        }
    }

    pub(super) fn checkpoint_due(&self) -> bool {
        self.checkpoint.is_some() && self.events.len() >= INTERVAL
    }

    // Called only after complete recovery. Nothing is published until this
    // candidate and any newly accepted delivery replace the old file together.
    pub(super) fn compact(
        &mut self,
        live: &Live,
        states: &BTreeMap<String, Instance<'_>>,
    ) -> Result<(), String> {
        let mut cp = self.checkpoint.take().unwrap_or_else(|| Checkpoint {
            covered: 0,
            instances: vec![],
            changes: vec![],
            receipts: vec![],
            digest: String::new(),
        });
        cp.covered = cp
            .covered
            .checked_add(self.events.len() as u64)
            .ok_or("journal count overflow")?;
        for event in self.events.drain(..) {
            match event {
                Event::Registered(saved) => cp.instances.push((saved, Cursor::Initial)),
                Event::Resolved {
                    instance,
                    ticket,
                    position: Some(i),
                    resume: Some((id, observation)),
                    ..
                } => {
                    cp.receipts
                        .push((id, receipt_digest(&instance, &ticket, i, &observation)?));
                }
                _ => {}
            }
        }
        cp.receipts.sort_unstable_by(|a, b| a.0.cmp(&b.0));
        for (saved, progress) in &mut cp.instances {
            *progress = Cursor::capture(
                states
                    .get(&saved.instance)
                    .ok_or("missing checkpoint instance")?,
            );
        }
        // The local workflow interpreter can update only existing keys. The
        // application revision pins all other rows to their original seeds.
        cp.changes.clear();
        for (root, store) in live.stores.iter().enumerate() {
            let plan = live.app.root(root);
            let index = store.0.read().map_err(|_| UNAVAILABLE)?;
            for (key, entry) in &index.rows {
                let row = entry.read().map_err(|_| UNAVAILABLE)?;
                if plan.seeds.get(key) != Some(&*row) {
                    let Json::Object(state) = json!(plan.state.object(&row)) else {
                        return Err("invalid checkpoint row".into());
                    };
                    cp.changes.push(Change {
                        root,
                        key: key.clone(),
                        state,
                    });
                }
            }
        }
        cp.digest = cp.seal(self)?;
        self.checkpoint = Some(cp);
        self.format = COMPACTED.into();
        Ok(())
    }

    pub(super) fn restore_checkpoint<'a>(
        &self,
        live: &'a Live,
        owner: &str,
        delivery: &mut Option<Delivery>,
    ) -> Result<BTreeMap<String, Instance<'a>>, String> {
        let mut states = BTreeMap::new();
        let Some(cp) = &self.checkpoint else {
            return Ok(states);
        };
        if cp.instances.is_empty()
            || cp.covered < (cp.instances.len() + cp.receipts.len()) as u64
            || self.events.len() >= INTERVAL
            || cp.receipts.windows(2).any(|w| w[0].0 >= w[1].0)
            || cp
                .changes
                .windows(2)
                .any(|w| (w[0].root, &w[0].key) >= (w[1].root, &w[1].key))
            || cp.digest != cp.seal(self)?
        {
            return Err("invalid journal checkpoint".into());
        }
        for change in &cp.changes {
            let store = live
                .stores
                .get(change.root)
                .ok_or("invalid checkpoint root")?;
            let entry = store.lookup(&change.key)?.ok_or("invalid checkpoint key")?;
            let plan = live.app.root(change.root);
            let row = plan.checkpoint_row(&change.key, change.state.clone())?;
            *entry.write().map_err(|_| UNAVAILABLE)? = row;
        }
        for (saved, progress) in &cp.instances {
            let mut state = live.reopen(saved)?;
            progress.restore(&mut state, cp)?;
            if states.insert(saved.instance.clone(), state).is_some() {
                return Err("duplicate checkpoint instance".into());
            }
        }
        if let Some(Delivery::Resume {
            ticket,
            position,
            registration,
            observation,
        }) = delivery
            && let Some(receipt) = cp.receipt(registration)
        {
            if receipt != receipt_digest(owner, ticket, *position, observation)? {
                return Err("conflicting child observation".into());
            }
            *delivery = None;
        }
        Ok(states)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn v2_receipt_pins_the_full_delivery_without_its_registration_key() {
        let ticket = Ticket {
            capture: "c".repeat(64),
            batch: 1,
        };
        let observation = serde_json::from_str(
            r#"{"delivered":{"contract":{"id":"scan","revision":2},"at":20}}"#,
        )
        .unwrap();
        assert_eq!(
            receipt_digest("owner", &ticket, 2, &observation).unwrap(),
            "b1ad72c65ba3e4a0392cd397822a9a4232f8f0f6dba57b770b855400adc7a550"
        );
    }
}
