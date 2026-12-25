//! The ordinal-zero row is both a bounded inbox and a durable decision.
//! Taking its lock closes the activation snapshot to concurrent arrivals.
use super::*;
use crate::host::execution::{self, Computation};
use crate::plan::application::{BoundScope, MatchPlan, OutboundMessage, ScopeJournal, Snapshot};
use sqlx::types::Json as Payload;

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) enum Registration {
    AwaitMatch(MatchPlan),
    EventScope(BoundScope),
}

fn restored<T: serde::de::DeserializeOwned + Default>(prior: Option<Json>) -> Result<T> {
    prior
        .map(serde_json::from_value)
        .transpose()
        .map(Option::unwrap_or_default)
        .map_err(|e| e.to_string())
}

/// One declared message port on a currently open registration. Guards
/// and arbitration are evaluated at the receiver under its publication lock.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize)]
pub struct WorkflowDestination {
    /// Exact open wait address.
    pub registration: String,
    /// Stable clause identity.
    pub clause: String,
    /// Nominal input contract.
    pub contract: String,
    /// Exact contract revision.
    pub revision: u64,
    /// Ordered record layout accepted by this port.
    pub payload: Json,
    /// Whether winning creates a reply obligation.
    pub requires_reply: bool,
}

impl PostgresApplication {
    /// Inspect the typed channel destinations of a waiting workflow.
    /// # Errors
    /// Returns a storage error for invalid or unreadable registrations.
    pub async fn workflow_destinations(&self, instance: &str) -> Result<Vec<WorkflowDestination>> {
        let row = sqlx::query_as::<_, (String, Payload<Registration>,Option<Json>)>(
            "SELECT effect,event,resolution FROM cohesive.effect_outbox q
             JOIN cohesive.invocations i ON i.instance=q.instance CROSS JOIN cohesive.effect_binding
             WHERE model=$1 AND q.instance=$2 AND ordinal=0 AND NOT done AND (event ? 'awaitMatch' OR event ? 'eventScope')
             AND i.cancel_state='none' AND i.outcome IS NULL AND NOT i.failed",
        )
        .bind(&self.app.revision)
        .bind(instance)
        .fetch_optional(&self.pool)
        .await
        .map_err(database)?;
        let Some((registration, Payload(wait), prior)) = row else {
            return Ok(vec![]);
        };
        let ports = match &wait {
            Registration::AwaitMatch(plan) => vec![(registration, plan)],
            Registration::EventScope(scope) => scope
                .registrations(&restored(prior)?)?
                .into_iter()
                .map(|(label, plan)| (format!("{registration}:{label}"), plan))
                .collect(),
        };
        Ok(ports
            .into_iter()
            .flat_map(|(registration, plan)| {
                plan.destinations()
                    .map(move |(clause, target, shape, requires_reply)| {
                        let (contract, revision) = target.effect_contract();
                        WorkflowDestination {
                            registration: registration.clone(),
                            clause: clause.into(),
                            contract: contract.into(),
                            revision,
                            payload: json!(shape),
                            requires_reply,
                        }
                    })
            })
            .collect())
    }

