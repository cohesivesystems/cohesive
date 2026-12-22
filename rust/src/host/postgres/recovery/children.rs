//! A parent owns one bounded wave at a time. Children use the ordinary
//! replay cursor and outbox under distinct private invocation identities.
use super::super::waits::now_ms;
use super::*;
use crate::plan::application::{ChildMode, ChildRound};

// The order matches the linked ChildMapping. Only these four states can
// settle an invocation. A storage error leaves it available for recovery.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Terminal {
    Completed,
    Failed,
    Cancelled,
    Terminated,
}

mod compensation;
mod groups;

struct Member {
    reconcile: Option<String>,
    id: String,
    history: Vec<SerialObservation>,
    outcome: Option<String>,
    fault: bool,
    waiting: Option<i64>,
}

impl PostgresApplication {
    /// List live (progress key, child instance) pairs for signal routing.
    /// A child address stays stable until the parent closes the round.
    /// # Errors
    /// Returns database errors if the effect journal is unavailable.
    pub async fn partition_children(&self, owner: &str) -> Result<Vec<(String, String)>> {
        sqlx::query_as(
            "SELECT p.progress,p.child FROM cohesive.partition_children p
            JOIN cohesive.invocations c ON c.instance=p.child
            WHERE p.owner=$1 AND NOT c.failed AND c.outcome IS NULL ORDER BY p.slot",
        )
        .bind(owner)
        .fetch_all(&self.pool)
        .await
        .map_err(database)
    }

