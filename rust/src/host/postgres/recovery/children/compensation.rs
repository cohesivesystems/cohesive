//! A scope owns one parent observation. Registered children form a prefix
//! of its finite plan. Their original outbox rows remain receipt authority
//! while their ordinary cancellation routes perform the reverse traversal.
use super::*;

#[derive(serde::Deserialize)]
struct Receipt {
    child: String,
    job: Json,
    workflow: String,
    emission: String,
    answer: Option<String>,
    forward: Option<String>,
    outcome: Option<String>,
    failed: bool,
    state: String,
    reconcile: Option<String>,
    corrective: Option<String>,
    acknowledgement: Option<String>,
}

impl Receipt {
    fn pending(&self) -> bool {
        self.outcome.is_none() && !self.failed
    }
}

enum Turn {
    Admit(usize),
    Poll(usize),
    Reverse(Vec<usize>),
    Close(&'static str),
}

fn identity(round: &ChildRound) -> &Json {
    let ChildMode::Group { identity, .. } = &round.mode else {
        unreachable!()
    };
    identity
}

// A missing reply has no business edge. The caller polls live members
// through the serial interpreter, which validates the complete envelope.
fn decide(levels: &[Json], rows: &[Receipt], cancel: bool) -> Result<Turn> {
    let mut start = 0;
    let mut registered = Vec::new();
    let mut refused = false;
    for (i, level) in levels.iter().enumerate() {
        let jobs = level["jobs"].as_array().ok_or("missing scoped jobs")?;
        if rows.len() == start {
            break;
        }
        let end = start + jobs.len();
        let group = rows.get(start..end).ok_or("partial scope registration")?;
        for (row, job) in group.iter().zip(jobs) {
            if &row.job != job
                || level["process"]["id"] != row.workflow
                || (row.state != "none" && row.reconcile.as_ref() != Some(&row.emission))
            {
                return Err("divergent compensation member".into());
            }
            if row.state == "cancelled"
                && (row.corrective.is_none()
                    || row.acknowledgement.as_deref() != level["ack"]["outcome"].as_str())
            {
                return Err("missing correction acknowledgement".into());
            }
        }
        if group.iter().any(|r| r.pending()) {
            return Ok(Turn::Poll(i));
        }
        // Drain every active sibling before escalating a refused correction.
        if group.iter().any(|r| r.failed || r.answer.is_none()) {
            return Ok(Turn::Close("intervention"));
        }
        let committed = level["receipt"]["outcome"]
            .as_str()
            .ok_or("missing receipt case")?;
        let accepted = level["completed"]["caseId"]
            .as_str()
            .ok_or("missing acceptance")?;
        let mut due = Vec::new();
        let mut full = true;
        for (offset, r) in group.iter().enumerate() {
            if r.answer.as_deref() != Some(committed) {
                full = false;
                refused = true;
            } else {
                refused |= r.forward.as_deref() != Some(accepted);
                if r.state == "none" {
                    due.push(start + offset);
                }
            }
        }
        let boundary = level["detachAt"].as_u64().map(|v| v as usize);
        if boundary.is_some_and(|end| end <= i || end > levels.len()) {
            return Err("invalid compensation boundary".into());
        }
        registered.push((full, due, boundary, group.iter().any(|r| r.state != "none")));
        start = end;
    }
    if rows.len() != start {
        return Err("extra compensation members".into());
    }
    let withdrawn = !refused
        && registered.len() == levels.len()
        && levels.last().is_some_and(|l| l["withdraw"] == true);
    let unwind = cancel || refused || withdrawn;
    let count = registered.len();
    for (full, mut due, boundary, reversed) in registered.into_iter().rev() {
        // A local close only owns its suffix. The parent may cross this
        // boundary once all those receipts have confirmed corrections.
        if boundary.is_some_and(|end| end < count) && !due.is_empty() {
            return Err("unfinished nested compensation".into());
        }
        if !unwind && boundary != Some(count) {
            if reversed && boundary.is_none_or(|end| end > count) {
                return Err("unexpected scope reversal".into());
            }
            continue;
        }
        if let Some(last) = due.pop() {
            // Partial groups sweep in reverse ordinal order. A full group
            // exposes every sibling in one turn, even after interruption.
            return Ok(Turn::Reverse(if full {
                due.push(last);
                due
            } else {
                vec![last]
            }));
        }
    }
    if !unwind {
        return Ok(if count == levels.len() {
            Turn::Close("completed")
        } else {
            Turn::Admit(count)
        });
    }
    Ok(Turn::Close(if withdrawn { "withdrawn" } else { "refused" }))
}

impl PostgresApplication {
    async fn scope_rows(&self, owner: &str, index: i64) -> Result<Vec<Receipt>> {
        let rows=sqlx::query_scalar::<_,Payload<Receipt>>(
            "SELECT jsonb_build_object('child',p.child,'job',jsonb_build_array(p.slot,p.progress,c.input),
             'workflow',c.workflow,'emission',q.effect,'answer',q.resolution->'answer'->>'outcome',
             'forward',coalesce(c.cancellation->>'forward',c.outcome),
             'outcome',c.outcome,'failed',c.failed,'state',c.cancel_state,'reconcile',c.cancellation->>'reconcile',
             'corrective',u.effect,'acknowledgement',u.resolution->'answer'->>'outcome')
             FROM cohesive.partition_children p JOIN cohesive.invocations c ON c.instance=p.child
             LEFT JOIN cohesive.effect_outbox q ON q.instance=p.child AND q.step=0 AND q.ordinal=0
             LEFT JOIN cohesive.effect_outbox u ON u.instance=p.child AND u.step=1 AND u.ordinal=0
             WHERE p.owner=$1 AND p.history_index=$2 AND p.group_kind='scope' AND c.request_id=''
             ORDER BY p.slot")
            .bind(owner).bind(index).fetch_all(&self.pool).await.map_err(database)?;
        Ok(rows.into_iter().map(|r| r.0).collect())
    }