    pub(super) async fn register_match(
        &self,
        instance: &str,
        step: usize,
        prefix: usize,
        registration: Registration,
    ) -> TaskResult<()> {
        let (due, latest) = match &registration {
            Registration::AwaitMatch(plan) => (
                plan.due().ok_or("missing await deadline".to_owned())?,
                plan.latest_due().unwrap_or(0),
            ),
            Registration::EventScope(scope) => (
                scope
                    .due(&ScopeJournal::default())?
                    .ok_or("empty scope".to_owned())?,
                scope.latest().unwrap_or(0),
            ),
        };
        // A captured result can supply a deadline unknown at admission. Check
        // the latest timer once on registration, never against a replay clock.
        let insert = "WITH window_check AS (
            SELECT $6::bigint <= floor(extract(epoch FROM clock_timestamp())*1000)::bigint + 86400000 AS valid
            ), registered AS (INSERT INTO cohesive.effect_outbox
            (instance,step,ordinal,event,history_index,due_ms,ready_at)
            SELECT instance,$2,0,$3,$4,$5,NULL FROM cohesive.invocations
            WHERE instance=$1 AND outcome IS NULL AND NOT failed AND cancel_state='none'
            AND (SELECT valid FROM window_check)
            AND jsonb_array_length(history)=$4::bigint ON CONFLICT DO NOTHING RETURNING effect)
            SELECT valid, EXISTS(SELECT FROM registered) FROM window_check";
        let (valid, inserted) = sqlx::query_as::<_, (bool, bool)>(insert)
            .bind(instance)
            .bind(step as i64)
            .bind(Payload(registration))
            .bind(prefix as i64)
            .bind(due)
            .bind(latest)
            .fetch_one(&self.pool)
            .await
            .map_err(database)?;
        if !valid {
            return Err(TaskError::Terminal(
                "await deadline exceeds 24 hours".into(),
            ));
        }
        if !inserted {
            return Err(TaskError::Deferred("concurrent match registration".into()));
        }
        Ok(())
    }

    /// Return the opaque address of the current typed wait.
    /// # Errors
    /// Returns a storage error if the registration cannot be read.
    pub async fn await_registration(&self, instance: &str) -> Result<Option<String>> {
        sqlx::query_scalar(
            "SELECT effect FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND instance=$2 AND ordinal=0 AND NOT done AND event ? 'awaitMatch'",
        )
        .bind(&self.app.revision)
        .bind(instance)
        .fetch_optional(&self.pool)
        .await
        .map_err(database)
    }

    /// Buffer one eligible emission. Exact retries return buffered, consumed or superseded.
    /// # Errors
    /// Rejects stale addresses, malformed, late, conflicting or excess deliveries and storage errors.
    pub async fn deliver_interaction(
        &self,
        instance: &str,
        registration: &str,
        contract: (&str, u64),
        emission: &str,
        payload: Json,
    ) -> Result<&'static str> {
        if !opaque(emission) || emission.len() > 256 {
            return Err("invalid emission ID".into());
        }
        let delivery = Delivery {
            app: self,
            instance: Some(instance),
            registration,
            contract,
            emission,
            payload: &payload,
            message: None,
        };
        execution::execute(&self.pool, &delivery)
            .await?
            .1
            .ok_or_else(|| "interaction rejected by registration".into())
    }

    // Register every member of a settlement group in the owner's transaction.
    pub(super) async fn publish_member(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        instance: &str,
        request: &OutboundMessage,
        ms: u64,
    ) -> Result<()> {
        Publish {
            app: self,
            instance,
            step: 0,
            prefix: 0,
            publication: Publication::Exchange(request, ms, None),
        }
        .compute(&mut (), tx)
        .await?
        .ok_or("group request rejected".into())
    }

    pub(super) async fn publish_step(
        &self,
        instance: &str,
        step: usize,
        prefix: usize,
        publication: Publication<'_>,
    ) -> TaskResult<()> {
        let turn = Publish {
            app: self,
            instance,
            step,
            prefix,
            publication,
        };
        execution::execute(&self.pool, &turn)
            .await?
            .1
            .ok_or_else(|| {
                TaskError::Terminal(
                    match turn.publication {
                        Publication::Protocol(..) => "participant.staleTurn",
                        _ => "message destination rejected delivery",
                    }
                    .into(),
                )
            })
    }

    /// Read a durable response by the exact registration and request emission.
    /// A pending, superseded or unknown request has no response.
    /// # Errors
    /// Reports storage failures while looking up the immutable envelope.
    pub async fn request_reply(
        &self,
        instance: &str,
        registration: &str,
        emission: &str,
    ) -> Result<Option<Json>> {
        sqlx::query_scalar("SELECT resolution || jsonb_build_object('emissionId',effect)
            FROM cohesive.effect_outbox CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND instance=$2 AND ordinal=0 AND done AND event=to_jsonb('inboundReply'::text)
            AND resolution->>'registration'=$3 AND resolution->>'requestEmission'=$4")
            .bind(&self.app.revision).bind(instance).bind(registration).bind(emission)
            .fetch_optional(&self.pool).await.map_err(database)
    }

    pub(super) async fn wake_matches(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        now: i64,
    ) -> Result<()> {
        // Only eligible emissions are buffered. Empty registrations sleep until
        // their first deadline. Read the activation clock after acquiring locks.
        let select = "SELECT effect,event,resolution FROM cohesive.effect_outbox q
            JOIN cohesive.invocations i ON i.instance=q.instance
            WHERE i.cancel_state='none' AND NOT i.failed AND i.outcome IS NULL
            AND NOT done AND ordinal=0 AND due_ms IS NOT NULL
            AND ((event ? 'awaitMatch' AND (due_ms<=$1 OR resolution IS NOT NULL))
              OR (event ? 'eventScope' AND due_ms<=$1))
            ORDER BY due_ms,effect LIMIT 64 FOR UPDATE SKIP LOCKED";
        let rows = sqlx::query_as::<_, (String, Payload<Registration>, Option<Json>)>(select)
            .bind(now)
            .fetch_all(&mut **tx)
            .await
            .map_err(database)?;
        if rows.is_empty() {
            return Ok(());
        }
        let at = waits::now_ms(tx).await?;
        for (effect, Payload(wait), prior) in rows {
            let (resolution, due) = match wait {
                Registration::AwaitMatch(plan) => {
                    let mut snapshot = restored(prior)?;
                    plan.settle(&mut snapshot, at)?;
                    (json!(snapshot), None)
                }
                Registration::EventScope(scope) => {
                    let mut journal = restored(prior)?;
                    let due = scope.advance(&mut journal, at)?;
                    (json!(journal), due)
                }
            };
            sqlx::query(
                "UPDATE cohesive.effect_outbox SET done=($3::bigint IS NULL),resolution=$2,due_ms=coalesce($3,due_ms) WHERE effect=$1",
            )
            .bind(effect)
            .bind(resolution)
            .bind(due)
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        }
        Ok(())
    }
}

