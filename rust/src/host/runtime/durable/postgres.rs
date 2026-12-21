//! PostgreSQL publication of the keyed interpreter's journal and runnable set.
//! Independent branches evaluate on private projections. Only a validated
//! projection can replace the shared repository at its observed generation.
mod cancel;
use super::*;
use crate::host::journal::{restore, seal};
use sqlx::{PgConnection, PgPool};

fn db(e: sqlx::Error) -> String {
    format!("keyed storage: {e}")
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
enum Worker {
    Cancel(String),
    Claim(i32),
    Run(i64),
}

// Queue the interpreter's exact tickets. Never queue a drain alongside
// individual children. A signal wait also has a competing clock activation.
fn runnable(status: &ParentStatus) -> Vec<(Delivery, Option<i64>)> {
    let mut jobs = Vec::new();
    if let Some(d @ Delivery::Advance(_)) = &status.next {
        jobs.push((d.clone(), None));
    }
    for child in status.children.iter().flatten() {
        if let Some(next) = &child.next {
            jobs.push((next.clone(), None));
        } else if let (Some(target), Some(wait)) = (&child.resume, &child.wait) {
            let due = match wait {
                Wait::Timer { due_at, .. } => *due_at,
                Wait::Signal { due_at, .. } => {
                    let Some(at) = due_at.checked_add(1) else {
                        continue;
                    };
                    at
                }
                Wait::Checkpoint { .. } => continue,
            };
            jobs.push((
                Delivery::Resume {
                    ticket: target.ticket.clone(),
                    position: target.position,
                    registration: target.registration.clone(),
                    observation: Observation::Clock(due),
                },
                Some(due),
            ));
        }
    }
    jobs
}

async fn publish(c: &mut PgConnection, repo: &str, status: &ParentStatus) -> Result<(), String> {
    let mut keys = Vec::new();
    for (delivery, due) in runnable(status) {
        let body = seal(&delivery)?;
        let key = fingerprint(&body);
        // An unchanged sibling keeps its lease across a partial join.
        sqlx::query(
            "INSERT INTO cohesive_branch(repo,parent,identity,delivery,due_ms)
                    VALUES($1,$2,$3,$4,$5) ON CONFLICT (repo,parent,identity) DO NOTHING",
        )
        .bind(repo)
        .bind(&status.instance)
        .bind(&key)
        .bind(body)
        .bind(due)
        .execute(&mut *c)
        .await
        .map_err(db)?;
        keys.push(key);
    }
    sqlx::query(
        "DELETE FROM cohesive_branch WHERE repo=$1 AND parent=$2
                 AND NOT done AND NOT(identity=ANY($3))",
    )
    .bind(repo)
    .bind(&status.instance)
    .bind(keys)
    .execute(c)
    .await
    .map_err(db)?;
    Ok(())
}

async fn claim(
    pool: &PgPool,
    repo: &str,
    parent: &str,
    binding: &str,
    ms: i32,
) -> Result<Json, String> {
    if ms <= 0 {
        return Err("invalid lease duration".into());
    }
    let mut tx = pool.begin().await.map_err(db)?;
    let row: Option<(String, String, i64, String)> = sqlx::query_as(
        "WITH picked AS (
            SELECT parent,identity FROM cohesive_branch
            WHERE repo=$1 AND (parent=$2 OR $2='*') AND NOT done
            AND EXISTS (SELECT FROM cohesive_keyed WHERE repo=$1 AND binding=$3)
            AND (expires IS NULL OR expires<=statement_timestamp())
            AND (due_ms IS NULL OR due_ms<=floor(extract(epoch FROM statement_timestamp())*1000)::bigint)
            ORDER BY enqueued,parent,identity LIMIT 1 FOR UPDATE SKIP LOCKED)
         UPDATE cohesive_branch b SET fence=nextval('cohesive_keyed_fence'),
            expires=clock_timestamp()+$4::int*interval '1 millisecond'
         FROM picked WHERE b.repo=$1 AND b.parent=picked.parent AND b.identity=picked.identity
         RETURNING b.parent,b.identity,b.fence,b.delivery"
    )
    .bind(repo)
    .bind(parent)
    .bind(binding)
    .bind(ms)
    .fetch_optional(&mut *tx)
    .await
    .map_err(db)?;
    let Some((owner, key, fence, raw)) = row else {
        return Ok(Json::Null);
    };
    let delivery: Delivery = restore(raw.as_bytes())?;
    tx.commit().await.map_err(db)?;
    Ok(json!({"parent":owner,"key":key,"delivery":delivery,"run":fence}))
}

