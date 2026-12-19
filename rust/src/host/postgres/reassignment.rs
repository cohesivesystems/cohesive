//! The source transaction captures facts. Independent consumers checkpoint
//! complete page replacements and durable review membership respectively.
use super::{
    Application, Binding, Json, PostgresApplication, Result, Worker, database, infra, json,
};
use crate::plan::{application::Action, query::tables::page_source, valid_id};
use infra::Reassignment;
use std::{collections::BTreeSet, sync::Arc, time::Duration};

#[derive(Clone, Copy)]
pub(super) enum Consumer {
    Pages,
    Reviews,
}

impl Consumer {
    fn name(self) -> &'static str {
        match self {
            Self::Pages => "pages",
            Self::Reviews => "reviews",
        }
    }

    /// Keep the lock through commit, including any remote acknowledgements.
    /// A pause waits on this same row without blocking the other consumer.
    pub(super) async fn acquire(
        self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    ) -> Result<bool> {
        sqlx::query_scalar(
            "SELECT NOT paused FROM cohesive.consumer_control WHERE consumer=$1 FOR UPDATE",
        )
        .bind(self.name())
        .fetch_one(&mut **tx)
        .await
        .map_err(database)
    }
}

#[derive(Clone, Copy)]
pub(super) enum Control {
    Read,
    Replay,
    Pause(Consumer),
    Resume(Consumer),
}

pub(super) fn routes(r: &Reassignment) -> [(String, Control); 6] {
    use Consumer::{Pages, Reviews};
    use Control::*;
    [
        (r.reviews.clone(), Read),
        (format!("{}/pause", r.review_control), Pause(Reviews)),
        (format!("{}/resume", r.review_control), Resume(Reviews)),
        (format!("{}/replay", r.review_control), Replay),
        (format!("{}/pause", r.page_control), Pause(Pages)),
        (format!("{}/resume", r.page_control), Resume(Pages)),
    ]
}

/// Check the child edge independently of the Lean producer. The author
/// certifies that this edge covers all child contributions to the page.
pub(super) fn validate(app: &Application, b: &Binding, r: &Reassignment) -> Result<()> {
    let i = &b.infrastructure;
    let p = i
        .page_publication
        .as_ref()
        .ok_or("reassignment requires page publication")?;
    let tables = i.read_tables.as_deref().unwrap_or_default();
    let child = tables
        .iter()
        .find(|t| t.subject == r.subject)
        .ok_or("missing reassignment child")?;
    let parent = tables
        .iter()
        .find(|t| t.subject == r.parent)
        .ok_or("missing reassignment parent")?;
    let labels = ["id", &r.key_label, &r.previous_label, &r.current_label];
    if !labels.iter().all(|n| valid_id(n))
        || labels.into_iter().collect::<BTreeSet<_>>().len() != labels.len()
    {
        return Err("invalid or duplicate reassignment labels".into());
    }
    if r.parent != p.subject || r.column == r.key || child.table == parent.table
        || tables.iter().filter(|t| t.table == child.table).count() != 1
        || child.keys != std::slice::from_ref(&r.key)
        || parent.keys != std::slice::from_ref(&r.parent_key)
        || !app.routes.iter().any(|route| route.name == p.endpoint &&
            matches!(&app.ops[route.operation].action, Action::Catalog(q) if page_source(q,&r.subject,&r.column)))
    {
        return Err("expected single-key reassignment inputs and stored text parent reference".into());
    }
    Ok(())
}

impl PostgresApplication {
    pub(super) fn reassignment(&self) -> Option<&Reassignment> {
        self.deployment
            .as_ref()?
            .infrastructure
            .reassignment
            .as_ref()
    }

    pub(super) fn start_reviews(self: &Arc<Self>) {
        if self.reassignment().is_none() {
            return;
        }
        self.review_worker.get_or_init(|| {
            let weak = Arc::downgrade(self);
            Worker(tokio::spawn(async move {
                while let Some(host) = weak.upgrade() {
                    match host.deliver_reviews().await {
                        Ok(true) => continue,
                        Ok(false) => (),
                        Err(reason) => eprintln!("review delivery retry: {reason}"),
                    }
                    drop(host);
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
            }))
        });
    }

    /// A failed commit restores the pending batch. Replay conflicts affect
    /// the insert count, so use the number dequeued to decide when to sleep.
    async fn deliver_reviews(&self) -> Result<bool> {
        const BATCH: i64 = 64;
        let mut tx = self.pool.begin().await.map_err(database)?;
        if !Consumer::Reviews.acquire(&mut tx).await? {
            return Ok(false);
        }
        let delivered: i64 = sqlx::query_scalar(
            "WITH batch AS (
                DELETE FROM cohesive.review_pending WHERE id IN
                    (SELECT id FROM cohesive.review_pending ORDER BY id LIMIT $1)
                RETURNING id
             ), receipts AS (
                INSERT INTO cohesive.reviews SELECT id FROM batch ON CONFLICT DO NOTHING
             ) SELECT count(*) FROM batch",
        )
        .bind(BATCH)
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        tx.commit().await.map_err(database)?;
        Ok(delivered == BATCH)
    }

    pub(super) async fn consumer_control(&self, op: Control) -> Result<Json> {
        let r = self.reassignment().ok_or("missing reassignment contract")?;
        match op {
            Control::Read => {
                let rows: Vec<(i64, String, String, String)> = sqlx::query_as(
                    "SELECT id,subject,previous_parent,current_parent FROM cohesive.moves
                     JOIN cohesive.reviews USING(id) ORDER BY id",
                )
                .fetch_all(&self.pool)
                .await
                .map_err(database)?;
                return Ok(Json::Array(rows.into_iter().map(|(id,key,previous,current)| json!({
                    "id":id.to_string(), (&r.key_label):key, (&r.previous_label):previous,
                    (&r.current_label):current
                })).collect()));
            }
            Control::Replay => {
                sqlx::query(
                    "INSERT INTO cohesive.review_pending SELECT id FROM cohesive.moves
                             ORDER BY id ON CONFLICT DO NOTHING",
                )
                .execute(&self.pool)
                .await
                .map_err(database)?;
            }
            Control::Pause(c) | Control::Resume(c) => {
                sqlx::query("UPDATE cohesive.consumer_control SET paused=$2 WHERE consumer=$1 RETURNING consumer")
                    .bind(c.name()).bind(matches!(op, Control::Pause(_)))
                    .fetch_one(&self.pool).await.map_err(database)?;
            }
        }
        Ok(Json::Null)
    }
}