// The registration is the address. External delivery additionally pins the
// instance. Internal senders carry the exact admitted layout and response family.
pub(super) struct Delivery<'a> {
    app: &'a PostgresApplication,
    instance: Option<&'a str>,
    registration: &'a str,
    contract: (&'a str, u64),
    emission: &'a str,
    payload: &'a Json,
    message: Option<&'a OutboundMessage>,
}
impl<'a> Delivery<'a> {
    pub(super) fn local(
        app: &'a PostgresApplication,
        instance: Option<&'a str>,
        s: &'a OutboundMessage,
        emission: &'a str,
    ) -> Self {
        Self {
            app,
            instance,
            registration: &s.registration,
            contract: s.contract.effect_contract(),
            emission,
            payload: &s.payload,
            message: Some(s),
        }
    }
}

impl Computation<PgPool> for Delivery<'_> {
    type Output = &'static str;
    async fn compute(
        &self,
        _: &mut (),
        tx: &mut Transaction<'static, Postgres>,
    ) -> Result<Option<Self::Output>> {
        let (effect, label) = self
            .registration
            .split_once(':')
            .map_or((self.registration, None), |(e, l)| (e, Some(l)));
        let select = "SELECT event,resolution,done FROM cohesive.effect_outbox q
            JOIN cohesive.invocations i ON i.instance=q.instance CROSS JOIN cohesive.effect_binding
            WHERE model=$1 AND ($2::text IS NULL OR q.instance=$2) AND effect=$3
            AND ordinal=0 AND (event ? 'awaitMatch' OR event ? 'eventScope')
            AND (done OR (i.cancel_state='none' AND NOT i.failed AND i.outcome IS NULL))
            FOR UPDATE OF q,i";
        let row: Option<(Payload<Registration>, Option<Json>, bool)> = sqlx::query_as(select)
            .bind(&self.app.app.revision)
            .bind(self.instance)
            .bind(effect)
            .fetch_optional(&mut **tx)
            .await
            .map_err(database)?;
        let Some((Payload(wait), prior, done)) = row else {
            return Ok(None);
        };
        let plan = match (wait, label) {
            (Registration::AwaitMatch(plan), None) => plan,
            (Registration::EventScope(scope), Some(label)) => {
                let mut journal: ScopeJournal = restored(prior)?;
                if self
                    .message
                    .is_some_and(|m| done || !scope.accepts_message(label, m))
                    || (done && scope.replay(&journal, None).is_err())
                {
                    return Ok(None);
                }
                let now = waits::now_ms(tx).await?;
                let Ok(status) = scope.deliver(
                    &mut journal,
                    label,
                    now,
                    self.contract,
                    self.emission,
                    self.payload.clone(),
                ) else {
                    return Ok(None);
                };
                if !done && status == "buffered" {
                    sqlx::query(
                        "UPDATE cohesive.effect_outbox SET resolution=$2,due_ms=0 WHERE effect=$1",
                    )
                    .bind(effect)
                    .bind(Payload(journal))
                    .execute(&mut **tx)
                    .await
                    .map_err(database)?;
                }
                return Ok(Some(status));
            }
            _ => return Ok(None),
        };
        if self
            .message
            .is_some_and(|s| done || !plan.accepts_message(s))
        {
            return Ok(None);
        }
        let mut snapshot: Snapshot = restored(prior)?;
        if done != snapshot.settled() {
            return Ok(None);
        }
        let now = waits::now_ms(tx).await?;
        let Ok(status) = plan.deliver(
            &mut snapshot,
            now,
            self.contract,
            self.emission,
            self.payload.clone(),
        ) else {
            return Ok(None);
        };
        if !done {
            sqlx::query("UPDATE cohesive.effect_outbox SET resolution=$2 WHERE effect=$1")
                .bind(self.registration)
                .bind(Payload(snapshot))
                .execute(&mut **tx)
                .await
                .map_err(database)?;
        }
        Ok(Some(status))
    }
}