    pub(super) async fn verify_scope(
        &self,
        owner: &str,
        index: usize,
        record: &Json,
    ) -> Result<()> {
        let levels = record["compensationLevels"]
            .as_array()
            .ok_or("invalid scope history")?;
        let rows = self.scope_rows(owner, index as i64).await?;
        if !matches!(decide(levels,&rows,false)?,Turn::Close(reason) if record["decision"]==reason)
            || record["emissions"] != emissions(&rows)
        {
            return Err("divergent compensation decision".into());
        }
        Ok(())
    }

    pub(in crate::host::postgres::recovery) async fn drive_scope(
        &self,
        owner: &str,
        parent: &Replay,
        rounds: &[ChildRound],
    ) -> TaskResult<()> {
        let index = parent.next.load(Ordering::Relaxed) as i64;
        let levels: Vec<_> = rounds.iter().map(|r| identity(r).clone()).collect();
        let rows = self.scope_rows(owner, index).await?;
        let mut tx = self.pool.begin().await.map_err(database)?;
        let (position, active) = lock_parent(&mut tx, owner).await?;
        if i64::from(position) != index {
            return Err("stale scope position".to_owned().into());
        }
        match decide(&levels, &rows, !active)? {
            Turn::Admit(i) => {
                tx.rollback().await.map_err(database)?;
                self.register_children(owner, index, &rounds[i]).await?;
                return Ok(());
            }
            Turn::Poll(i) => {
                tx.rollback().await.map_err(database)?;
                let round = &rounds[i];
                let members = self.register_children(owner, index, round).await?;
                return self.drive_group(owner, parent, round, members).await;
            }
            Turn::Reverse(indices) => {
                for i in indices {
                    let member = &rows[i];
                    // Keep the forward decision alongside the emission while
                    // reopening only this child's existing correction route.
                    sqlx::query("UPDATE cohesive.invocations SET cancel_state='requested',
                        cancellation=jsonb_build_object('forward',outcome,'reconcile',$2::text),outcome=NULL
                        WHERE instance=$1 AND cancel_state='none' AND outcome IS NOT NULL AND NOT failed RETURNING instance")
                        .bind(&member.child).bind(&member.emission).fetch_one(&mut *tx).await.map_err(database)?;
                }
            }
            Turn::Close(decision) if active => {
                let record = serde_json::json!({"compensationLevels":levels,"decision":decision,"emissions":emissions(&rows)});
                parent
                    .append(
                        &mut *tx,
                        owner,
                        SerialObservation {
                            slot: rounds[0].jobs[0].slot,
                            passed: true,
                            value: Some(record),
                            scope: None,
                        },
                    )
                    .await?;
            }
            Turn::Close(decision) => {
                sqlx::query("UPDATE cohesive.invocations SET cancellation=cancellation-'barrier',failed=$2,
                     cancel_state=CASE WHEN $2 THEN 'failed' ELSE 'requested' END
                     WHERE instance=$1 AND cancel_state='requested' AND cancellation ? 'barrier' RETURNING instance")
                    .bind(owner).bind(decision=="intervention").fetch_one(&mut *tx).await.map_err(database)?;
            }
        }
        tx.commit().await.map_err(database)?;
        Ok(())
    }
}

fn emissions(rows: &[Receipt]) -> Json {
    serde_json::json!(
        rows.iter()
            .map(|r| (&r.child, &r.emission, &r.corrective))
            .collect::<Vec<_>>()
    )
}
