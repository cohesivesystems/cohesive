//! The application owns this participant's local commit. Transport finishes
//! before the transaction begins. Workflow execution resumes after commit.
use super::{Application, Binding, Json, PostgresApplication, Result, database, infra, json};
use crate::{
    ProtocolRuntime,
    host::{
        execution::{self, Computation},
        publication::postgres as journal,
    },
    plan::{
        Target,
        conversation::{self, Reaction, ReactionWork, SyncReply},
        package_raw,
    },
};
use serde_json::value::RawValue;
use sqlx::{Postgres, Transaction};
use std::sync::Arc;

pub(super) struct Receiver {
    runtime: ProtocolRuntime,
    role: String,
    reactions: Vec<Reaction>,
    #[cfg(unix)]
    turns: bool,
    pub(super) pin: Json,
}

impl Receiver {
    pub(super) fn link(
        app: &Application,
        owner: &Json,
        binding: &Binding,
        plan: infra::ParticipantPlan<&RawValue>,
    ) -> Result<Arc<Self>> {
        if binding.primary.durability != infra::Durability::Synchronous
            || !app.receipts.as_ref().is_some_and(|r| r.durable)
        {
            return Err("participant.requiresReceipts".into());
        }
        let runtime = ProtocolRuntime::load(package_raw(plan.protocol)?.as_bytes())?;
        let owner: Target = conversation::exact(owner)?;
        let role = runtime.program.receiver(&plan.role, &owner)?;
        runtime.postgres_role(&role, &binding.primary.connection)?;
        let reactions = runtime
            .program
            .reactions(app, &plan.role, &plan.reactions)?;
        if reactions.iter().any(Reaction::needs_journal)
            && (!binding.uses_journal() || binding.uses_receipt_journal())
        {
            return Err("participant.requiresJournal".into());
        }
        let pin =
            json!({"protocol":runtime.program.pin,"role":plan.role,"reactions":plan.reactions});
        Ok(Arc::new(Self {
            runtime,
            role,
            reactions,
            #[cfg(unix)]
            turns: app.ops.iter().any(|op| {
                matches!(&op.action, super::Action::Workflow(w)
                    if w.exchanges().any(|(_, _, reply)| reply.is_some()))
            }),
            pin,
        }))
    }

    pub(super) fn workflow(&self, method: &str) -> Option<usize> {
        self.reactions
            .iter()
            .find(|r| r.method == method)
            .and_then(Reaction::start)
    }
}

struct Confirmation<'a> {
    app: &'a PostgresApplication,
    receiver: &'a Receiver,
    id: &'a str,
    reply: SyncReply,
}

impl Computation<sqlx::PgPool> for Confirmation<'_> {
    type Output = Json;
    async fn compute(
        &self,
        _: &mut (),
        tx: &mut Transaction<'static, Postgres>,
    ) -> Result<Option<Json>> {
        let app = self.app;
        let receiver = self.receiver;
        let runtime = &receiver.runtime;
        let role = &receiver.role;
        let key = runtime.mailbox_key(self.id, role)?;
        // Serialize admission before mailbox and subject locks. This also
        // fences an absent first mailbox and protects the installed binding.
        app.lock_participant(tx).await?;
        let current = journal::read(tx, &key, true).await?;
        let prior = current.as_ref().map(|r| r.digest.clone());
        let (mut mailbox, changed) =
            runtime.prepare_confirmation(role, self.id, current, self.reply.clone())?;
        if changed {
            let receipts = mailbox
                .settlements
                .as_mut()
                .ok_or("participant.wrongOwner")?;
            let latest = mailbox.latest.as_ref().ok_or("participant.missingReply")?;
            let messages = &latest.view.messages;
            #[cfg(unix)]
            let turn = if receiver.turns {
                app.confirm_turn(tx, &key, latest).await?
            } else {
                None
            };
            // Order by accepted occurrence, then declaration. Never deliver
            // an outgoing echo. Empty result groups still advance the prefix.
            for observation in &messages[receipts.len()..] {
                let mut outcomes = Vec::new();
                #[cfg(unix)]
                if let Some((position, receipt)) = &turn
                    && observation.ticket.position == *position
                {
                    outcomes.push(receipt.clone());
                }
                for handler in &receiver.reactions {
                    let Some(work) = handler.prepare(&app.app, role, observation)? else {
                        continue;
                    };
                    // The pin fixes protocol, role and the exact operation at
                    // this slot. The retained view preserves the full input.
                    let intent = json!([
                        "participant",
                        key,
                        observation.ticket.position,
                        handler.method
                    ])
                    .to_string();
                    outcomes.push(match work {
                        ReactionWork::Invoke(sink, work) => {
                            app.settle(tx, sink.operation, &handler.method, &intent, work)
                                .await?
                        }
                        #[cfg(unix)]
                        ReactionWork::Resume {
                            operation,
                            lookup,
                            message,
                            fields,
                        } => {
                            let (instance, registration, notice) = app
                                .resolve_wait(tx, operation, lookup, &message.flow)
                                .await?;
                            let signal = crate::plan::application::Signal {
                                registration,
                                contract: message.flow.clone(),
                                shape: fields.clone(),
                                payload: message.payload.clone(),
                            };
                            app.resume_participant(tx, notice, &instance, &signal, &intent)
                                .await?
                        }
                    });
                }
                receipts.push(outcomes);
            }
            journal::save(tx, &key, prior, runtime.confirmed_record(&mailbox)?).await?;
        }
        Ok(Some(json!(mailbox)))
    }
}