impl Runtime {
    /// Install the keyed workflow schema before admitting any instances.
    /// # Errors
    /// Returns a storage diagnostic if installation fails.
    pub async fn install_keyed(pool: &PgPool) -> Result<(), String> {
        sqlx::raw_sql(include_str!("postgres.sql"))
            .execute(pool)
            .await
            .map_err(db)?;
        Ok(())
    }

    /// Use a fresh bound runtime for each operation. Start, inspect, read,
    /// compact or deliver a registered signal. Claim with {"claim":lease_ms}
    /// and execute with {"run":fence}. Use parent "*" only to claim across
    /// all parents. A null claim means no matching ready branch.
    /// A parent with a keyed finalizer accepts {"cancel":capture} using
    /// the immutable capture from the first advance ticket.
    /// # Errors
    /// Rejects stale leases, conflicting observations, wrong bindings,
    /// invalid journals and database errors. Retry uncertain runs by fence.
    pub async fn resume_postgres(
        self,
        pool: &PgPool,
        repo: &str,
        parent: &str,
        input: &[u8],
    ) -> Result<Json, String> {
        if !valid_id(repo) || repo.len() > 128 {
            return Err("invalid repository ID".into());
        }
        let worker = decode_delivery::<Worker>(input);
        if parent != "*" || !matches!(worker, Ok(Some(Worker::Claim(_)))) {
            check_instance(parent)?;
        }
        let mut live = self.into_durable()?;
        let binding = fingerprint(
            &serde_json::to_string(&(&live.app.revision, &live.queries.pins))
                .map_err(|e| e.to_string())?,
        );
        let mut cancel_capture = None;
        let (fence, external) = match worker {
            Ok(Some(Worker::Cancel(capture))) => {
                cancel_capture = Some(capture);
                (None, None)
            }
            Ok(Some(Worker::Claim(ms))) => return claim(pool, repo, parent, &binding, ms).await,
            Ok(Some(Worker::Run(token))) => (Some(token), None),
            _ => {
                let d = decode_delivery::<Delivery>(input)?;
                if !matches!(
                    d,
                    None | Some(
                        Delivery::Start(_)
                            | Delivery::Read { .. }
                            | Delivery::Compact
                            | Delivery::Resume {
                                observation: Observation::Delivered { .. },
                                ..
                            }
                    )
                ) {
                    return Err("internal delivery requires a lease".into());
                }
                (None, d)
            }
        };
        // Pure branch computation may overlap. On a concurrent publication,
        // replay once under the repository lock to guarantee progress.
        for optimistic in [true, false] {
            let mut tx = pool.begin().await.map_err(db)?;
            if matches!(external, Some(Delivery::Start(_))) {
                sqlx::query(
                    "INSERT INTO cohesive_keyed(repo,binding) VALUES($1,$2) ON CONFLICT DO NOTHING",
                )
                .bind(repo)
                .bind(&binding)
                .execute(&mut *tx)
                .await
                .map_err(db)?;
            }
            let locked = fence.is_none() || !optimistic;
            let query = if locked {
                sqlx::query_as(
                    "SELECT version,history FROM cohesive_keyed WHERE repo=$1 AND binding=$2 FOR UPDATE",
                )
            } else {
                sqlx::query_as(
                    "SELECT version,history FROM cohesive_keyed WHERE repo=$1 AND binding=$2",
                )
            };
            let (version, raw): (i64, Option<String>) = query
                .bind(repo)
                .bind(&binding)
                .fetch_optional(&mut *tx)
                .await
                .map_err(db)?
                .ok_or("unknown repository or changed binding")?;
            let (stored, mut cancellations) = cancel::decode(raw)?;
            let mut delivery = external.clone();
            if let Some(token) = fence {
                let (body, done, now): (String, bool, i64) = sqlx::query_as(
                    "SELECT delivery,done,floor(extract(epoch FROM clock_timestamp())*1000)::bigint
                     FROM cohesive_branch WHERE repo=$1 AND parent=$2 AND fence=$3
                     AND (done OR expires>clock_timestamp())",
                )
                .bind(repo)
                .bind(parent)
                .bind(token)
                .fetch_optional(&mut *tx)
                .await
                .map_err(db)?
                .ok_or("stale branch lease")?;
                if !done {
                    let mut job: Delivery = restore(body.as_bytes())?;
                    if let Delivery::Resume {
                        observation: Observation::Clock(at),
                        ..
                    } = &mut job
                    {
                        if now < *at {
                            return Err("clock moved before deadline".into());
                        }
                        *at = now;
                    }
                    delivery = Some(job);
                }
            }
            let (mut status, update) = if let Some(receipt) = cancellations.get(parent) {
                if cancel_capture
                    .as_ref()
                    .is_some_and(|pin| pin != &receipt.capture)
                {
                    return Err("stale cancellation capture".into());
                }
                if matches!(delivery, Some(Delivery::Resume { .. })) {
                    // A previously committed signal may be retried after
                    // cancellation. Replay consumes only an exact duplicate.
                    let history = stored.ok_or("missing cancellation history")?;
                    let states = live.restore(&history, parent, &mut delivery).await?;
                    if delivery.is_some() {
                        return Err("parent cancelled".into());
                    }
                    let state = states.get(parent).ok_or("missing cancelled instance")?;
                    (state.status(parent, &live.app.revision)?, None)
                } else {
                    live.activate(parent, stored, delivery).await?
                }
            } else if let Some(capture) = &cancel_capture {
                let (reply, history, receipt) = live
                    .cancel(parent, capture, stored.ok_or("unknown parent")?)
                    .await?;
                cancellations.insert(parent.to_owned(), receipt);
                (reply, Some(history))
            } else {
                live.activate(parent, stored, delivery).await?
            };
            if !locked {
                let current: i64 = sqlx::query_scalar(
                    "SELECT version FROM cohesive_keyed WHERE repo=$1 FOR UPDATE",
                )
                .bind(repo)
                .fetch_one(&mut *tx)
                .await
                .map_err(db)?;
                if current != version {
                    tx.rollback().await.map_err(db)?;
                    live.stores = (0..live.app.roots.len())
                        .map(|i| Repository::new(live.app.root(i)))
                        .collect();
                    continue;
                }
            }
            let reply = if let Some(receipt) = cancellations.get(parent) {
                cancel::terminal(&mut status);
                let mut reply = json!(status);
                reply["cancellation"] = json!(receipt);
                reply
            } else {
                json!(status)
            };
            if let Some(history) = update {
                if let Some(token) = fence {
                    let n = sqlx::query(
                        "UPDATE cohesive_branch SET done=true,expires=NULL
                         WHERE repo=$1 AND parent=$2 AND fence=$3
                         AND NOT done AND expires>clock_timestamp()",
                    )
                    .bind(repo)
                    .bind(parent)
                    .bind(token)
                    .execute(&mut *tx)
                    .await
                    .map_err(db)?
                    .rows_affected();
                    if n != 1 {
                        return Err("stale branch lease".into());
                    }
                }
                sqlx::query("UPDATE cohesive_keyed SET version=version+1,history=$2 WHERE repo=$1")
                    .bind(repo)
                    .bind(cancel::encode(history, cancellations)?)
                    .execute(&mut *tx)
                    .await
                    .map_err(db)?;
                publish(&mut tx, repo, &status).await?;
            }
            tx.commit().await.map_err(db)?;
            return Ok(reply);
        }
        unreachable!("the locked attempt cannot conflict")
    }
}
