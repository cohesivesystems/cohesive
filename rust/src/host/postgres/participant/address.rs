//! Project return addresses from the durable wait itself. The same active
//! relation drives discovery and delivery, with locks only on delivery.
use super::*;
use crate::plan::{
    application::MatchPlan,
    conversation::{ReplyRoute, WaitLookup},
    journal::Wait,
};
use futures_util::TryStreamExt;

/// Opaque, revision-pinned return address. Attach to the outgoing request
/// and echo as inReplyTo on the reply. The adapter still authenticates both
/// parties. A fresh registration is required for each subsequent wait.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize)]
#[serde(transparent)]
pub struct WorkflowReplyAddress(ReplyRoute);

impl WorkflowReplyAddress {
    /// Exchange identifier and revision of the expected response.
    pub fn contract(&self) -> (&str, u64) {
        self.0.message.effect_contract()
    }
}

macro_rules! active {
    ($predicate:literal) => {
        concat!(
            "SELECT i.instance,i.workflow,q.effect,q.event,q.enabled IS NOT NULL
    FROM cohesive.invocations i JOIN cohesive.effect_outbox q ON q.instance=i.instance
    CROSS JOIN cohesive.effect_binding
    WHERE model=$1 AND q.ordinal=0 AND NOT q.done AND i.outcome IS NULL
      AND NOT i.failed AND i.cancel_state='none'
      AND q.history_index=jsonb_array_length(i.history)
      AND (q.enabled IS NOT NULL OR q.event ? 'awaitMatch') AND ",
            $predicate
        )
    };
}

type Active = (String, String, String, Json, bool);

// Match only available one-way contracts, never inbound request arms.
// Branch guards and deadlines belong to the existing delivery arbiter.
fn contracts(event: Json, notice: bool) -> Result<Vec<Target>> {
    if notice {
        let wait: Wait<i64> = serde_json::from_value(event).map_err(|e| e.to_string())?;
        return Ok(match wait {
            Wait::Signal { contract, .. } => vec![contract],
            _ => vec![],
        });
    }
    let mut event = event;
    let plan: MatchPlan =
        serde_json::from_value(event["awaitMatch"].take()).map_err(|e| e.to_string())?;
    Ok(plan
        .destinations()
        .filter(|(_, _, _, request)| !request)
        .map(|(_, id, _, _)| id.clone())
        .collect())
}

impl PostgresApplication {
    /// Project every declared return address on the current occurrence.
    /// Re-reading the same wait yields the same addresses, including after
    /// restart. No second directory or independently committed subscription.
    /// # Errors
    /// Rejects missing participant bindings, malformed waits and storage errors.
    pub async fn workflow_reply_addresses(
        &self,
        instance: &str,
    ) -> Result<Vec<WorkflowReplyAddress>> {
        let receiver = self
            .deployment
            .as_ref()
            .and_then(|d| d.participant.as_deref())
            .ok_or("participant.unbound")?;
        let sql = active!(
            "i.instance=$2 AND EXISTS (
            SELECT 1 FROM cohesive.deployment WHERE pin->'participant'=$3)"
        );
        let row = sqlx::query_as::<_, Active>(sql)
            .bind(&self.app.revision)
            .bind(instance)
            .bind(&receiver.pin)
            .fetch_optional(&self.pool)
            .await
            .map_err(database)?;
        let Some((_, method, registration, event, notice)) = row else {
            return Ok(vec![]);
        };
        let op = self.workflow_slot(&method)?;
        let offered = contracts(event, notice)?;
        Ok(receiver
            .reactions
            .iter()
            .filter_map(|handler| handler.reply_contract(op))
            .filter(|contract| offered.contains(contract))
            .map(|message| {
                WorkflowReplyAddress(ReplyRoute {
                    protocol: receiver.runtime.program.target.clone(),
                    message: message.clone(),
                    registration: registration.clone(),
                })
            })
            .collect())
    }

    // One statement snapshot over current registrations. Lock the matched
    // rows through mailbox settlement. Count wait occurrences, not clauses.
    pub(super) async fn resolve_wait(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        operation: usize,
        lookup: WaitLookup,
        contract: &Target,
    ) -> Result<(String, String, bool)> {
        let sql = match &lookup {
            WaitLookup::Registration { .. } => {
                active!("q.effect=$2 AND ($3::text IS NULL OR i.instance=$3) FOR UPDATE OF i,q")
            }
            WaitLookup::Domain(_) => active!("i.input @> $2::jsonb FOR UPDATE OF i,q"),
        };
        let query = sqlx::query_as::<_, Active>(sql).bind(&self.app.revision);
        let exact = matches!(lookup, WaitLookup::Registration { .. });
        let mut rows = match lookup {
            WaitLookup::Registration {
                instance,
                registration,
            } => query.bind(registration).bind(instance),
            WaitLookup::Domain(key) => query.bind(key),
        }
        .fetch(&mut **tx);
        let mut found = None;
        while let Some((instance, method, registration, event, notice)) =
            rows.try_next().await.map_err(database)?
        {
            if self.workflow_slot(&method)? != operation {
                if exact {
                    return Err("participant.wrongWorkflow".into());
                }
                continue;
            }
            if !contracts(event, notice)?.contains(contract) {
                continue;
            }
            if found.is_some() {
                return Err("participant.ambiguousWait".into());
            }
            found = Some((instance, registration, notice));
        }
        found.ok_or_else(|| "participant.inactiveWait".into())
    }
}