impl PostgresApplication {
    // Both inbox and workflow publication take the deployment fence
    // before locking either the invocation or its mailbox.
    pub(super) async fn lock_participant(
        &self,
        tx: &mut Transaction<'static, Postgres>,
    ) -> Result<()> {
        sqlx::query_scalar::<_, Json>("SELECT pin FROM cohesive.deployment FOR UPDATE")
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
        self.inspect_transaction(tx).await?.verify()
    }

    #[cfg(unix)]
    pub(super) async fn stage_exchange(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        instance: &str,
        publication: &crate::plan::application::Publication,
        emission: &str,
        last_response: Option<u64>,
    ) -> Result<Option<()>> {
        use crate::plan::application::Publication;
        let (contract, payload, expected) = match publication {
            Publication::Turn(sent, payload, expected) => (sent, payload, Some(expected)),
            Publication::Exchange(sent, payload) => (sent, payload, None),
            _ => return Err("participant.invalidTurn".into()),
        };
        let receiver = self.receiver()?;
        let runtime = &receiver.runtime;
        let role = &receiver.role;
        let (method, request): (String, String) = sqlx::query_as(
            "SELECT workflow,request_id FROM cohesive.invocations WHERE instance=$1",
        )
        .bind(instance)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)?;
        let (origin, key, position, source): (String, String, u64, String) =
            serde_json::from_str(&request).map_err(|_| "participant.invalidOrigin")?;
        if origin != "participant" || method != source || receiver.workflow(&method).is_none() {
            return Err("participant.invalidOrigin".into());
        }
        let current = journal::read(tx, &key, true)
            .await?
            .ok_or("participant.missingMailbox")?;
        let digest = current.digest.clone();
        let (id, mut mailbox) = runtime.admitting_mailbox(role, &key, current)?;
        let Some(mut intent) = mailbox.workflow_reply(
            last_response.unwrap_or(position),
            instance,
            contract,
            payload,
            emission,
        )?
        else {
            // The next turn is gone. Roll back the step and let the worker
            // record a definitive failure instead of retrying it forever.
            return Ok(None);
        };
        if let Some(response) = expected {
            intent.expect_reply(response)?;
            // The sender row is never visible as complete before its wait
            // opens. No worker lease or wall clock can settle this row.
            let updated = sqlx::query(
                "UPDATE cohesive.effect_outbox SET event=$2,done=false,resolution=NULL
                WHERE effect=$1 AND ordinal=0 AND done AND instance=$3",
            )
            .bind(emission)
            .bind(json!({"protocolTurn":intent,"mailbox":key}))
            .bind(instance)
            .execute(&mut **tx)
            .await
            .map_err(database)?;
            if updated.rows_affected() != 1 {
                return Err("participant.missingTurn".into());
            }
        }
        runtime.program.stage(&id, role, &mut mailbox, intent)?;
        journal::save(tx, &key, Some(digest), runtime.confirmed_record(&mailbox)?).await?;
        Ok(Some(()))
    }

    // Only the exact authenticated reply can wake the sender. Settle in
    // the same transaction as the visible prefix, including any reactions.
    #[cfg(unix)]
    async fn confirm_turn(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        key: &str,
        reply: &SyncReply,
    ) -> Result<Option<(u64, Json)>> {
        use conversation::{Intent, TurnProgress};
        let pending: Option<(String, String, Json)> = sqlx::query_as(
            "SELECT q.instance,q.effect,q.event->'protocolTurn'
            FROM cohesive.effect_outbox q JOIN cohesive.invocations i ON i.instance=q.instance
            WHERE q.ordinal=0 AND NOT q.done AND q.event ? 'protocolTurn' AND q.event->>'mailbox'=$1
              AND i.outcome IS NULL AND NOT i.failed AND i.cancel_state='none' FOR UPDATE OF i,q",
        )
        .bind(key)
        .fetch_optional(&mut **tx)
        .await
        .map_err(database)?;
        let Some((instance, registration, event)) = pending else {
            return Ok(None);
        };
        let intent: Intent = conversation::exact(&event)?;
        if intent.registration()?.registration != registration {
            return Err("participant.invalidTurn".into());
        }
        let response = match intent.progress(reply)? {
            TurnProgress::Waiting => return Ok(None),
            TurnProgress::Missed => None,
            TurnProgress::Received(o) => Some(o),
        };
        sqlx::query("UPDATE cohesive.effect_outbox SET done=true,resolution=$2 WHERE effect=$1")
            .bind(&registration)
            .bind(json!(response))
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        Ok(response.map(|o| {
            (
                o.ticket.position,
                json!({
                    "workflow": instance,
                    "registration": registration,
                    "disposition": "received"
                }),
            )
        }))
    }

    // The protocol authenticates an occurrence, never a successor. Hold the
    // exact live registration through publication and reuse the workflow's
    // own clock, guard, duplicate policy and bounded arbitration.
    #[cfg(unix)]
    async fn resume_participant(
        &self,
        tx: &mut Transaction<'static, Postgres>,
        notice: bool,
        instance: &str,
        signal: &crate::plan::application::Signal,
        intent: &str,
    ) -> Result<Json> {
        let emission = format!("protocol:{}", crate::plan::fingerprint(intent));
        let disposition = if notice {
            self.deliver_signal_in(
                tx,
                instance,
                &signal.registration,
                signal.contract.effect_contract(),
                &emission,
            )
            .await?;
            "received"
        } else {
            super::selection::Delivery::signal(self, Some(instance), signal, &emission)
                .compute(&mut (), tx)
                .await?
                .ok_or("participant.signalRejected")?
        };
        Ok(
            json!({"workflow":instance,"registration":signal.registration,"emission":emission,"disposition":disposition}),
        )
    }

    /// Confirm one authenticated reply for the deployed role. All new inbox
    /// messages, command decisions, workflow admissions, wait deliveries and settlement evidence
    /// become visible together. Retrying an exact reply reuses local outcomes.
    /// The caller must authorize the instance and authenticate the coordinator.
    /// # Errors
    /// Reject incompatible deployments or evidence, missing subjects, full
    /// admission queues and storage failures. Retry ambiguous commits unchanged.
    pub async fn confirm_participant(&self, id: &str, bytes: &[u8]) -> Result<Json> {
        self.accept_participant(id, conversation::decode(bytes)?)
            .await
    }

    fn receiver(&self) -> Result<&Receiver> {
        self.deployment
            .as_ref()
            .and_then(|d| d.participant.as_deref())
            .ok_or_else(|| "participant.unbound".into())
    }

    // Read the pending intent through the same pool that will settle it.
    // Release the transaction before dispatch. Confirmation rechecks the pin
    // and outstanding intent under exclusion after the remote call.
    pub(in crate::host) async fn participant_poll(
        &self,
        pin: &str,
        role: &str,
        id: &str,
    ) -> Result<conversation::SyncRequest> {
        let receiver = self.receiver()?;
        if receiver.role != role || receiver.runtime.program.pin != pin {
            return Err("participant.wrongOwner".into());
        }
        let key = receiver.runtime.mailbox_key(id, role)?;
        let mut tx = self.pool.begin().await.map_err(database)?;
        self.inspect_transaction(&mut tx).await?.verify()?;
        let current = journal::read(&mut tx, &key, false).await?;
        tx.commit().await.map_err(database)?;
        receiver.runtime.restored_poll(role, id, current)
    }

    pub(in crate::host) async fn accept_participant(
        &self,
        id: &str,
        reply: SyncReply,
    ) -> Result<Json> {
        let receiver = self.receiver()?;
        receiver
            .runtime
            .program
            .validate_reply(id, &receiver.role, &reply)?;
        let turn = Confirmation {
            app: self,
            receiver,
            id,
            reply,
        };
        execution::execute(&self.pool, &turn)
            .await?
            .1
            .ok_or_else(|| "participant.missingReply".into())
    }
}

#[cfg(unix)]
mod address;
#[cfg(unix)]
pub use address::WorkflowReplyAddress;

#[cfg(all(unix, test))]
mod tests;
