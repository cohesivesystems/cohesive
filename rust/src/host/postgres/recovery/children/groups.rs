//! A turn polls each live branch once. Commit the entire set of proposals
//! under the owner lock so a crash cannot choose a different tie winner.
use super::*;

struct Proposal {
    id: String,
    token: Option<String>,
    value: Option<Json>,
}

impl PostgresApplication {
    // Reconstruct the projection from retained registrations and private
    // results before allowing the parent to consume a journalled decision.
    pub(super) async fn verify_group(
        &self,
        owner: &str,
        index: usize,
        record: &Json,
    ) -> Result<()> {
        let identity = &record["identity"];
        let required = identity["quorum"].as_u64();
        let kind = if required.is_some() {
            "race"
        } else {
            "settlement"
        };
        let (jobs, results, accepted, closed): (Option<Json>, Json, bool, bool) = sqlx::query_as(
            "SELECT jsonb_agg(jsonb_build_array(p.slot,p.progress,c.input) ORDER BY p.slot),
             coalesce(jsonb_agg(jsonb_build_object('Branch',p.progress,'Result',c.result_payload)
                ORDER BY p.winner_rank) FILTER(WHERE p.winner_rank IS NOT NULL),'[]'::jsonb),
             coalesce(bool_and(NOT c.failed AND c.outcome=$3),false),
             coalesce(bool_and((c.failed OR c.outcome IS NOT NULL)
                AND c.workflow IS NOT DISTINCT FROM coalesce($6::jsonb->>p.progress,$4) AND p.group_kind=$5 AND c.request_id=''),false)
             FROM cohesive.partition_children p JOIN cohesive.invocations c ON p.child=c.instance
             WHERE p.owner=$1 AND p.history_index=$2",
        )
        .bind(owner)
        .bind(index as i64)
        .bind(identity["completed"]["caseId"].as_str())
        .bind(identity["process"]["id"].as_str())
        .bind(kind).bind(&identity["targets"])
        .fetch_one(&self.pool)
        .await
        .map_err(database)?;
        let results = results.as_array().ok_or("missing branch results")?;
        let n = required.unwrap_or(0) as usize;
        let passed = if required.is_some() {
            results.len() >= n
        } else {
            accepted
        };
        let count = if passed { n } else { 0 };
        if !closed
            || jobs.as_ref() != Some(&identity["jobs"])
            || record["passed"] != passed
            || record["winners"].as_array().map(Vec::as_slice) != Some(&results[..count])
        {
            return Err("divergent durable join".into());
        }
        Ok(())
    }

