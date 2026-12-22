//! A parent owns one bounded wave at a time. Children use the ordinary
//! replay cursor and outbox under distinct private invocation identities.
use super::super::waits::now_ms;
use super::*;
use crate::plan::application::ChildRound;

struct Member {
    id: String,
    history: Vec<SerialObservation>,
    outcome: Option<String>,
    fault: bool,
    waiting: bool,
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
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::query(
            "SELECT FROM cohesive.invocations WHERE instance=$1 AND NOT failed
            AND outcome IS NULL AND jsonb_array_length(history)=$2 FOR UPDATE",
        )
        .bind(owner)
        .bind(index)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        let count: i64 = sqlx::query_scalar(
            "SELECT count(*) FROM cohesive.partition_children
            WHERE owner=$1 AND history_index=$2",
        )
        .bind(owner)
        .bind(index)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        let stop = round.fail_fast.then_some(round.failed.as_str());
        if count == 0 {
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
                    SELECT gen_random_uuid()::text AS id,(job->>0)::bigint AS slot,
                           job->>1 AS progress,job->2 AS args
                    FROM jsonb_array_elements($1) AS job
                ), children AS (
                    INSERT INTO cohesive.invocations(instance,workflow,input,request_id)
                    SELECT id,$2,args,'' FROM jobs RETURNING instance
                )
                INSERT INTO cohesive.partition_children(owner,slot,child,progress,history_index,stop_on)
                SELECT $3,slot,id,progress,$4,$5 FROM jobs JOIN children ON instance=id",
            )
            .bind(Payload(&round.jobs))
            .bind(&round.target)
            .bind(owner)
            .bind(index)
            .bind(stop)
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
            bool,
        );
        let rows=sqlx::query_as::<_,SavedMember>(
            "SELECT p.slot,p.progress,c.input,c.instance,c.history,c.outcome,c.failed,EXISTS(
                SELECT FROM cohesive.effect_outbox q WHERE q.instance=c.instance AND ordinal=0 AND NOT done)
            FROM cohesive.partition_children p JOIN cohesive.invocations c ON c.instance=p.child
            WHERE p.owner=$1 AND p.history_index=$2 AND c.workflow=$3 AND c.request_id=''
            AND p.stop_on IS NOT DISTINCT FROM $4 ORDER BY p.slot")
            .bind(owner)
            .bind(index)
            .bind(&round.target)
            .bind(stop)
            .fetch_all(&mut *tx)
            .await.map_err(database)?;
        if rows.len() != round.jobs.len() {
            return Err("incorrect child target or failure policy".to_owned().into());
        }
        let mut members = Vec::with_capacity(rows.len());
        for (saved, (slot, progress, args)) in rows.into_iter().zip(&round.jobs) {
            let (rank, key, input, id, Payload(history), outcome, fault, waiting) = saved;
            if rank != *slot as i64 || &key != progress || input.as_object() != Some(args) {
                return Err("divergent child identity or input".to_owned().into());
            }
            if outcome
                .as_ref()
                .is_some_and(|value| value != &round.returned && value != &round.failed)
            {
                return Err("invalid child outcome".to_owned().into());
            }
            members.push(Member {
                id,
                history,
                outcome,
                fault,
                waiting,
            });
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
        let Action::Workflow(program) = &self.app.ops[round.operation].action else {
            unreachable!()
        };
        let mut fault = members.iter().any(|c| c.fault);
        let mut rejected = members
            .iter()
            .any(|c| c.outcome.as_ref() == Some(&round.failed));
        // Recheck all retained exits before polling any sibling after restart.
        for (member, (_, _, args)) in members.iter_mut().zip(&round.jobs) {
            if fault || (rejected && round.fail_fast) {
                break;
            }
            if member.outcome.is_some() || member.waiting {
                continue;
            }
            let request = program.bind(&self.app, args.clone())?;
            let replay = Replay {
                saved: std::mem::take(&mut member.history),
                next: AtomicUsize::new(0),
            };
            let decision = self
                .activate_serial(&member.id, args, &request, &replay)
                .await;
            match decision {
                Ok(None) => continue,
                Ok(Some((token, failed))) => {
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
        let stopping = fault || (rejected && round.fail_fast);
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
            .map(|((slot, _, _), m)| SerialObservation {
                slot: *slot,
                passed: m.outcome.as_ref() == Some(&round.returned),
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
