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
use crate::{PageBatch, PageCommit, PageSchedule};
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
    index: OnceLock<String>,
    active: AtomicBool,
    worker: OnceLock<Worker>,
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
        b.entity_impact = Some(q.entity_impact(p, i.read_tables.as_deref().unwrap_or_default()));
        b.page_impact = Some(q.page_impact(p, i.read_tables.as_deref().unwrap_or_default()));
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
    for name in routes.keys() {
        if let Some(argument) = observed_route(app, binding, name)? {
            let table = crate::sql::Dialect::Postgres
                .ddl_name(name)
                .map_err(|e| e.to_string())?;
            let literal = super::literal(&argument);
            sql.push_str(&format!(
                "
                CREATE OR REPLACE TRIGGER cohesive_invalidate
                AFTER INSERT OR UPDATE OR DELETE ON public.{table} FOR EACH ROW
                EXECUTE FUNCTION cohesive.invalidate_related_pages({literal});"
            ));
        }
    }
    Ok(sql)
}

impl Publication {
    pub(super) fn new(port: u16, plan: PagePublication) -> Self {
        Self {
            port,
            index: OnceLock::new(),
            plan,
            active: AtomicBool::new(false),
            worker: OnceLock::new(),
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
                    if let Err(reason) = Self::tick(host).await {
                        eprintln!("page publication retry: {reason}");
                    }
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
            }))
        });
        Ok(())
    }

    async fn tick(host: Arc<PostgresApplication>) -> Result<()> {
        host.poll_inboxes().await?;
        PageSchedule::one()
            .run(move || {
                let host = Arc::clone(&host);
                async move {
                    let publication = host.cutover.as_ref().ok_or("missing page publication")?;
                    publication.attempt(&host).await
                }
            })
            .await?;
        Ok(())
    }

    async fn attempt(&self, host: &PostgresApplication) -> Result<Option<PageCommit>> {
        let mut tx = host.pool.begin().await.map_err(database)?;
        let selective = host
            .deployment
            .as_ref()
            .is_some_and(|b| b.page_impact.is_some());
        if selective && !host.acquire_consumer(&mut tx, Consumer::Pages).await? {
            return Ok(None);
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
            return Ok(None);
        };
        if published > 0 {
            self.active.store(true, Ordering::Release);
        }
        if published == epoch {
            return Ok(None);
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
        let batch = PageBatch {
            keys,
            limit: self.plan.max_keys,
            initial: published == 0,
            version: attempt,
        };
        batch
            .deliver(
                self,
                tx,
                |mut tx, key| async move {
                    let rows = host
                        .acquire_rows_in(route.operation, query, view.arguments(key), Some(&mut tx))
                        .await?;
                    let Projected::Body(body) = view.project(rows)? else {
                        return Err("missing or oversized page".into());
                    };
                    if super::http::encoding::web(&body).len() as u64 > view.max_bytes {
                        return Err("page byte budget exceeded".into());
                    }
                    Ok((tx, body))
                },
                |mut tx| async move {
                    // Hold the closing fence through initial alias promotion and checkpoint.
                    let now: i64 =
                        sqlx::query_scalar("SELECT epoch FROM cohesive.page_epoch FOR UPDATE")
                            .fetch_one(&mut *tx)
                            .await
                            .map_err(database)?;
                    Ok((now == epoch).then_some(tx))
                },
                |mut tx| async move {
                    sqlx::query("UPDATE cohesive.page_publication SET published=$1")
                        .bind(epoch)
                        .execute(&mut *tx)
                        .await
                        .map_err(database)?;
                    tx.commit().await.map_err(database)?;
                    self.active.store(true, Ordering::Release);
                    Ok(())
                },
            )
            .await
            .map(Some)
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
                        t.tgargs=convert_to($4,'UTF8')||decode('00','hex')))",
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