    // Registration is all-or-nothing. Empty request IDs cannot be supplied
    // by public admission. Private rows consume their parent's item budget.
    async fn register_children(
        &self,
        owner: &str,
        index: i64,
        round: &ChildRound,
    ) -> TaskResult<Vec<Member>> {
        let scoped =
            matches!(&round.mode,ChildMode::Group{identity,..} if identity.get("scope").is_some());
        let first = round.jobs[0].slot as i64;
        let end = first + round.jobs.len() as i64;
        let mut tx = self.pool.begin().await.map_err(database)?;
        let active:bool=sqlx::query_scalar(
            "SELECT cancel_state='none' FROM cohesive.invocations WHERE instance=$1 AND NOT failed
            AND (cancel_state='none' OR cancellation ? 'barrier') AND outcome IS NULL AND jsonb_array_length(history)=$2 FOR UPDATE",
        )
        .bind(owner)
        .bind(index)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        let count: i64 = sqlx::query_scalar(
            "SELECT count(*) FROM cohesive.partition_children
            WHERE owner=$1 AND history_index=$2 AND (NOT $3 OR (slot>=$4 AND slot<$5))",
        )
        .bind(owner)
        .bind(index)
        .bind(scoped)
        .bind(first)
        .bind(end)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        let kind = match &round.mode {
            ChildMode::Group {
                quorum: Some(_), ..
            } => Some("race"),
            ChildMode::Group { quorum: None, .. } if scoped => Some("scope"),
            ChildMode::Group { quorum: None, .. } => Some("settlement"),
            _ => None,
        };
        let (stop, budget) = match &round.mode {
            ChildMode::Partition {
                failed, fail_fast, ..
            } => (fail_fast.then_some(failed.as_str()), None),
            ChildMode::Group {
                quorum, within_ms, ..
            } => (None, quorum.map(|_| *within_ms as i64)),
            ChildMode::Invoke { within_ms, .. } => (None, Some(*within_ms as i64)),
        };
        if count == 0 {
            // Cancellation can win between the scope snapshot and admission.
            if scoped && !active {
                return Ok(Vec::new());
            }
            if let Some(due) = round.deadline
                && due > now_ms(&mut tx).await? + 86_400_000
            {
                return Err(TaskError::Terminal(
                    "partition deadline exceeds 24 hours".into(),
                ));
            }
            // Allocate the complete wave in one statement. Join on the
            // generated instance rather than assuming INSERT return order.
            sqlx::query(
                "WITH jobs AS MATERIALIZED (
                    SELECT gen_random_uuid()::text AS id,(job->>'slot')::bigint AS slot,
                           job->>'progress' AS progress,job->'input' AS args,job->>'target' AS target
                    FROM jsonb_array_elements($1) AS job
                ), children AS (
                    INSERT INTO cohesive.invocations(instance,workflow,input,request_id)
                    SELECT id,target,args,'' FROM jobs RETURNING instance
                )
                INSERT INTO cohesive.partition_children(owner,slot,child,progress,history_index,stop_on,deadline_ms,group_kind)
                SELECT $2,slot,id,progress,$3,$4,floor(extract(epoch FROM statement_timestamp())*1000)::bigint+$5::bigint,$6 FROM jobs JOIN children ON instance=id",
            )
            .bind(Payload(&round.jobs))
            .bind(owner)
            .bind(index)
            .bind(stop).bind(budget).bind(kind)
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        } else if count != round.jobs.len() as i64 {
            return Err("incomplete child registration".to_owned().into());
        }
        // A single snapshot covers the entire wave, including concurrent
        // deliveries. The parent will pick up later signals on its next turn.
        type SavedMember = (
            i64,
            String,
            Json,
            String,
            Payload<Vec<SerialObservation>>,
            Option<String>,
            bool,
            Option<i64>,
            Option<String>,
            String,
        );
        let rows=sqlx::query_as::<_,SavedMember>(
            "SELECT p.slot,p.progress,c.input,c.instance,c.history,c.outcome,c.failed,(
                SELECT step FROM cohesive.effect_outbox q WHERE q.instance=c.instance AND ordinal=0 AND NOT done),c.cancellation->>'reconcile',c.workflow
            FROM cohesive.partition_children p JOIN cohesive.invocations c ON c.instance=p.child
            WHERE p.owner=$1 AND p.history_index=$2 AND c.request_id=''
            AND p.stop_on IS NOT DISTINCT FROM $3 AND (p.deadline_ms IS NOT NULL)=$4 AND p.group_kind IS NOT DISTINCT FROM $5
            AND (NOT $6 OR (p.slot>=$7 AND p.slot<$8)) ORDER BY p.slot")
            .bind(owner)
            .bind(index)
            .bind(stop).bind(budget.is_some()).bind(kind).bind(scoped).bind(first).bind(end)
            .fetch_all(&mut *tx)
            .await.map_err(database)?;
        if rows.len() != round.jobs.len() {
            return Err("incorrect child target or failure policy".to_owned().into());
        }
        let mut members = Vec::with_capacity(rows.len());
        for (saved, job) in rows.into_iter().zip(&round.jobs) {
            let (
                rank,
                key,
                input,
                id,
                Payload(history),
                outcome,
                fault,
                waiting,
                reconcile,
                target,
            ) = saved;
            if rank != job.slot as i64
                || key != job.progress
                || input.as_object() != Some(&job.input)
                || target != job.target
            {
                return Err("divergent child identity or input".to_owned().into());
            }
            if let ChildMode::Partition {
                returned, failed, ..
            } = &round.mode
                && outcome
                    .as_ref()
                    .is_some_and(|value| value != returned && value != failed)
            {
                return Err("invalid child outcome".to_owned().into());
            }
            members.push(Member {
                reconcile,
                id,
                history,
                outcome,
                fault,
                waiting,
            });
        }
        if count == 0
            && let ChildMode::Group {
                quorum: None,
                requests,
                ..
            } = &round.mode
        {
            for (member, (request, ms)) in members.iter_mut().zip(requests) {
                self.publish_member(&mut tx, &member.id, request, *ms)
                    .await?;
                member.waiting = Some(0);
            }
        }
        tx.commit().await.map_err(database)?;
        Ok(members)
    }

    pub(super) async fn drive_children(
        &self,
        owner: &str,
        parent: &Replay,
        round: &ChildRound,
    ) -> TaskResult<()> {
        let index = parent.next.load(Ordering::Relaxed) as i64;
        let mut members = self.register_children(owner, index, round).await?;
        if matches!(round.mode, ChildMode::Group { .. }) {
            return self.drive_group(owner, parent, round, members).await;
        }
        let Action::Workflow(program) = &self.app.ops[round.jobs[0].operation].action else {
            unreachable!()
        };
        let ChildMode::Partition {
            returned,
            failed,
            fail_fast,
        } = &round.mode
        else {
            return self
                .drive_invocation(owner, parent, round, members.pop().unwrap())
                .await;
        };
        let mut fault = members.iter().any(|c| c.fault);
        let mut rejected = members.iter().any(|c| c.outcome.as_ref() == Some(failed));
        // Recheck all retained exits before polling any sibling after restart.
        for (member, job) in members.iter_mut().zip(&round.jobs) {
            let args = &job.input;
            if fault || (rejected && *fail_fast) {
                break;
            }
            if member.outcome.is_some() || member.waiting.is_some() {
                continue;
            }
            let request = program.bind(&self.app, args.clone())?;
            let replay = Replay {
                saved: std::mem::take(&mut member.history),
                next: AtomicUsize::new(0),
            };
            let decision = self
                .activate_serial(&member.id, args, &request, &replay, None, false)
                .await;
            match decision {
                Ok(None) => continue,
                Ok(Some(SerialExit::Record(..))) => {
                    return Err("unexpected partition record".to_owned().into());
                }
                Ok(Some(SerialExit::Token(token, failed, _))) => {
                    rejected |= failed;
                    member.outcome = Some(token.to_owned());
                }
                Err(TaskError::Terminal(_)) => {
                    fault = true;
                }
                Err(e) => return Err(e),
            }
            let position = replay.next.into_inner();
            if position < replay.saved.len() {
                return Err("trailing child history".to_owned().into());
            }
            sqlx::query("UPDATE cohesive.invocations SET outcome=$2,failed=$3 WHERE instance=$1
                AND NOT failed AND outcome IS NULL AND jsonb_array_length(history)=$4 RETURNING instance")
                .bind(&member.id).bind(&member.outcome).bind(fault).bind(position as i64)
                .fetch_one(&self.pool).await.map_err(database)?;
        }
        let stopping = fault || (rejected && *fail_fast);
        if !stopping && members.iter().any(|m| m.outcome.is_none()) {
            return Ok(());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        if stopping {
            close_children(&mut tx, owner, Some(index)).await?;
            if fault {
                tx.commit().await.map_err(database)?;
                return Err(TaskError::Terminal("owned child execution failed".into()));
            }
        }
        let records: Vec<_> = round
            .jobs
            .iter()
            .zip(members)
            .map(|(job, m)| SerialObservation {
                slot: job.slot,
                passed: m.outcome.as_ref() == Some(returned),
                value: None,
                scope: None,
            })
            .collect();
        parent.append_batch(&mut *tx, owner, &records).await?;
        tx.commit().await.map_err(database)?;
        Ok(())
    }
}

pub(super) async fn close_children(
    tx: &mut Transaction<'_, Postgres>,
    owner: &str,
    index: Option<i64>,
) -> Result<()> {
    // Close pending serial waits and leases, preserving completed
    // decisions and all emissions of previously committed commands.
    sqlx::query(
                "WITH stopped AS (
                UPDATE cohesive.invocations c SET failed=true FROM cohesive.partition_children p
                WHERE p.owner=$1 AND ($2::bigint IS NULL OR p.history_index=$2) AND p.child=c.instance
                AND c.outcome IS NULL AND NOT c.failed RETURNING c.instance),
                cancelled AS (UPDATE cohesive.partition_children SET cancelled=true
                WHERE child IN (SELECT instance FROM stopped) RETURNING child)
                UPDATE cohesive.effect_outbox SET done=true,ready_at=NULL,leased_until=NULL
                WHERE ordinal=0 AND NOT done AND instance IN (SELECT child FROM cancelled)",
            )
            .bind(owner)
            .bind(index)
            .execute(&mut **tx)
            .await
            .map_err(database)?;
    Ok(())
}

