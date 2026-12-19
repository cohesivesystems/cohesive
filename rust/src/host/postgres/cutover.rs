//! Online first publication for a bounded set of ordered pages. PostgreSQL
//! owns admission, dirty epochs and the active reader. Only the latter is
//! cached, monotonically, so a serving host can lose its source connection.
mod elastic;

use super::{
    Application, Binding, Json, PostgresApplication, Result, Worker, database, infra, json,
};
use crate::plan::{
    application::{Action, HttpBinding, overlaps},
    query::tables::page_source,
    valid_id,
    view::Projected,
};
use infra::PagePublication;
use std::{
    sync::{
        Arc, OnceLock,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};

pub(super) struct Publication {
    pub(super) plan: PagePublication,
    port: u16,
    index: String,
    active: AtomicBool,
    worker: OnceLock<Worker>,
}

pub(super) fn validate(app: &Application, b: &Binding) -> Result<()> {
    let i = &b.infrastructure;
    let Some(p) = &i.page_publication else {
        return Ok(());
    };
    if i.resources.len() != 1
        || b.primary.durability != infra::Durability::Synchronous
        || !valid_id(&p.connection)
        || b.primary.connection == p.connection
        || !valid_id(&p.alias)
        || !p.alias.as_bytes()[0].is_ascii_alphanumeric()
        || p.alias.len() > 200
        || p.alias.bytes().any(|c| c.is_ascii_uppercase())
        || p.items.is_empty()
        || p.items == p.column
        || !(1..=1024).contains(&p.max_keys)
        || !p
            .control
            .strip_prefix('/')
            .is_some_and(|s| s.split('/').all(valid_id))
        || app
            .routes
            .iter()
            .any(|r| overlaps(&r.path, &p.control, true))
        || b.backfill
            .as_ref()
            .is_some_and(|job| job.paths.iter().any(|r| overlaps(r, &p.control, true)))
    {
        return Err("invalid page publication resource, labels, bound or control".into());
    }
    let route = app
        .routes
        .iter()
        .find(|r| r.name == p.endpoint)
        .ok_or("missing publication endpoint")?;
    if !matches!(&route.binding,HttpBinding::View(view) if view.publishable())
        || !matches!(&app.ops[route.operation].action,Action::Catalog(q) if page_source(q,p))
        || !i
            .read_tables
            .iter()
            .flatten()
            .any(|t| t.subject == p.subject)
    {
        return Err("expected bounded flat ordered view over publication key source".into());
    }
    Ok(())
}

impl Publication {
    pub(super) fn new(port: u16, plan: PagePublication) -> Self {
        Self {
            port,
            index: format!("{}-g1", plan.alias),
            plan,
            active: AtomicBool::new(false),
            worker: OnceLock::new(),
        }
    }

    pub(super) fn active(&self) -> bool {
        self.active.load(Ordering::Acquire)
    }

    pub(super) async fn begin(&self, host: &PostgresApplication) -> Result<()> {
        sqlx::query(
            "INSERT INTO cohesive.page_publication(singleton) VALUES(true) ON CONFLICT DO NOTHING",
        )
        .execute(&host.pool)
        .await
        .map_err(database)?;
        Ok(())
    }

    /// Recover the reader before opening the listener. A missing index after
    /// activation is an error, never permission to serve the source again.
    pub(super) async fn start(&self, host: &Arc<PostgresApplication>) -> Result<()> {
        let active: bool = sqlx::query_scalar(
            "SELECT EXISTS(SELECT FROM cohesive.page_publication WHERE published>0)",
        )
        .fetch_one(&host.pool)
        .await
        .map_err(database)?;
        if active {
            if !self.bound().await? {
                return Err("published alias missing".into());
            }
            self.active.store(true, Ordering::Release);
        }
        self.worker.get_or_init(|| {
            let weak = Arc::downgrade(host);
            Worker(tokio::spawn(async move {
                while let Some(host) = weak.upgrade() {
                    let Some(worker) = &host.cutover else { break };
                    if let Err(reason) = worker.tick(&host).await {
                        eprintln!("page publication retry: {reason}");
                    }
                    drop(host);
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
            }))
        });
        Ok(())
    }

    async fn tick(&self, host: &PostgresApplication) -> Result<()> {
        let mut tx = host.pool.begin().await.map_err(database)?;
        // Serialize publishers separately from writers. Each complete page
        // uses one catalog snapshot. A concurrent commit invalidates this pass.
        let Some((published, epoch)) = sqlx::query_as::<_, (i64, i64)>(
            "SELECT published,epoch FROM cohesive.page_publication p CROSS JOIN cohesive.page_epoch
             FOR UPDATE OF p SKIP LOCKED",
        )
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?
        else {
            return Ok(());
        };
        if published > 0 {
            self.active.store(true, Ordering::Release);
        }
        if published == epoch {
            return Ok(());
        }
        let keys = sqlx::query_scalar::<_, String>(
            "SELECT key FROM cohesive.page_keys ORDER BY key LIMIT $1",
        )
        .bind(self.plan.max_keys as i64 + 1)
        .fetch_all(&mut *tx)
        .await
        .map_err(database)?;
        if keys.len() as u64 > self.plan.max_keys {
            return Err("page key budget exceeded".into());
        }
        let route = host
            .app
            .routes
            .iter()
            .find(|r| r.name == self.plan.endpoint)
            .ok_or("missing page route")?;
        let HttpBinding::View(view) = &route.binding else {
            return Err("expected page view".into());
        };
        let Action::Catalog(query) = &host.app.ops[route.operation].action else {
            return Err("expected page query".into());
        };
        if published == 0 {
            self.ensure().await?;
        }
        let attempt: i64 = sqlx::query_scalar("SELECT nextval('cohesive.page_attempt')")
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
        for key in keys {
            elastic::check_key(&key)?;
            let rows = host
                .acquire_rows_in(
                    route.operation,
                    query,
                    view.arguments(key.clone()),
                    Some(&mut tx),
                )
                .await?;
            let Projected::Body(body) = view.project(rows)? else {
                return Err("missing or oversized page".into());
            };
            if super::http::encoding::web(&body).len() as u64 > view.max_bytes {
                return Err("page byte budget exceeded".into());
            }
            self.replace(&key, body, attempt).await?;
        }
        // Fence writers only for the closing check and initial alias promotion.
        // An ambiguous remote acknowledgement leaves the PG checkpoint behind.
        let now: i64 = sqlx::query_scalar("SELECT epoch FROM cohesive.page_epoch FOR UPDATE")
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
        if now != epoch {
            return Ok(());
        }
        if published == 0 {
            self.promote().await?;
        }
        sqlx::query("UPDATE cohesive.page_publication SET published=$1")
            .bind(epoch)
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        tx.commit().await.map_err(database)?;
        self.active.store(true, Ordering::Release);
        Ok(())
    }
}
