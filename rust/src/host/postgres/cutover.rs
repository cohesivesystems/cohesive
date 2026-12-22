//! Online first publication for a bounded set of ordered pages. PostgreSQL
//! owns admission, dirty epochs and the active reader. Only the latter is
//! cached, monotonically, so a serving host can lose its source connection.
mod elastic;

use super::changes::Consumer;
use super::{
    Application, Binding, Json, PostgresApplication, Result, Worker, database, infra, json,
};
use crate::plan::{
    application::{Action, HttpBinding, overlaps},
    query::tables::stored_text,
    valid_id,
    view::Projected,
};
use infra::PagePublication;
use sqlx::{Connection, PgConnection};
use std::{
    sync::{
        Arc, OnceLock,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};

// Two-int advisory keys are disjoint from the bigint entity locks. This
// database owns one publication. All page publishers and pause controls
// must use the same gate, including across independent host processes.
const PAGE_GATE: (i32, i32) = (i32::from_be_bytes(*b"COHE"), i32::from_be_bytes(*b"PAGE"));

async fn claim_publisher(db: &mut PgConnection) -> Result<bool> {
    sqlx::query_scalar("SELECT pg_try_advisory_lock($1,$2)")
        .bind(PAGE_GATE.0)
        .bind(PAGE_GATE.1)
        .fetch_one(db)
        .await
        .map_err(database)
}

// Controls must not spend a long publication pass blocked in one SQL
// statement. Between attempts release the connection and all locks.
// The successful transaction owns the gate through the control-row commit.
pub(super) async fn begin_control(
    pool: &sqlx::PgPool,
) -> Result<sqlx::Transaction<'static, sqlx::Postgres>> {
    loop {
        let mut tx = pool.begin().await.map_err(database)?;
        let claimed: bool = sqlx::query_scalar("SELECT pg_try_advisory_xact_lock($1,$2)")
            .bind(PAGE_GATE.0)
            .bind(PAGE_GATE.1)
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
        if claimed {
            return Ok(tx);
        }
        tx.rollback().await.map_err(database)?;
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
}

pub(super) struct Publication {
    pub(super) plan: PagePublication,
    port: u16,
    index: OnceLock<String>,
    active: AtomicBool,
    worker: OnceLock<Worker>,
    session: tokio::sync::Mutex<Option<PgConnection>>,
}

pub(super) fn validate(app: &Application, b: &mut Binding) -> Result<()> {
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
    {
        return Err("invalid page publication resource, labels or bound".into());
    }
    let path = &p.control;
    if !path
        .strip_prefix('/')
        .is_some_and(|s| s.split('/').all(valid_id))
        || app.routes.iter().any(|r| overlaps(&r.path, path, true))
        || b.backfill
            .as_ref()
            .is_some_and(|job| job.paths.iter().any(|r| overlaps(r, path, true)))
    {
        return Err("invalid or overlapping publication route".into());
    }
    let route = app
        .routes
        .iter()
        .find(|r| r.name == p.endpoint)
        .ok_or("missing publication endpoint")?;
    if !matches!(&route.binding,HttpBinding::View(view) if view.publishable())
        || !matches!(&app.ops[route.operation].action,Action::Catalog(q) if stored_text(q,&p.subject,&p.column))
        || !i
            .read_tables
            .iter()
            .flatten()
            .any(|t| t.subject == p.subject)
    {
        return Err("expected bounded flat ordered view over publication key source".into());
    }
    if let Some(pages) = &i.incremental_pages
        && let Action::Catalog(q) = &app.ops[route.operation].action
    {
        // The fallback impact map also covers unrelated read tables. Only a
        // real input of this query may delegate its invalidation to an inbox.
        for inbox in pages.inboxes.iter().flatten() {
            if !q.has_source(&inbox.subject) {
                return Err("page inbox requires a publication query input".into());
            }
        }
        b.page_impact = Some(q.page_impact(p, i.read_tables.as_deref().unwrap_or_default()));
    }
    Ok(())
}

impl Publication {
    pub(super) fn new(port: u16, plan: PagePublication) -> Self {
        Self {
            port,
            index: OnceLock::new(),
            plan,
            active: AtomicBool::new(false),
            worker: OnceLock::new(),
            session: Default::default(),
        }
    }

    fn index(&self) -> &str {
        self.index
            .get()
            .expect("generation resolved before serving")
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
        let (active, generation): (bool, String) = sqlx::query_as(
            "SELECT EXISTS(SELECT FROM cohesive.page_publication WHERE published>0),
             generation::text FROM cohesive.page_epoch",
        )
        .fetch_one(&host.pool)
        .await
        .map_err(database)?;
        // Stable across retries but distinct for every installation. A second
        // database cannot accidentally overwrite the current alias owner.
        if !valid_id(&generation) {
            return Err("invalid page generation".into());
        }
        let index = format!("{}-{generation}", self.plan.alias);
        if self.index.get_or_init(|| index.clone()) != &index {
            return Err("page generation changed".into());
        }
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
        host.poll_inboxes().await?;
        // A session lock must never escape to an unrelated pool borrower.
        // Failure or cancellation drops the private socket with its lock.
        let mut slot = self.session.lock().await;
        let mut db = match slot.take() {
            Some(db) => db,
            None => PgConnection::connect_with(&host.pool.connect_options())
                .await
                .map_err(database)?,
        };
        self.attempt(host, &mut db).await?;
        *slot = Some(db);
        Ok(())
    }

    async fn attempt(&self, host: &PostgresApplication, db: &mut PgConnection) -> Result<()> {
        let mut tx = db.begin().await.map_err(database)?;
        let selective = host
            .deployment
            .as_ref()
            .is_some_and(|b| b.page_impact.is_some());
        if selective && !host.acquire_consumer(&mut tx, Consumer::Pages).await? {
            tx.commit().await.map_err(database)?;
            return Ok(());
        }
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
            tx.commit().await.map_err(database)?;
            return Ok(());
        };
        if published > 0 {
            self.active.store(true, Ordering::Release);
        }
        if published == epoch {
            tx.commit().await.map_err(database)?;
            return Ok(());
        }
        // Hand off from the admission row to the session gate before
        // releasing either row lock. Never wait here against a pause.
        if !claim_publisher(&mut tx).await? {
            tx.commit().await.map_err(database)?;
            return Ok(());
        }
        // Count even clean and retired keys against the deployment budget.
        // The initial publication and broad invalidations still visit all keys.
        let limit = self.plan.max_keys as i64 + 1;
        let keys: Vec<(String, bool)> = if selective {
            sqlx::query_as(
                "SELECT key, $2::bigint=0 OR full_since>$2 OR dirty>$2 FROM cohesive.page_keys
                 CROSS JOIN cohesive.page_epoch ORDER BY key LIMIT $1",
            )
            .bind(limit)
            .bind(published)
        } else {
            sqlx::query_as("SELECT key,true FROM cohesive.page_keys ORDER BY key LIMIT $1")
                .bind(limit)
        }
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
        let attempt: i64 = sqlx::query_scalar("SELECT nextval('cohesive.page_attempt')")
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
        tx.commit().await.map_err(database)?;
        if published == 0 && !self.bound().await? {
            self.ensure().await?;
        }
        for (key, dirty) in keys {
            if !dirty {
                continue;
            }
            elastic::check_key(&key)?;
            let rows = host
                .acquire_rows_in(
                    route.operation,
                    query,
                    view.arguments(key.clone()),
                    Some(&mut *db),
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
        self.checkpoint(db, published, epoch).await?;
        let released: bool = sqlx::query_scalar("SELECT pg_advisory_unlock($1,$2)")
            .bind(PAGE_GATE.0)
            .bind(PAGE_GATE.1)
            .fetch_one(db)
            .await
            .map_err(database)?;
        if !released {
            return Err("page publisher lost its PostgreSQL session".into());
        }
        Ok(())
    }

    async fn checkpoint(&self, db: &mut PgConnection, published: i64, epoch: i64) -> Result<()> {
        let mut tx = db.begin().await.map_err(database)?;
        // Fence writers only for the closing check and initial alias promotion.
        // An ambiguous remote acknowledgement leaves the PG checkpoint behind.
        let now: i64 = sqlx::query_scalar("SELECT epoch FROM cohesive.page_epoch FOR UPDATE")
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
        if now != epoch {
            return tx.rollback().await.map_err(database);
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

impl PostgresApplication {
    /// Refuse startup after a source table has been replaced without
    /// reinstalling capture, or if an operator disabled a required trigger.
    pub(super) async fn verify_capture(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    ) -> Result<()> {
        let Some(target) = &self.cutover else {
            return Ok(());
        };
        let tables = self
            .deployment
            .as_ref()
            .and_then(|d| d.infrastructure.read_tables.as_ref())
            .ok_or("missing page inputs")?;
        let sources = std::iter::once(("cohesive", "entities", false)).chain(
            tables
                .iter()
                .map(|t| ("public", t.table.as_str(), t.subject == target.plan.subject)),
        );
        // pg_trigger.tgtype combines ROW=1, INSERT=4, DELETE=8, UPDATE=16,
        // TRUNCATE=32. Match exact AFTER triggers and their key argument.
        for (schema, name, enroll) in sources {
            let route = self
                .deployment
                .as_ref()
                .and_then(|b| b.page_impact.as_ref())
                .and_then(|routes| routes.get(name))
                .filter(|r| {
                    schema == "public" && !matches!(r, crate::plan::query::impact::Impact::All)
                });
            let inbox = schema == "public"
                && self
                    .deployment
                    .as_ref()
                    .is_some_and(|b| b.retained.has_inbox(name));
            let trigger = if route.is_some() {
                "cohesive.invalidate_related_pages()"
            } else {
                "cohesive.invalidate_pages()"
            };
            let valid: bool = sqlx::query_scalar(
                "SELECT count(*)=CASE WHEN $3 THEN 3 ELSE 2 END - ($7::boolean)::int
                 FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
                 JOIN pg_namespace n ON n.oid=c.relnamespace
                 WHERE n.nspname=$1 AND c.relname=$2 AND c.relkind='r' AND c.relpersistence='p'
                   AND t.tgenabled IN ('O','A') AND t.tgqual IS NULL
                   AND (NOT $7 OR NOT EXISTS (
                       SELECT FROM pg_trigger duplicate WHERE duplicate.tgrelid=c.oid
                       AND duplicate.tgname='cohesive_invalidate'))
                   AND ((NOT $7 AND t.tgname='cohesive_invalidate' AND t.tgtype=29
                        AND t.tgfoid=to_regprocedure($5) AND t.tgargs=CASE WHEN $6::jsonb IS NULL
                        THEN ''::bytea ELSE convert_to($6::jsonb::text,'UTF8')||decode('00','hex') END)
                    OR (t.tgname='cohesive_truncated' AND t.tgtype=32
                        AND t.tgfoid='cohesive.invalidate_pages()'::regprocedure)
                    OR ($3 AND t.tgname='cohesive_enroll' AND t.tgtype=21 AND
                        t.tgfoid='cohesive.enroll_page()'::regprocedure AND
                        t.tgargs=convert_to($4,'UTF8')||decode('00','hex')))",
            )
            .bind(schema)
            .bind(name)
            .bind(enroll)
            .bind(&target.plan.column)
            .bind(trigger)
            .bind(route.map(|r| json!(r)))
            .bind(inbox)
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
            if !valid {
                return Err(format!("missing page capture on {schema}.{name}"));
            }
        }
        Ok(())
    }
}

#[tokio::test]
#[ignore = "requires disposable PostgreSQL from fulfillment/remainder.py"]
async fn live_page_gate() {
    let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
    let mut publisher = super::synchronous_connection(&url).await.unwrap();
    let mut peer = super::synchronous_connection(&url).await.unwrap();
    let mut admission = publisher.begin().await.unwrap();
    let pid: i32 = sqlx::query_scalar("SELECT pg_backend_pid()")
        .fetch_one(&mut *admission)
        .await
        .unwrap();
    assert!(claim_publisher(&mut admission).await.unwrap());
    admission.commit().await.unwrap();

    // During remote delivery the publisher is idle outside a transaction.
    let idle: bool =
        sqlx::query_scalar("SELECT xact_start IS NULL FROM pg_stat_activity WHERE pid=$1")
            .bind(pid)
            .fetch_one(&mut peer)
            .await
            .unwrap();
    assert!(idle);
    assert!(!claim_publisher(&mut peer).await.unwrap());
    // A delivery longer than the SQL timeout must not fail the control or
    // monopolize the single connection while the publisher has the gate.
    let options = super::postgres_options(&url)
        .unwrap()
        .options([("statement_timeout", "100")]);
    let pool = sqlx::postgres::PgPoolOptions::new()
        .max_connections(1)
        .connect_with(options)
        .await
        .unwrap();
    let waiting = begin_control(&pool);
    tokio::pin!(waiting);
    assert!(
        tokio::time::timeout(Duration::from_millis(250), &mut waiting)
            .await
            .is_err()
    );
    tokio::select! {
        _ = &mut waiting => panic!("control crossed the active publisher"),
        result = sqlx::query("SELECT 1").execute(&pool) => { result.unwrap(); }
    }
    // Closing the private session releases the gate. The successful
    // control then excludes other publishers until its own commit.
    drop(publisher);
    let pause = tokio::time::timeout(Duration::from_secs(5), waiting)
        .await
        .unwrap()
        .unwrap();
    assert!(!claim_publisher(&mut peer).await.unwrap());
    pause.commit().await.unwrap();
    assert!(claim_publisher(&mut peer).await.unwrap());
}
