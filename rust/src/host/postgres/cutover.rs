//! Online first publication for a bounded set of keyed relational results. PostgreSQL
//! owns admission, dirty epochs and the active reader. Only the latter is
//! cached, monotonically, so a serving host can lose its source connection.
mod elastic;

use super::changes::Consumer;
use super::{
    Application, Binding, Json, PostgresApplication, Result, Worker, database, infra, json,
};
use crate::plan::publication::PagePublication;
use crate::plan::{application::overlaps, query::tables::validate_keys, valid_id};
use crate::{PageBatch, PageCommit, PageSchedule};
use sqlx::{Connection, PgConnection};

use std::{
    sync::{
        Arc, OnceLock,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};

// Two-int advisory keys are disjoint from bigint entity locks. The original
// singleton and pause controls share the base gate. Named publications use
// separate gates derived from their pinned slots across processes.
const PAGE_GATE: (i32, i32) = (i32::from_be_bytes(*b"COHE"), i32::from_be_bytes(*b"PAGE"));

async fn claim_publisher(db: &mut PgConnection, gate: i32) -> Result<bool> {
    sqlx::query_scalar("SELECT pg_try_advisory_lock($1,$2)")
        .bind(PAGE_GATE.0)
        .bind(gate)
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
    pub(super) scope: Option<i32>,
    port: u16,
    index: OnceLock<String>,
    active: AtomicBool,
    worker: OnceLock<Worker>,
    session: tokio::sync::Mutex<Option<PgConnection>>,
}

pub(super) fn validate(app: &Application, b: &mut Binding) -> Result<()> {
    let i = &b.infrastructure;
    let grouped = i.keyed_publications.is_some();
    if i.keyed_publications.as_ref().is_some_and(|list| {
        !(1..=infra::KEYED_PUBLICATION_LIMIT).contains(&list.len())
            || i.page_publication.is_some()
            || i.incremental_pages.is_some()
    }) {
        return Err(
            "invalid publication count or incompatible singleton or selective capture".into(),
        );
    }
    let mut prior = None;
    let mut labels = std::collections::BTreeSet::new();
    for p in i.pages() {
        if grouped {
            let id = p
                .computation
                .as_ref()
                .ok_or("missing named materialization")?
                .target
                .id();
            if prior.is_some_and(|last| last >= id) {
                return Err("expected distinct materializations in canonical order".into());
            }
            prior = Some(id);
        } else if p.key_fields.is_some() {
            return Err("projected keys require keyedPublications".into());
        }
        if !labels.insert(("alias", &p.alias))
            || p.endpoint
                .as_ref()
                .is_some_and(|v| !labels.insert(("reader", v)))
            || p.control
                .as_ref()
                .is_some_and(|v| !labels.insert(("control", v)))
        {
            return Err("duplicate publication alias, reader or control".into());
        }
        if !b.local_capture()
            || i.resources.iter().any(
                |r| matches!(r, infra::Resource::Projection(db) if db.connection == p.connection),
            )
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
        if p.control.is_none() && p.computation.is_none() {
            return Err("legacy publication requires control".into());
        }
        if let Some(path) = &p.control
            && (!path
                .strip_prefix('/')
                .is_some_and(|s| s.split('/').all(valid_id))
                || app.routes.iter().any(|r| overlaps(&r.path, path, true))
                || b.backfill
                    .as_ref()
                    .is_some_and(|job| job.paths.iter().any(|r| overlaps(r, path, true))))
        {
            return Err("invalid or overlapping publication route".into());
        }
        let (operation, keyed) = crate::KeyedEvaluator::link(app, p)?;
        let q = &keyed.query;
        let table = i
            .read_tables
            .iter()
            .flatten()
            .find(|t| t.subject == p.subject)
            .ok_or("missing publication source table")?;
        validate_keys(q, p, table)?;
        if let Some(pages) = &i.incremental_pages {
            // The fallback impact map also covers unrelated read tables. Only a
            // real input of this query may delegate its invalidation to an inbox.
            for inbox in pages.inboxes.iter().flatten() {
                if !q.has_source(&inbox.subject) {
                    return Err("page inbox requires a publication query input".into());
                }
            }
            b.entity_impact =
                Some(q.entity_impact(p, i.read_tables.as_deref().unwrap_or_default()));
            b.page_impact = Some(q.page_impact(p, i.read_tables.as_deref().unwrap_or_default()));
        }
        b.keyed.push((operation, keyed));
    }
    Ok(())
}

// The exact trigger argument is derived again at startup. Never accept an
// operator-supplied subset of the columns the reader will observe.
fn observed_route(app: &Application, binding: &Binding, name: &str) -> Result<Option<String>> {
    use crate::plan::query::{impact::Impact, tables::observed_fields};
    let Some(route) = binding
        .page_impact
        .as_ref()
        .and_then(|routes| routes.get(name))
    else {
        return Ok(None);
    };
    if matches!(route, Impact::All) || binding.retained.has_inbox(name) {
        return Ok(None);
    }
    let table = binding
        .infrastructure
        .read_tables
        .iter()
        .flatten()
        .find(|t| t.table == name)
        .ok_or("missing page source")?;
    let mut input = json!(route);
    input["fields"] = json!(observed_fields(app, table)?);
    if let Some(scale) = &table.scaled {
        input["scaled"] = json!(scale);
    }
    Ok(Some(input.to_string()))
}

pub(super) fn capture_sql(app: &Application, binding: &Binding) -> Result<String> {
    let mut sql = include_str!("impact.sql").to_owned();
    let routes = binding
        .page_impact
        .as_ref()
        .ok_or("missing page impact plan")?;
    sql.push_str(include_str!("transition.sql"));
    let mut install = |table: &str, argument: &str| {
        let literal = super::literal(argument);
        for (suffix, event, images) in [
            ("_insert", "INSERT", "NEW TABLE AS new_rows"),
            ("", "UPDATE", "OLD TABLE AS old_rows NEW TABLE AS new_rows"),
            ("_delete", "DELETE", "OLD TABLE AS old_rows"),
        ] {
            sql.push_str(&format!(
                "
                CREATE OR REPLACE TRIGGER cohesive_invalidate{suffix}
                AFTER {event} ON {table} REFERENCING {images} FOR EACH STATEMENT
                EXECUTE FUNCTION cohesive.invalidate_page_set({literal});"
            ));
        }
    };
    if let Some(ledger) = &binding.entity_impact {
        install("cohesive.entities", &json!(ledger).to_string());
    }
    for name in routes.keys() {
        if let Some(argument) = observed_route(app, binding, name)? {
            let table = crate::sql::Dialect::Postgres
                .ddl_name(name)
                .map_err(|e| e.to_string())?;
            install(&format!("public.{table}"), &argument);
        }
    }
    Ok(sql)
}

impl Publication {
    pub(super) fn new(port: u16, plan: PagePublication, scope: Option<i32>) -> Self {
        Self {
            scope,
            port,
            index: OnceLock::new(),
            plan,
            active: AtomicBool::new(false),
            worker: OnceLock::new(),
            session: Default::default(),
        }
    }

    fn gate(&self) -> i32 {
        PAGE_GATE.1 + self.scope.map_or(0, |slot| slot + 1)
    }

    fn slot(&self) -> usize {
        self.scope.unwrap_or_default() as usize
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
        match self.scope {
            Some(slot) => sqlx::query("UPDATE cohesive.keyed_state SET published=0 WHERE slot=$1 AND published IS NULL").bind(slot),
            None => sqlx::query("INSERT INTO cohesive.page_publication(singleton) VALUES(true) ON CONFLICT DO NOTHING"),
        }
        .execute(&host.pool)
        .await
        .map_err(database)?;
        Ok(())
    }

    /// Recover the reader before opening the listener. A missing index after
    /// activation is an error, never permission to serve the source again.
    pub(super) async fn start(&self, host: &Arc<PostgresApplication>) -> Result<()> {
        let (active, generation): (bool, String) = match self.scope {
            Some(slot) => sqlx::query_as("SELECT COALESCE(published>0,false),generation::text FROM cohesive.keyed_state WHERE slot=$1").bind(slot),
            None => sqlx::query_as("SELECT EXISTS(SELECT FROM cohesive.page_publication WHERE published>0),
                generation::text FROM cohesive.page_epoch"),
        }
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
            let slot = self.slot();
            Worker(tokio::spawn(async move {
                while let Some(host) = weak.upgrade() {
                    if let Err(reason) = Self::tick(host, slot).await {
                        eprintln!("publication slot {slot} retry: {reason}");
                    }
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
            }))
        });
        Ok(())
    }

    async fn tick(host: Arc<PostgresApplication>, slot: usize) -> Result<()> {
        host.poll_inboxes().await?;
        PageSchedule::one()
            .run(move || {
                let host = Arc::clone(&host);
                async move {
                    let publication = host.cutover.get(slot).ok_or("missing page publication")?;
                    // Keep this session out of the general pool. On cancellation or any
                    // failed attempt, drop the socket and its session lock together.
                    let mut slot = publication.session.lock().await;
                    let mut db = match slot.take() {
                        Some(db) => db,
                        None => PgConnection::connect_with(&host.pool.connect_options())
                            .await
                            .map_err(database)?,
                    };
                    let result = publication.attempt(&host, &mut db).await?;
                    *slot = Some(db);
                    Ok::<_, String>(result)
                }
            })
            .await?;
        Ok(())
    }

    async fn attempt(
        &self,
        host: &PostgresApplication,
        db: &mut PgConnection,
    ) -> Result<Option<PageCommit>> {
        let mut tx = db.begin().await.map_err(database)?;
        let selective = host
            .deployment
            .as_ref()
            .is_some_and(|b| b.page_impact.is_some());
        if selective && !host.acquire_consumer(&mut tx, Consumer::Pages).await? {
            tx.commit().await.map_err(database)?;
            return Ok(None);
        }
        // Serialize publishers separately from writers. Each complete page
        // uses one catalog snapshot. A concurrent commit invalidates this pass.
        let claim = match self.scope {
            Some(slot) => sqlx::query_as::<_, (i64,i64)>("SELECT published,epoch FROM cohesive.keyed_state
                WHERE slot=$1 AND published IS NOT NULL FOR UPDATE SKIP LOCKED").bind(slot),
            None => sqlx::query_as("SELECT published,epoch FROM cohesive.page_publication p CROSS JOIN cohesive.page_epoch
                FOR UPDATE OF p SKIP LOCKED"),
        };
        let Some((published, epoch)) = claim.fetch_optional(&mut *tx).await.map_err(database)?
        else {
            tx.commit().await.map_err(database)?;
            return Ok(None);
        };
        if published > 0 {
            self.active.store(true, Ordering::Release);
        }
        if published == epoch {
            tx.commit().await.map_err(database)?;
            return Ok(None);
        }
        // Hand off from the admission row to the session gate before
        // releasing either row lock. Never wait here against a pause.
        if !claim_publisher(&mut tx, self.gate()).await? {
            tx.commit().await.map_err(database)?;
            return Ok(None);
        }
        // Count even clean and retired keys against the deployment budget.
        // The initial publication and broad invalidations still visit all keys.
        let limit = self.plan.max_keys as i64 + 1;
        let keys: Vec<(String, bool)> = if let Some(slot) = self.scope {
            sqlx::query_as(
                "SELECT key,true FROM cohesive.keyed_inputs WHERE slot=$1 ORDER BY key LIMIT $2",
            )
            .bind(slot)
            .bind(limit)
        } else if selective {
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
        let (operation, keyed) = host
            .deployment
            .as_ref()
            .and_then(|b| b.keyed.get(self.slot()))
            .ok_or("missing keyed computation")?;
        let attempt: i64 = sqlx::query_scalar("SELECT nextval('cohesive.page_attempt')")
            .fetch_one(&mut *tx)
            .await
            .map_err(database)?;
        let batch = PageBatch {
            keys,
            limit: self.plan.max_keys,
            initial: published == 0,
            version: attempt,
        };
        tx.commit().await.map_err(database)?;
        // Each page is one committed catalog statement. A changed epoch
        // invalidates the pass. No transaction spans bulk HTTP delivery.
        let result = batch
            .deliver(
                self,
                &mut *db,
                |session, key| async move {
                    let rows = host
                        .acquire_rows_in(
                            *operation,
                            &keyed.query,
                            if self.plan.key_fields.is_some() {
                                keyed.key_row(
                                    host.partition(),
                                    serde_json::from_str(&key)
                                        .map_err(|e| format!("invalid stored key: {e}"))?,
                                )?
                            } else {
                                crate::KeyedEvaluator::arguments(key)
                            },
                            Some(&mut *session),
                        )
                        .await?;
                    let (body, max_bytes) = keyed.result(rows)?;
                    if crate::host::encoding::web(&body).len() as u64 > max_bytes {
                        return Err("page byte budget exceeded".into());
                    }
                    Ok((session, body))
                },
                |session| async move {
                    let mut tx = session.begin().await.map_err(database)?;
                    // Hold the closing fence through initial alias promotion and checkpoint.
                    let now: i64 = match self.scope {
                        Some(slot) => sqlx::query_scalar(
                            "SELECT epoch FROM cohesive.keyed_state WHERE slot=$1 FOR UPDATE",
                        )
                        .bind(slot),
                        None => {
                            sqlx::query_scalar("SELECT epoch FROM cohesive.page_epoch FOR UPDATE")
                        }
                    }
                    .fetch_one(&mut *tx)
                    .await
                    .map_err(database)?;
                    Ok((now == epoch).then_some(tx))
                },
                |mut tx| async move {
                    match self.scope {
                        Some(slot) => sqlx::query(
                            "UPDATE cohesive.keyed_state SET published=$1 WHERE slot=$2",
                        )
                        .bind(epoch)
                        .bind(slot),
                        None => sqlx::query("UPDATE cohesive.page_publication SET published=$1")
                            .bind(epoch),
                    }
                    .execute(&mut *tx)
                    .await
                    .map_err(database)?;
                    tx.commit().await.map_err(database)?;
                    self.active.store(true, Ordering::Release);
                    Ok(())
                },
            )
            .await?;
        let released: bool = sqlx::query_scalar("SELECT pg_advisory_unlock($1,$2)")
            .bind(PAGE_GATE.0)
            .bind(self.gate())
            .fetch_one(db)
            .await
            .map_err(database)?;
        if !released {
            return Err("page publisher lost its PostgreSQL session".into());
        }
        Ok(Some(result))
    }
}

impl PostgresApplication {
    /// Start or resume all keyed publications without mounting a router, including
    /// those with explicit controls. Repeated calls reuse each worker. Drop the
    /// host to release the workers. A retry may follow a partially successful start.
    /// # Errors
    /// Fails on absent publication, incompatible installation or storage failure.
    pub async fn start_keyed(self: &Arc<Self>) -> Result<()> {
        if self.cutover.is_empty() {
            return Err("missing keyed publication".into());
        }
        self.verify().await?;
        self.start_publications().await?;
        for publication in &self.cutover {
            if publication.plan.control.is_some() {
                publication.begin(self).await?;
            }
        }
        Ok(())
    }

    pub(super) async fn start_publications(self: &Arc<Self>) -> Result<()> {
        for publication in &self.cutover {
            publication.start(self).await?;
            if publication.plan.control.is_none() {
                publication.begin(self).await?;
            }
        }
        Ok(())
    }

    /// Refuse startup after a source table has been replaced without
    /// reinstalling capture, or if an operator disabled a required trigger.
    pub(super) async fn verify_capture(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
    ) -> Result<()> {
        let Some(target) = self.cutover.first() else {
            return Ok(());
        };
        if target.scope.is_some() {
            let valid: bool = sqlx::query_scalar(include_str!("verify_keyed.sql"))
                .fetch_one(&mut **tx)
                .await
                .map_err(database)?;
            if !valid {
                return Err("invalid keyed capture or retained owner".into());
            }
            return Ok(());
        }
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
            let ledger = self
                .deployment
                .as_ref()
                .and_then(|b| b.entity_impact.as_ref())
                .filter(|_| schema == "cohesive");
            let trigger = if ledger.is_some() {
                "cohesive.invalidate_entity_pages()"
            } else if route.is_some() {
                "cohesive.invalidate_related_pages()"
            } else {
                "cohesive.invalidate_pages()"
            };
            // Older installs invalidate every physical change and remain safe.
            // An optimized trigger must use exactly the admitted scaled read.
            let scale =
                route.and_then(|_| tables.iter().find(|t| t.table == name)?.scaled.as_ref());
            let observed = if route.is_some() {
                observed_route(
                    &self.app,
                    self.deployment.as_ref().ok_or("missing deployment")?,
                    name,
                )?
            } else {
                None
            };
            let statement = ledger
                .map(|r| json!(r).to_string())
                .or_else(|| observed.clone());
            let valid: bool = sqlx::query_scalar(
                "WITH capture AS (
                  SELECT t.*, t.tgenabled IN ('O','A') AND t.tgqual IS NULL AS enabled
                 FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
                 JOIN pg_namespace n ON n.oid=c.relnamespace
                 WHERE n.nspname=$1 AND c.relname=$2 AND c.relkind='r' AND c.relpersistence='p'
                   AND t.tgname IN ('cohesive_invalidate','cohesive_invalidate_insert',
                       'cohesive_invalidate_delete','cohesive_truncated','cohesive_enroll')
                 ), checked AS (
                    SELECT *,
                        tgname IN ('cohesive_invalidate_insert','cohesive_invalidate_delete')
                            OR (tgname='cohesive_invalidate' AND tgtype=16) AS uses_set
                    FROM capture
                 )
                 SELECT COALESCE(bool_and(enabled AND COALESCE(
                   ((NOT $7 AND uses_set AND tgfoid=to_regprocedure('cohesive.invalidate_page_set()')
                       AND tgargs=convert_to($10::text,'UTF8')||decode('00','hex')
                       AND ((tgname='cohesive_invalidate_insert' AND tgtype=4
                             AND tgnewtable='new_rows' AND tgoldtable IS NULL)
                         OR (tgname='cohesive_invalidate_delete' AND tgtype=8
                             AND tgoldtable='old_rows' AND tgnewtable IS NULL)
                         OR (tgname='cohesive_invalidate' AND tgtype=16
                             AND tgoldtable='old_rows' AND tgnewtable='new_rows')))
                    OR (NOT $7 AND t.tgname='cohesive_invalidate' AND t.tgtype=29
                        AND t.tgfoid=to_regprocedure($5) AND (
                          t.tgargs=CASE WHEN $6::jsonb IS NULL THEN ''::bytea
                              ELSE convert_to($6::jsonb::text,'UTF8')||decode('00','hex') END
                          OR t.tgargs=convert_to($9::text,'UTF8')||decode('00','hex')
                          OR ($8::jsonb IS NOT NULL AND t.tgargs=convert_to(
                              ($6::jsonb || jsonb_build_object('scaled',$8::jsonb))::text,'UTF8')
                              ||decode('00','hex'))))
                    OR (t.tgname='cohesive_truncated' AND t.tgtype=32
                        AND t.tgfoid='cohesive.invalidate_pages()'::regprocedure)
                    OR ($3 AND t.tgname='cohesive_enroll' AND t.tgtype=21 AND
                        t.tgfoid='cohesive.enroll_page()'::regprocedure AND
                        t.tgargs=convert_to($4,'UTF8')||decode('00','hex'))),false)),false)
                   AND count(*) FILTER (WHERE tgname='cohesive_truncated')=1
                   AND count(*) FILTER (WHERE tgname='cohesive_enroll')=$3::boolean::int
                   AND (count(*) FILTER (WHERE uses_set)=3
                     OR (count(*) FILTER (WHERE uses_set)=0
                         AND count(*) FILTER (WHERE tgname='cohesive_invalidate')=1-$7::boolean::int))
                 FROM checked t",
            )
            .bind(schema)
            .bind(name)
            .bind(enroll)
            .bind(&target.plan.column)
            .bind(trigger)
            .bind(ledger.map(|r| json!(r)).or_else(|| route.map(|r| json!(r))))
            .bind(inbox)
            .bind(scale.map(|s| json!(s)))
            .bind(observed)
            .bind(statement)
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
    assert!(claim_publisher(&mut admission, PAGE_GATE.1).await.unwrap());
    admission.commit().await.unwrap();

    // During remote delivery the publisher is idle outside a transaction.
    let idle: bool =
        sqlx::query_scalar("SELECT xact_start IS NULL FROM pg_stat_activity WHERE pid=$1")
            .bind(pid)
            .fetch_one(&mut peer)
            .await
            .unwrap();
    assert!(idle);
    assert!(!claim_publisher(&mut peer, PAGE_GATE.1).await.unwrap());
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
    assert!(!claim_publisher(&mut peer, PAGE_GATE.1).await.unwrap());
    pause.commit().await.unwrap();
    assert!(claim_publisher(&mut peer, PAGE_GATE.1).await.unwrap());
}

#[tokio::test]
#[ignore = "requires fresh PostgreSQL 17, Elasticsearch and a Lean worker export"]
async fn live_keyed_worker() -> Result<()> {
    use std::env::var;
    let model = std::fs::read_to_string(var("KEYED_WORKER").unwrap()).unwrap();
    let artifact = crate::package(model.trim())?;
    let url = var("KEYED_POSTGRES").unwrap();
    let port = var("KEYED_ELASTIC_PORT").unwrap().parse().unwrap();
    let connect = || {
        crate::PostgresDeployment::load(artifact.as_bytes())?
            .connect_resources(("primary", &url), &[("search", port)])
            .map(Arc::new)
    };
    let host = connect()?;
    assert!(host.app.routes.is_empty());
    sqlx::raw_sql(
        "CREATE TABLE public.picking_assignment(order_id text PRIMARY KEY, location text NOT NULL, priority integer NOT NULL);
         CREATE TABLE public.picking_line(id text PRIMARY KEY, order_id text NOT NULL, sku text NOT NULL, quantity integer NOT NULL);
         CREATE TABLE public.picking_stock(location text NOT NULL, sku text NOT NULL, units integer NOT NULL, PRIMARY KEY(location,sku));
         INSERT INTO public.picking_assignment VALUES ('a','X',7);
         INSERT INTO public.picking_line VALUES ('line','a','sku',1);
         INSERT INTO public.picking_stock VALUES ('X','sku',1),('Y','sku',1);"
    ).execute(&host.pool).await.map_err(database)?;
    host.initialize_json(br#"{"orders":[{"id":"a","status":"Packed","held":false,"remaining":1,"released":0,"cancelledQuantity":0}],"inventory":[],"reservations":[]}"#).await?;
    async fn expect(sink: &Publication, key: &str, expected: Json) -> Result<()> {
        tokio::time::timeout(Duration::from_secs(20), async {
            loop {
                if sink.active() && sink.read(key).await.as_ref() == Ok(&expected) {
                    return;
                }
                tokio::time::sleep(Duration::from_millis(100)).await;
            }
        })
        .await
        .map_err(|_| format!("missing published value for {key}"))
    }
    let rows = json!([{"orderId":"a","priority":7}]);
    host.start_keyed().await?;
    expect(&host.cutover[0], "X", rows.clone()).await?;
    let old = r#"{"rank":7,"site":"X"}"#;
    let new = r#"{"site":"Y","rank":7}"#;
    let key = r#"{"rank":7}"#;
    let ticket = json!([{"orderId":"a"}]);
    let mut lease = PgConnection::connect(&url).await.map_err(database)?;
    if let [_, priority, site] = host.cutover.as_slice() {
        expect(priority, key, json!([{"orderId":"a","location":"X"}])).await?;
        expect(site, old, ticket.clone()).await?;
        // Only the composite publication stalls. Other consumers must be
        // able to checkpoint the move even while this lease is held.
        sqlx::query("SELECT pg_advisory_lock($1,$2)")
            .bind(PAGE_GATE.0)
            .bind(site.gate())
            .execute(&mut lease)
            .await
            .map_err(database)?;
    }
    drop(host);
    let restarted = connect()?;
    sqlx::query("UPDATE public.picking_assignment SET location='Y'")
        .execute(&restarted.pool)
        .await
        .map_err(database)?;
    restarted.start_keyed().await?;
    expect(&restarted.cutover[0], "Y", rows).await?;
    expect(&restarted.cutover[0], "X", json!([])).await?;
    if let [_, priority, site] = restarted.cutover.as_slice() {
        expect(priority, key, json!([{"orderId":"a","location":"Y"}])).await?;
        assert_eq!(site.read(old).await?, ticket);
        drop(lease);
        expect(site, new, ticket).await?;
        expect(site, old, json!([])).await?;
        sqlx::query(
            "ALTER TABLE public.picking_assignment DISABLE TRIGGER cohesive_keyed_enroll_2",
        )
        .execute(&restarted.pool)
        .await
        .map_err(database)?;
        assert!(restarted.verify().await.is_err());
    }
    Ok(())
}