pub(super) enum Publication<'a> {
    Protocol(&'a crate::plan::application::ProtocolSend, Option<u64>),
    Exchange(&'a OutboundMessage, u64, Option<&'a str>),
    Repeat(&'a Json),
    Reply(&'a Json),
    Signal(&'a OutboundMessage),
}
struct Publish<'a> {
    app: &'a PostgresApplication,
    instance: &'a str,
    step: usize,
    prefix: usize,
    publication: Publication<'a>,
}
impl Computation<PgPool> for Publish<'_> {
    type Output = ();
    async fn compute(
        &self,
        state: &mut (),
        tx: &mut Transaction<'static, Postgres>,
    ) -> Result<Option<()>> {
        let (event, value, due) = match self.publication {
            Publication::Protocol(send, _) => {
                self.app.lock_participant(tx).await?;
                (
                    json!("sendExchange"),
                    Some(json!([send.contract, send.payload])),
                    None,
                )
            }
            Publication::Exchange(request, ms, _) => {
                let issued = waits::now_ms(tx).await?;
                (
                    json!({"exchange":request,"issued":issued,"withinMs":ms}),
                    None,
                    Some(issued + ms as i64),
                )
            }
            Publication::Repeat(value) => {
                (json!("repeatAcrossActivation"), Some(value.clone()), None)
            }
            Publication::Reply(value) => (json!("inboundReply"), Some(value.clone()), None),
            Publication::Signal(signal) => (json!("sendSignal"), Some(json!(signal)), None),
        };
        // Insert the sender receipt under its unique journal position before
        // delivery. A rejected destination returns None and the driver drops
        // the transaction. No nested transaction or external acknowledgement.
        let reconcile = match self.publication {
            Publication::Exchange(_, _, target) => target,
            _ => None,
        };
        let insert = "INSERT INTO cohesive.effect_outbox
            (instance,step,ordinal,event,history_index,resolution,done,ready_at,due_ms)
            SELECT instance,$2,0,$5,$3,$4,$6::bigint IS NULL,NULL,$6
            FROM cohesive.invocations WHERE instance=$1 AND outcome IS NULL AND NOT failed
            AND ((cancel_state='none' AND $7::text IS NULL) OR (cancel_state='requested' AND cancellation->>'reconcile'=$7)) AND jsonb_array_length(history)=$3::bigint FOR UPDATE
            ON CONFLICT DO NOTHING RETURNING effect";
        let emission: String = sqlx::query_scalar(insert)
            .bind(self.instance)
            .bind(self.step as i64)
            .bind(self.prefix as i64)
            .bind(value)
            .bind(event)
            .bind(due)
            .bind(reconcile)
            .fetch_optional(&mut **tx)
            .await
            .map_err(database)?
            .ok_or("concurrent workflow publication")?;
        if let Publication::Protocol(send, last_response) = self.publication {
            return self
                .app
                .stage_exchange(tx, self.instance, send, &emission, last_response)
                .await;
        }
        if let Publication::Reply(value) = self.publication {
            let id = value["requestEmission"]
                .as_str()
                .ok_or("missing request identity")?;
            let registration = value["registration"]
                .as_str()
                .ok_or("missing reply address")?;
            let answer = json!({
                "contract": value["contract"],
                "outcome": value["outcome"],
                "payload": value["payload"]
            });
            self.app
                .resolve_request(tx, None, id, registration, answer)
                .await?;
        }
        if let Publication::Signal(s) | Publication::Exchange(s, _, _) = self.publication {
            if matches!(self.publication, Publication::Exchange(..)) && s.registration.is_empty() {
                return Ok(Some(()));
            }
            let delivery = Delivery::local(self.app, None, s, &emission);
            if delivery.compute(state, tx).await?.is_none() {
                return Ok(None);
            }
        }
        Ok(Some(()))
    }
}
