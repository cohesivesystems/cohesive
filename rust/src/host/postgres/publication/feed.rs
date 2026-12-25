//! Pull adapter for latest-state projections. Each durable marker identifies
//! a changed root, including deletes. Tokens are opaque and never ordered.
//! Target serialization starts before reading a page. Two hosts therefore
//! cannot publish snapshots in reverse order, even after a lost source session.
use super::{
    Freshness, Maintenance, Policy, PostgresApplication, Published, PublishedRead, Result,
    database, literal,
};
use crate::host::execution::{self, Computation};
use crate::host::postgres::{Settings, infra, qualification::verify_table};
use serde_json::{Value as Json, json};
use sqlx::{AssertSqlSafe, PgPool, Postgres, Transaction};

mod source;

type Tx<'a> = Transaction<'a, Postgres>;

pub(super) const INSTALL: &str = r#"
 CREATE TABLE cohesive.feed_origins(target text COLLATE "C" PRIMARY KEY, origin text NOT NULL,receiver text NOT NULL DEFAULT '');
 CREATE TABLE cohesive.feed_changes(
   target text COLLATE "C" NOT NULL REFERENCES cohesive.feed_origins,
   key text COLLATE "C" NOT NULL, delivery text NOT NULL,
   pending_since timestamptz NOT NULL, PRIMARY KEY(target,key));
 CREATE INDEX feed_oldest ON cohesive.feed_changes(target,pending_since,key);"#;

pub(super) fn capture(target: &str, image: &str) -> String {
    format!("INSERT INTO cohesive.feed_changes AS pending VALUES ({}, {image}.key,gen_random_uuid()::text, clock_timestamp())
             ON CONFLICT (target,key) DO UPDATE SET delivery=excluded.delivery,
             pending_since=LEAST(pending.pending_since,excluded.pending_since)",literal(target))
}

pub(super) async fn verify_source(tx: &mut Tx<'_>) -> Result<()> {
    verify_table(
        tx,
        "cohesive",
        "feed_origins",
        vec!["target".into()],
        vec![
            ("target".into(), "text"),
            ("origin".into(), "text"),
            ("receiver".into(), "text"),
        ],
    )
    .await?;
    verify_table(
        tx,
        "cohesive",
        "feed_changes",
        vec!["target".into(), "key".into()],
        vec![
            ("target".into(), "text"),
            ("key".into(), "text"),
            ("delivery".into(), "text"),
            ("pending_since".into(), "timestamptz"),
        ],
    )
    .await
}

/// Paired source and sink commands, compiled once per materialization.
pub(super) struct Feed {
    pub target: String,
    pub db: infra::Postgres,
    pub create: String,
    pub upsert: String,
    pub remove: String,
    pub prune: String,
    pub page: String,
    pub baseline: String,
}

struct Replacement<'a, S> {
    feed: &'a Feed,
    source: &'a S,
}

impl<S: source::ChangeFeed> Computation<PgPool> for Replacement<'_, S> {
    type Output = S::Receipt;

    async fn compute(&self, _: &mut (), dest: &mut Tx<'static>) -> Result<Option<Self::Output>> {
        let binding = lock_binding(dest, &self.feed.target).await?;
        let Some(page) = self.source.pull(&binding).await? else {
            return Ok(None);
        };
        self.feed.apply(dest, page.upserts).await?;
        if !page.deletes.is_empty() {
            sqlx::query(AssertSqlSafe(self.feed.remove.as_str()))
                .bind(page.deletes)
                .execute(&mut **dest)
                .await
                .map_err(database)?;
        }
        Ok(Some(page.receipt))
    }
}

impl Feed {
    async fn apply(&self, tx: &mut Tx<'_>, rows: Vec<Json>) -> Result<()> {
        if !rows.is_empty() {
            sqlx::query(AssertSqlSafe(self.upsert.as_str()))
                .bind(Json::Array(rows))
                .execute(&mut **tx)
                .await
                .map_err(database)?;
        }
        Ok(())
    }

    pub(super) async fn advance(&self, source: &PgPool, target: &PgPool) -> Result<bool> {
        let feed = source::PostgresChanges {
            pool: source,
            table: &self.target,
            page: &self.page,
        };
        self.deliver(&feed, target).await
    }

