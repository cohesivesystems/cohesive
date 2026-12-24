//! Cancellation and the corrected projection share the same checksummed
//! PostgreSQL value. Keep reading the original journal until the first cancel.
use super::*;

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Receipt {
    pub(super) capture: String,
    positions: Vec<usize>,
    outcome: Disposition,
}

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
enum Disposition {
    Cancelled,
    Reconcile { position: usize, reason: String },
}

pub(super) type Receipts = BTreeMap<String, Receipt>;

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct CancelledHistory {
    history: History,
    cancellations: Receipts,
}

pub(super) fn decode(raw: Option<String>) -> Result<(Option<History>, Receipts), String> {
    let Some(raw) = raw else {
        return Ok((None, Receipts::new()));
    };
    let bytes = raw.as_bytes();
    if let Ok(history) = restore::<History>(bytes) {
        return Ok((Some(history), Receipts::new()));
    }
    let saved: CancelledHistory = restore(bytes)?;
    if saved.cancellations.is_empty() {
        return Err("missing cancellation receipts".into());
    }
    Ok((Some(saved.history), saved.cancellations))
}

pub(super) fn encode(history: History, cancellations: Receipts) -> Result<String, String> {
    if cancellations.is_empty() {
        return seal(&history);
    }
    seal(&CancelledHistory {
        history,
        cancellations,
    })
}

pub(super) fn terminal(status: &mut ParentStatus) {
    status.next = None;
    status.children = None;
    status.waiting = None;
    status.positions = None;
}

impl Live {
    pub(super) async fn cancel(
        &self,
        parent: &str,
        capture: &str,
        mut history: History,
    ) -> Result<(ParentStatus, History, Receipt), String> {
        let states = self.restore(&history, parent, &mut None).await?;
        let state = states.get(parent).ok_or("unknown instance")?;
        if state.capture != capture {
            return Err("stale cancellation capture".into());
        }
        let active = state
            .batch
            .as_ref()
            .filter(|_| state.active())
            .map(|b| b.results.as_slice());
        let positions = state.work.corrections(active)?;
        let status = state.status(parent, &self.app.revision)?;
        let mut outcome = Disposition::Cancelled;
        for &position in &positions {
            let (reason, failed) = state
                .work
                .correct(position, &self.app, |op, key, cmd| {
                    self.apply(op, key, cmd)
                        .map_err(|(_, reply)| reply.to_string())
                })
                .await?;
            if failed {
                // Discard the entire private projection on a domain refusal.
                // The original history plus the refusal stops all further work.
                outcome = Disposition::Reconcile { position, reason };
                break;
            }
        }
        if matches!(outcome, Disposition::Cancelled) {
            history.projection = self.projection_digest()?;
            history.compact(self, &states)?;
        }
        Ok((
            status,
            history,
            Receipt {
                capture: capture.to_owned(),
                positions,
                outcome,
            },
        ))
    }
}