    pub(super) async fn drive_group(
        &self,
        owner: &str,
        parent: &Replay,
        round: &ChildRound,
        members: Vec<Member>,
    ) -> TaskResult<()> {
        let ChildMode::Group {
            quorum,
            identity,
            accepted,
            ..
        } = &round.mode
        else {
            unreachable!()
        };
        let index = parent.next.load(Ordering::Relaxed) as i64;
        let scoped = identity.get("scope").is_some();
        let cancelling = members.first().is_some_and(|m| m.reconcile.is_some());
        if !scoped && members.iter().any(|m| m.reconcile.is_some() != cancelling) {
            return Err("partial group cancellation".to_owned().into());
        }
        // A committed answer is never routed until all sibling requests
        // have settled. Corrections are themselves bounded exchanges.
        if quorum.is_none() && members.iter().any(|m| m.waiting == Some(0)) {
            return Ok(());
        }
        let mut proposals = Vec::new();
        for (member, job) in members.into_iter().zip(&round.jobs) {
            let Action::Workflow(program) = &self.app.ops[job.operation].action else {
                unreachable!()
            };
            let args = &job.input;
            if member.outcome.is_some() || member.fault || member.waiting.is_some() {
                continue;
            }
            let request = program.bind(&self.app, args.clone())?;
            let replay = Replay {
                saved: member.history,
                next: AtomicUsize::new(0),
            };
            let (token, value) = match self
                .activate_serial(
                    &member.id,
                    args,
                    &request,
                    &replay,
                    member.reconcile.as_deref(),
                    true,
                )
                .await
            {
                Ok(None) => continue,
                Ok(Some(SerialExit::Record(token, Ok(value)))) if quorum.is_some() => {
                    (Some(token.to_owned()), Some(value))
                }
                Ok(Some(SerialExit::Token(token, false, _))) if quorum.is_none() => {
                    (Some(token.to_owned()), None)
                }
                Err(TaskError::Deferred(e)) => return Err(TaskError::Deferred(e)),
                _ => (None, None),
            };
            if replay.next.into_inner() < replay.saved.len() {
                return Err("trailing branch history".to_owned().into());
            }
            proposals.push(Proposal {
                id: member.id,
                token,
                value,
            });
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        let (position, active) = lock_parent(&mut tx, owner).await?;
        if i64::from(position) != index || (!scoped && active == cancelling) {
            return Ok(());
        }
        let (mut rank,expired):(i32,bool)=sqlx::query_as("SELECT coalesce(max(winner_rank),0),
            coalesce(min(deadline_ms)<=$3,false) FROM cohesive.partition_children WHERE owner=$1 AND history_index=$2")
            .bind(owner).bind(index).bind(now_ms(&mut tx).await?).fetch_one(&mut *tx).await.map_err(database)?;
        if !expired {
            for p in proposals {
                sqlx::query("UPDATE cohesive.invocations SET outcome=$2,failed=$2::text IS NULL,result_payload=$3,
                    cancel_state=CASE WHEN cancel_state='requested' THEN CASE WHEN $2 IS NULL THEN 'failed' ELSE 'cancelled' END ELSE cancel_state END
                    WHERE instance=$1 AND outcome IS NULL AND NOT failed RETURNING instance")
                    .bind(&p.id).bind(p.token).bind(&p.value).fetch_one(&mut *tx).await.map_err(database)?;
                if p.value.is_some() {
                    rank += 1;
                    sqlx::query(
                        "UPDATE cohesive.partition_children SET winner_rank=$2 WHERE child=$1",
                    )
                    .bind(&p.id)
                    .bind(rank)
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
                }
            }
        }
        if scoped {
            // The scope owns the final decision. Preserve each terminal
            // receipt here, including skipped members of a partial sweep.
            tx.commit().await.map_err(database)?;
            return Ok(());
        }
        let (pending, failed, accepted_all): (i64, bool, bool) = sqlx::query_as(
            "SELECT
            count(*) FILTER(WHERE c.outcome IS NULL AND NOT c.failed),bool_or(c.failed),
            coalesce(bool_and(c.outcome=$3),false)
            FROM cohesive.partition_children p JOIN cohesive.invocations c ON c.instance=p.child
            WHERE p.owner=$1 AND p.history_index=$2",
        )
        .bind(owner)
        .bind(index)
        .bind(accepted)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        let mut winners = Vec::new();
        let passed = if let Some(required) = quorum {
            if !expired
                && (rank as usize) < *required
                && rank as usize + pending as usize >= *required
            {
                tx.commit().await.map_err(database)?;
                return Ok(());
            }
            close_children(&mut tx, owner, Some(index)).await?;
            if rank as usize >= *required {
                winners=sqlx::query_scalar::<_,Json>("SELECT jsonb_build_object('Branch',p.progress,'Result',c.result_payload) FROM cohesive.partition_children p
                    JOIN cohesive.invocations c ON p.child=c.instance WHERE p.owner=$1 AND history_index=$2
                    AND winner_rank IS NOT NULL ORDER BY winner_rank LIMIT $3")
                    .bind(owner).bind(index).bind(*required as i64).fetch_all(&mut *tx).await.map_err(database)?;
                true
            } else {
                false
            }
        } else {
            if pending != 0 {
                tx.commit().await.map_err(database)?;
                return Ok(());
            }
            if cancelling {
                // Preserve any parent finalizer for the ordinary cancellation turn.
                sqlx::query("UPDATE cohesive.invocations SET cancellation=cancellation-'barrier',failed=$2,
                    cancel_state=CASE WHEN $2 THEN 'failed' ELSE 'requested' END WHERE instance=$1 AND cancel_state='requested' RETURNING instance")
                    .bind(owner).bind(failed).fetch_one(&mut *tx).await.map_err(database)?;
                tx.commit().await.map_err(database)?;
                return Ok(());
            }
            if failed {
                // Neither an unresolved provider nor a branch fault supplies
                // a definitive refusal. There is no normal continuation.
                sqlx::query("UPDATE cohesive.invocations SET failed=true WHERE instance=$1")
                    .bind(owner)
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
                tx.commit().await.map_err(database)?;
                return Ok(());
            }
            accepted_all
        };
        let record = serde_json::json!({"identity":identity,"passed":passed,"winners":winners});
        parent
            .append(
                &mut *tx,
                owner,
                SerialObservation {
                    slot: round.jobs[0].slot,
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