    // Serialize before sampling the source. No source writes are locked
    // during target I/O. Failed commits never acknowledge a provider page.
    async fn deliver(&self, source: &impl source::ChangeFeed, target: &PgPool) -> Result<bool> {
        if !source.has_work().await? {
            return Ok(false);
        }
        execution::replace(
            target,
            &Replacement { feed: self, source },
            async |ticket| source.settle(ticket).await,
        )
        .await
    }

    /// Reconcile a complete writer-fenced baseline in bounded transfer pages.
    /// The target table and origin are published in the same transaction.
    async fn reconcile(&self, host: &PostgresApplication, sql: &Published) -> Result<()> {
        let mut src = host.pool.begin().await.map_err(database)?;
        sqlx::query("LOCK TABLE cohesive.entities IN SHARE ROW EXCLUSIVE MODE")
            .execute(&mut *src)
            .await
            .map_err(database)?;
        let epoch = origin(&mut src, &self.target).await?;
        let mut dest = host.projections[&self.db.connection]
            .begin()
            .await
            .map_err(database)?;
        check_database(&mut dest, &self.db).await?;
        sqlx::raw_sql(
            r#"CREATE SCHEMA IF NOT EXISTS cohesive_projection;
           CREATE TABLE IF NOT EXISTS cohesive_projection.bindings(
             target text COLLATE "C" PRIMARY KEY, origin text NOT NULL,receiver text NOT NULL DEFAULT gen_random_uuid()::text);"#,
        )
        .execute(&mut *dest)
        .await
        .map_err(database)?;
        let inserted = sqlx::query(
            "INSERT INTO cohesive_projection.bindings VALUES($1,$2) ON CONFLICT DO NOTHING",
        )
        .bind(&self.target)
        .bind(&epoch.0)
        .execute(&mut *dest)
        .await
        .map_err(database)?;
        if inserted.rows_affected() > 0 {
            sqlx::raw_sql(AssertSqlSafe(self.create.as_str()))
                .execute(&mut *dest)
                .await
                .map_err(database)?;
        }
        let installed = lock_binding(&mut dest, &self.target).await?;
        if epoch.0 != installed.0
            || installed.1.is_empty()
            || (!epoch.1.is_empty() && epoch.1 != installed.1)
        {
            return Err("projection feed origin mismatch".into());
        }
        PostgresApplication::check_view(&mut dest, sql).await?;
        sqlx::query(r#"CREATE TEMP TABLE seen(id text COLLATE "C" PRIMARY KEY) ON COMMIT DROP"#)
            .execute(&mut *dest)
            .await
            .map_err(database)?;
        let mut cursor: Option<String> = None;
        loop {
            let page: Vec<(String, Json)> = sqlx::query_as(AssertSqlSafe(self.baseline.as_str()))
                .bind(cursor.as_deref())
                .fetch_all(&mut *src)
                .await
                .map_err(database)?;
            if page.is_empty() {
                break;
            }
            let (keys, rows): (Vec<_>, Vec<_>) = page.into_iter().unzip();
            cursor = keys.last().cloned();
            self.apply(&mut dest, rows).await?;
            sqlx::query("INSERT INTO pg_temp.seen SELECT unnest($1::text[])")
                .bind(keys)
                .execute(&mut *dest)
                .await
                .map_err(database)?;
        }
        sqlx::query(AssertSqlSafe(self.prune.as_str()))
            .execute(&mut *dest)
            .await
            .map_err(database)?;
        dest.commit().await.map_err(database)?;
        sqlx::query("UPDATE cohesive.feed_origins SET receiver=$2 WHERE target=$1")
            .bind(&self.target)
            .bind(installed.1)
            .execute(&mut *src)
            .await
            .map_err(database)?;
        sqlx::query("DELETE FROM cohesive.feed_changes WHERE target=$1")
            .bind(&self.target)
            .execute(&mut *src)
            .await
            .map_err(database)?;
        src.commit().await.map_err(database)
    }
}

// The source generation and destination enrollment must match in both
// directions. A different empty database cannot silently take over a feed.
type Affinity = (String, String);

async fn origin(tx: &mut Tx<'_>, name: &str) -> Result<Affinity> {
    sqlx::query_as("SELECT origin,receiver FROM cohesive.feed_origins WHERE target=$1")
        .bind(name)
        .fetch_one(&mut **tx)
        .await
        .map_err(database)
}

async fn lock_binding(tx: &mut Tx<'_>, name: &str) -> Result<Affinity> {
    sqlx::query_as(
        "SELECT origin,receiver FROM cohesive_projection.bindings WHERE target=$1 FOR UPDATE",
    )
    .bind(name)
    .fetch_one(&mut **tx)
    .await
    .map_err(database)
}

async fn check_database(tx: &mut Tx<'_>, db: &infra::Postgres) -> Result<()> {
    Settings::read(tx).await?.check_projection(db.version)?;
    let coordinator: bool =
        sqlx::query_scalar("SELECT to_regclass('cohesive.deployment') IS NOT NULL")
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
    if coordinator {
        return Err("projection requires a separate database".into());
    }
    Ok(())
}

impl PostgresApplication {
    // Commit capture first. If a target is unavailable, resync can complete
    // installation against that same source generation without reseeding.
    pub(in crate::host::postgres) async fn resync_projections(&self) -> Result<()> {
        if self.projections.is_empty() {
            return Ok(());
        }
        let ddl = Maintenance::prepare(self.stores(), self.partition())?;
        for feed in ddl.feeds {
            let sql = self
                .stores()
                .iter()
                .find(|s| s.table == feed.target)
                .ok_or("missing projection")?;
            feed.reconcile(self, sql).await?;
        }
        Ok(())
    }

