//! An intent competes with normal completion on the parent's row. Only
//! the dispatcher applies it, between activations. The finalizer owns a
//! reserved outbox address outside the ordinary serial step sequence.
use super::*;

impl PostgresApplication {
    /// Request cancellation of a public PostgreSQL workflow. The retained
    /// command identity and reason must be identical on every retry.
    /// A currently running activation can finish its committed work.
    /// # Errors
    /// Rejects invalid identities, conflicting intents, unknown/private
    /// instances, terminal attempts without this intent and storage failures.
    pub async fn cancel_workflow(
        &self,
        instance: &str,
        command_id: &str,
        reason_code: &str,
    ) -> Result<()> {
        if !self.automatic_recovery()
            || !self.remotes.is_empty()
            || ![instance, command_id, reason_code]
                .iter()
                .all(|s| opaque(s) && s.len() <= 256)
        {
            return Err(
                "expected local durable parent and bounded cancellation identifiers".into(),
            );
        }
        // ContinueAttempt has exactly one attempt per invocation. A replacement
        // attempt would need a separate address before it could use this API.
        let intent = serde_json::json!({"attemptId":instance,"processInstanceId":instance,
            "commandId":command_id,"reasonCode":reason_code});
        // Arbitration locks the same invocation row. Check obligations in a
        // fresh statement after taking that lock, including winners that just committed.
        let mut tx = self.pool.begin().await.map_err(database)?;
        // A retry must preserve the original emission even if a correction
        // has since been published or the attempt has already closed.
        let state: Option<(String, Json)> = sqlx::query_as(
            "SELECT cancel_state,cancellation-'reconcile'-'barrier'
            FROM cohesive.invocations WHERE instance=$1 AND request_id<>'' AND
            (cancel_state<>'none' OR (outcome IS NULL AND NOT failed)) FOR UPDATE",
        )
        .bind(instance)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        let Some((state, prior)) = state else {
            return Err("unknown or terminal cancellation target".into());
        };
        if state != "none" {
            if prior != intent {
                return Err("conflicting cancellation target".into());
            }
            return Ok(());
        }
        let mut intent = intent;
        if self.has_suspensions() {
            // A reply may have committed before the dispatcher selects its
            // continuation. The parent lock arbitrates that race too.
            let pending: Option<String> = sqlx::query_scalar(
                "SELECT effect FROM cohesive.effect_outbox
                WHERE instance=$1 AND ordinal=0 AND event->'exchange'->'reconcilable'='true'::jsonb
                AND NOT (event ? 'normalRoute') ORDER BY step DESC LIMIT 1 FOR UPDATE",
            )
            .bind(instance)
            .fetch_optional(&mut *tx)
            .await
            .map_err(database)?;
            if let Some(emission) = pending {
                intent["reconcile"] = Json::String(emission);
            }
        }
        if self.has_suspensions()
            && sqlx::query_scalar::<_, bool>(
                "SELECT EXISTS(SELECT FROM cohesive.effect_outbox WHERE instance=$1 AND ordinal=0
             AND NOT done AND event ? 'exchange' AND effect IS DISTINCT FROM $2) OR EXISTS(SELECT FROM cohesive.effect_outbox q
             WHERE q.instance=$1 AND q.ordinal=0 AND q.done AND q.event ? 'awaitMatch'
             AND q.resolution->'winner' ? 'ticket' AND NOT EXISTS (
                SELECT FROM cohesive.effect_outbox r WHERE r.instance=q.instance AND r.ordinal=0
                AND r.done AND r.event=to_jsonb('inboundReply'::text)
                AND r.resolution->>'registration'=q.effect
                AND r.resolution->>'requestEmission'=q.resolution->'winner'->>'emission'))",
            )
            .bind(instance).bind(intent["reconcile"].as_str())
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?
        {
            return Err("cannot cancel with an outstanding reply obligation".into());
        }
        if self.has_suspensions() {
            // Admission holds the owner lock through all emissions. Either no
            // member has started or every correction has its original address.
            let switched=sqlx::query("UPDATE cohesive.invocations c SET cancel_state='requested',
                cancellation=jsonb_build_object('reconcile',q.effect)
                FROM cohesive.partition_children p JOIN cohesive.effect_outbox q
                ON q.instance=p.child AND q.ordinal=0 AND q.step=0
                WHERE p.owner=$1 AND p.history_index=(SELECT jsonb_array_length(history) FROM cohesive.invocations WHERE instance=$1)
                AND p.group_kind='settlement' AND c.instance=p.child")
                .bind(instance).execute(&mut *tx).await.map_err(database)?;
            // A scoped owner can be between groups or already reversing.
            // Keep its current receipt identities and resume the same suffix.
            let scoped: bool = sqlx::query_scalar(
                "SELECT EXISTS(SELECT FROM cohesive.partition_children p
                JOIN cohesive.invocations i ON p.owner=i.instance WHERE p.owner=$1
                AND p.history_index=jsonb_array_length(i.history) AND p.group_kind='scope')",
            )
            .bind(instance)
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
            if scoped || switched.rows_affected() > 0 {
                intent["barrier"] = Json::Bool(true);
            }
        }
        sqlx::query("UPDATE cohesive.invocations SET cancellation=$2,cancel_state='requested' WHERE instance=$1")
            .bind(instance).bind(intent).execute(&mut *tx).await.map_err(database)?;
        tx.commit().await.map_err(database)
    }

    // Select the normal edge exactly once, under the same parent lock
    // used by cancel_workflow. A racing cancellation resumes on the next turn.
    pub(super) async fn claim_normal_route(&self, id: &str, emission: &str) -> TaskResult<bool> {
        let mut tx = self.pool.begin().await.map_err(database)?;
        let active: bool = sqlx::query_scalar(
            "SELECT cancel_state='none' FROM cohesive.invocations
            WHERE instance=$1 FOR UPDATE",
        )
        .bind(id)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        if !active {
            return Ok(false);
        }
        sqlx::query(
            "UPDATE cohesive.effect_outbox SET event=jsonb_set(event,'{normalRoute}','true')
            WHERE instance=$1 AND effect=$2 AND done RETURNING effect",
        )
        .bind(id)
        .bind(emission)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        tx.commit().await.map_err(database)?;
        Ok(true)
    }

    pub(super) async fn advance_cancellation(&self, id: &str, slot: usize) -> Result<bool> {
        let Action::Workflow(program) = &self.app.ops[slot].action else {
            return Err("invalid cancellation target".into());
        };
        let mut tx = self.pool.begin().await.map_err(database)?;
        let (state, input, context): (String, Json, Json) = sqlx::query_as(
            "SELECT cancel_state,input,cancellation FROM cohesive.invocations
             WHERE instance=$1 AND outcome IS NULL AND NOT failed AND request_id<>'' FOR UPDATE",
        )
        .bind(id)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        if context.get("reconcile").is_some()
            || context["attemptId"] != id
            || context["processInstanceId"] != id
        {
            return Err("divergent cancellation target".into());
        }
        let key = format!("{}:{id}:cancellation", self.app.revision);
        let next = match state.as_str() {
            "requested" => {
                if program.owns_partitions {
                    super::children::close_children(&mut tx, id, None).await?;
                }
                if program.suspends() {
                    // Keep committed command emissions (positive ordinals).
                    sqlx::query("UPDATE cohesive.effect_outbox SET done=true,ready_at=NULL,leased_until=NULL
                        WHERE instance=$1 AND ordinal=0 AND NOT done")
                        .bind(id).execute(&mut *tx).await.map_err(database)?;
                }
                if let Some(finalizer) = &program.finalizer {
                    let request = finalizer.request(key.clone(), input, context);
                    sqlx::query("INSERT INTO cohesive.effect_outbox
                        (instance,step,ordinal,effect,event,expires_at)
                        VALUES($1,-1,0,$2,$3,statement_timestamp()+$4::bigint*interval '1 millisecond')")
                        .bind(id).bind(key).bind(Payload(request)).bind(finalizer.timeout_ms)
                        .execute(&mut *tx).await.map_err(database)?;
                    "active"
                } else {
                    "cancelled"
                }
            }
            "active" => {
                let finalizer = program
                    .finalizer
                    .as_ref()
                    .ok_or("missing pinned finalizer")?;
                let (event,done,expired,reply):(Json,bool,bool,Option<Json>)=sqlx::query_as(
                    "SELECT event,done,expires_at<=clock_timestamp(),resolution FROM cohesive.effect_outbox
                    WHERE instance=$1 AND step=-1 AND ordinal=0 AND effect=$2 FOR UPDATE")
                    .bind(id).bind(&key).fetch_one(&mut *tx).await.map_err(database)?;
                if event != serde_json::json!(finalizer.request(key.clone(), input, context)) {
                    return Err("divergent finalizer request".into());
                }
                // A timely reply still wins if the dispatcher restarts after
                // the deadline. The lease update checked the database clock.
                if done {
                    let action = serde_json::from_value(reply.ok_or("missing finalizer result")?)
                        .map_err(|e| e.to_string())?;
                    if finalizer.acknowledged(&action, id) {
                        "cancelled"
                    } else {
                        "failed"
                    }
                } else if expired {
                    sqlx::query("UPDATE cohesive.effect_outbox SET done=true,ready_at=NULL,leased_until=NULL WHERE effect=$1")
                        .bind(key).execute(&mut *tx).await.map_err(database)?;
                    "failed"
                } else {
                    return Ok(false);
                }
            }
            _ => return Err("unexpected cancellation state".into()),
        };
        sqlx::query("UPDATE cohesive.invocations SET cancel_state=$2,failed=($2='failed') WHERE instance=$1")
            .bind(id).bind(next).execute(&mut *tx).await.map_err(database)?;
        tx.commit().await.map_err(database)?;
        Ok(true)
    }
}