// Parent cancellation, child cancellation and terminal observation all
// serialize on the parent. A retried command can acknowledge a closed slot.
impl PostgresApplication {
    /// Request cancellation of exactly one active InvokeProcess attempt.
    /// # Errors
    /// Rejects stale addresses, expired deadlines and conflicting command IDs.
    pub async fn cancel_invoked_child(
        &self,
        owner: &str,
        child: &str,
        command: &str,
    ) -> Result<()> {
        if !self.automatic_recovery()
            || !self.remotes.is_empty()
            || ![owner, child, command]
                .iter()
                .all(|s| opaque(s) && s.len() <= 256)
        {
            return Err("expected local child cancellation identifiers".into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        let (index, active) = lock_parent(&mut tx, owner).await?;
        let written = sqlx::query(
            "UPDATE cohesive.partition_children SET cancel_command=$3
            WHERE owner=$1 AND child=$2 AND group_kind IS NULL AND deadline_ms IS NOT NULL AND
            (cancel_command=$3 OR (cancel_command IS NULL AND history_index=$4 AND $5
            AND deadline_ms>$6 AND NOT cancelled))",
        )
        .bind(owner)
        .bind(child)
        .bind(command)
        .bind(index)
        .bind(active)
        .bind(now_ms(&mut tx).await?)
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        if written.rows_affected() != 1 {
            return Err("stale or conflicting child cancellation".into());
        }
        tx.commit().await.map_err(database)?;
        Ok(())
    }

    // Verify the private attempt against its registration before any parent
    // continuation runs. A valid token from a different attempt is insufficient.
    pub(super) async fn verify_children(
        &self,
        owner: &str,
        history: &[SerialObservation],
    ) -> Result<()> {
        for (index, item) in history.iter().enumerate() {
            if let Some(record) = &item.value
                && record.get("compensationLevels").is_some()
            {
                self.verify_scope(owner, index, record).await?;
            }
            if let Some(record) = &item.value
                && record["identity"].get("jobs").is_some()
            {
                self.verify_group(owner, index, record).await?;
            }
        }
        type Exit = (
            i64,
            i64,
            String,
            Option<String>,
            bool,
            bool,
            bool,
            Option<Json>,
        );
        let exits = sqlx::query_as::<_, Exit>(
            "SELECT p.history_index,p.slot,p.child,c.outcome,c.failed,
            p.cancelled,p.cancel_command IS NOT NULL,c.result_payload FROM cohesive.partition_children p
            JOIN cohesive.invocations c ON p.child=c.instance
            WHERE p.owner=$1 AND p.group_kind IS NULL AND p.deadline_ms IS NOT NULL AND p.history_index<$2",
        )
        .bind(owner)
        .bind(history.len() as i64)
        .fetch_all(&self.pool)
        .await
        .map_err(database)?;
        for (index, slot, id, outcome, failed, closed, cancel, result) in exits {
            let item = history
                .get(index as usize)
                .ok_or("invalid child history index")?;
            let record = item.value.as_ref().ok_or("missing child observation")?;
            let status = match (outcome, failed, closed, cancel) {
                (Some(token), false, false, false)
                    if result.as_ref().map_or_else(
                        || record["payload"] == token,
                        |value| &record["payload"] == value,
                    ) =>
                {
                    Terminal::Completed
                }
                (None, true, false, false) => Terminal::Failed,
                (None, true, true, true) => Terminal::Cancelled,
                (None, true, true, false) => Terminal::Terminated,
                _ => return Err("divergent child terminal state".into()),
            };
            if item.slot as i64 != slot
                || record["child"] != id
                || record["outcome"] != record["identity"]["mapping"][status as usize]
            {
                return Err("divergent child registration".into());
            }
        }
        Ok(())
    }

    async fn drive_invocation(
        &self,
        owner: &str,
        parent: &Replay,
        round: &ChildRound,
        member: Member,
    ) -> TaskResult<()> {
        let ChildMode::Invoke {
            labels, identity, ..
        } = &round.mode
        else {
            unreachable!()
        };
        let Action::Workflow(program) = &self.app.ops[round.jobs[0].operation].action else {
            unreachable!()
        };
        let slot = &round.jobs[0].slot;
        let args = &round.jobs[0].input;
        let index = parent.next.load(Ordering::Relaxed) as i64;
        if member.outcome.is_some() || member.fault {
            return Err("child closed without parent observation".to_owned().into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        let mut stop = child_stop(&mut tx, owner, &member.id, index).await?;
        let mut proposal = None;
        let mut completed = None;
        if stop.is_none() {
            tx.rollback().await.map_err(database)?;
            if member.waiting.is_some() {
                return Ok(());
            }
            let request = program.bind(&self.app, args.clone())?;
            let replay = Replay {
                saved: member.history,
                next: AtomicUsize::new(0),
            };
            proposal = Some(
                match self
                    .activate_serial(&member.id, args, &request, &replay, None, false)
                    .await
                {
                    Ok(None) => return Ok(()),
                    Ok(Some(SerialExit::Token(token, false, _))) => {
                        completed = Some(token);
                        (Terminal::Completed, Json::String(token.to_owned()))
                    }
                    Ok(Some(SerialExit::Record(_, Err(reason)))) => (
                        Terminal::Failed,
                        serde_json::json!({"terminalNode":"completion","diagnostic":reason}),
                    ),
                    Ok(Some(SerialExit::Record(token, Ok(payload)))) => {
                        completed = Some(token);
                        (Terminal::Completed, payload)
                    }
                    Ok(Some(SerialExit::Token(token, true, label))) => (
                        Terminal::Failed,
                        serde_json::json!({"terminalNode":label,"diagnostic":token}),
                    ),
                    Err(TaskError::Terminal(reason)) => (
                        Terminal::Failed,
                        serde_json::json!({"terminalNode":"execution","diagnostic":reason}),
                    ),
                    Err(e) => return Err(e),
                },
            );
            if replay.next.into_inner() < replay.saved.len() {
                return Err("trailing child history".to_owned().into());
            }
            // Commands can commit independently while walking. Recheck the
            // clock and both cancellation intents before publishing a result.
            tx = self.pool.begin().await.map_err(database)?;
            stop = child_stop(&mut tx, owner, &member.id, index).await?;
        }
        let (status, payload) = if let Some(status) = stop {
            close_children(&mut tx, owner, Some(index)).await?;
            (status, Json::Null)
        } else {
            let (status, value) = proposal.expect("activated child");
            sqlx::query(
                "UPDATE cohesive.invocations SET outcome=$2,failed=$3,result_payload=$4 WHERE instance=$1
                AND NOT failed AND outcome IS NULL RETURNING instance",
            )
            .bind(&member.id)
            .bind(completed)
            .bind(status == Terminal::Failed)
            .bind((status==Terminal::Completed && value.is_object()).then_some(&value))
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
            (status, value)
        };
        let record = serde_json::json!({"identity":identity,"child":member.id,"outcome":labels[status as usize],"payload":payload});
        parent
            .append(
                &mut *tx,
                owner,
                SerialObservation {
                    slot: *slot,
                    passed: true,
                    value: Some(record),
                    scope: None,
                },
            )
            .await?;
        tx.commit().await.map_err(database)?;
        Ok(())
    }
}

async fn lock_parent(tx: &mut Transaction<'_, Postgres>, owner: &str) -> Result<(i32, bool)> {
    sqlx::query_as(
        "SELECT jsonb_array_length(history),cancel_state='none' AND outcome IS NULL AND NOT failed
        FROM cohesive.invocations WHERE instance=$1 AND request_id<>'' FOR UPDATE",
    )
    .bind(owner)
    .fetch_one(&mut **tx)
    .await
    .map_err(database)
}

async fn child_stop(
    tx: &mut Transaction<'_, Postgres>,
    owner: &str,
    child: &str,
    index: i64,
) -> TaskResult<Option<Terminal>> {
    let (position, active) = lock_parent(tx, owner).await?;
    if !active || i64::from(position) != index {
        return Err(TaskError::Deferred("parent no longer active".into()));
    }
    let (cancel,due):(bool,i64)=sqlx::query_as("SELECT cancel_command IS NOT NULL,deadline_ms
        FROM cohesive.partition_children WHERE owner=$1 AND child=$2 AND history_index=$3 FOR UPDATE")
        .bind(owner).bind(child).bind(index).fetch_one(&mut **tx).await.map_err(database)?;
    Ok(if cancel {
        Some(Terminal::Cancelled)
    } else if now_ms(tx).await? >= due {
        Some(Terminal::Terminated)
    } else {
        None
    })
}