    pub(in crate::host::postgres) async fn inspect_projections(
        &self,
        observations: &mut Vec<Json>,
    ) -> Result<()> {
        for sql in self.stores() {
            let Some(db) = &sql.remote else { continue };
            let mut src = self.pool.begin().await.map_err(database)?;
            let epoch = origin(&mut src, &sql.table).await?;
            src.commit().await.map_err(database)?;
            let mut dest = self.projections[&db.connection]
                .begin()
                .await
                .map_err(database)?;
            check_database(&mut dest, db).await?;
            verify_table(
                &mut dest,
                "cohesive_projection",
                "bindings",
                vec!["target".into()],
                vec![
                    ("target".into(), "text"),
                    ("origin".into(), "text"),
                    ("receiver".into(), "text"),
                ],
            )
            .await?;
            let installed: Affinity = sqlx::query_as(
                "SELECT origin,receiver FROM cohesive_projection.bindings WHERE target=$1",
            )
            .bind(&sql.table)
            .fetch_one(&mut *dest)
            .await
            .map_err(database)?;
            if installed != epoch || epoch.1.is_empty() {
                return Err("projection feed origin mismatch".into());
            }
            Self::check_view(&mut dest, sql).await?;
            dest.commit().await.map_err(database)?;
            observations.push(
                json!({"resource":db.connection,"table":sql.table,"feed":"coalescedKeys",
                "maintenance":sql.maintenance,"settlement":"afterTargetCommit"}),
            );
        }
        Ok(())
    }

    pub(super) async fn read_projection(
        &self,
        sql: &Published,
        db: &infra::Postgres,
        key: &str,
    ) -> Result<PublishedRead> {
        // Source first. A settled marker proves an earlier target commit.
        // Reading the result first could pair an old value with a cleared marker.
        if let Policy::Asynchronous(Freshness::Bounded(ms)) = sql.maintenance {
            let fresh: bool = sqlx::query_scalar(
                "SELECT COALESCE((SELECT EXTRACT(EPOCH FROM
              (clock_timestamp()-pending_since))*1000 BETWEEN 0 AND $3::bigint
              FROM cohesive.feed_changes WHERE key=$1 AND target=$2),true)",
            )
            .bind(key)
            .bind(&sql.table)
            .bind(ms as i64)
            .fetch_one(&self.pool)
            .await
            .map_err(database)?;
            if !fresh {
                return Ok(PublishedRead::Stale);
            }
        }
        sqlx::query_scalar(AssertSqlSafe(sql.read.as_str()))
            .bind(key)
            .fetch_optional(&self.projections[&db.connection])
            .await
            .map(PublishedRead::Snapshot)
            .map_err(database)
    }
}
