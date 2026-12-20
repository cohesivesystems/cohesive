//! One PostgreSQL authority captures OLD and NEW identities for each view.
//! Synchronous views publish in the source transaction. Deferred views record
//! pending keys there and publish later, with per-key freshness checks.
use super::{
    Json, Postgres, PostgresApplication, Result, Transaction, database,
    infra::{Freshness, Maintenance as Policy},
    literal,
};
use crate::{plan::publication::Published, sql::Dialect::Postgres as Pg};
use sqlx::AssertSqlSafe;

mod deferred;
mod feed;

pub(super) enum PublishedRead {
    Snapshot(Option<Json>),
    Stale,
}

struct Maintenance {
    create: String,
    trigger: String,
    repair: String,
    batches: Vec<deferred::Batch>,
    feeds: Vec<feed::Feed>,
}

impl Maintenance {
    // Only quoted schema metadata enters DDL. The expression and both
    // scope predicates come from the admitted projection, never request data.
    fn prepare(stores: &[Published], scope: &str) -> Result<Self> {
        // One ledger trigger captures each subscribed view exactly once.
        // Routing aliases never add maintenance work.
        let mut ddl = Self {
            create: String::new(),
            trigger: String::from("BEGIN"),
            repair: String::new(),
            batches: Vec::new(),
            feeds: Vec::new(),
        };
        for store in stores {
            ddl.append(store, scope)?;
        }
        if !ddl.batches.is_empty() {
            ddl.create.push_str(deferred::INSTALL);
            // Take locks in the same order as the worker. Writers are already
            // fenced by the ledger lock. Baseline and settlement commit together.
            ddl.repair.insert_str(
                0,
                "LOCK TABLE cohesive.publication_work IN SHARE ROW EXCLUSIVE MODE;",
            );
            ddl.repair
                .push_str("DELETE FROM cohesive.publication_work;");
        }
        if !ddl.feeds.is_empty() {
            ddl.create.push_str(feed::INSTALL);
            for view in &ddl.feeds {
                ddl.create.push_str(&format!(
                    "INSERT INTO cohesive.feed_origins VALUES ({},gen_random_uuid()::text);",
                    literal(&view.target)
                ));
            }
        }
        ddl.trigger.push_str(" RETURN NULL; END;");
        ddl.create.push_str(&format!(
            "CREATE FUNCTION cohesive.publish_row() RETURNS trigger LANGUAGE plpgsql
             SET search_path=pg_catalog AS {};
             CREATE TRIGGER publish_row AFTER INSERT OR UPDATE OR DELETE ON cohesive.entities
             FOR EACH ROW EXECUTE FUNCTION cohesive.publish_row();",
            literal(&ddl.trigger)
        ));
        Ok(ddl)
    }

    fn append(&mut self, sql: &Published, scope: &str) -> Result<()> {
        let name = |s: &str| Pg.ddl_name(s).map_err(|e| e.to_string());
        let table = format!("public.{}", name(&sql.table)?);
        let key = name(&sql.key_column)?;
        let mut columns = vec![key.clone()];
        let mut definitions = vec![format!(r#"{key} text COLLATE "C" PRIMARY KEY"#)];
        let mut updates = Vec::new();
        let mut changes = Vec::new();
        for (label, ty) in &sql.values {
            let column = name(label)?;
            definitions.push(format!("{column} {ty} NOT NULL"));
            updates.push(format!("{column}=excluded.{column}"));
            changes.push(format!("dest.{column} IS DISTINCT FROM excluded.{column}"));
            columns.push(column);
        }
        let columns = columns.join(",");
        let definitions = definitions.join(",");
        let updates = updates.join(",");
        let changes = changes.join(" OR ");
        let root = literal(&sql.root);
        let route = literal(scope);
        let source = &sql.source;
        let upsert = |relation: &str, restriction: &str| {
            format!(
                "INSERT INTO {table} AS dest ({columns})
             SELECT src.* FROM ({relation}) AS src WHERE {restriction}
             ON CONFLICT ({key}) DO UPDATE SET {updates}
             WHERE {changes}"
            )
        };
        let create = format!("CREATE TABLE {table} ({definitions});");
        let (old, new) = match (&sql.maintenance, &sql.remote) {
            (Policy::Asynchronous(_), Some(db)) => {
                // Use the same typed projection as local publication. Only the
                // already projected scalar record crosses the database boundary.
                let mut shape = String::from("id text");
                for (i, (_, ty)) in sql.values.iter().enumerate() {
                    shape.push_str(&format!(",v{i} {ty}"));
                }
                let rows = format!("SELECT * FROM jsonb_to_recordset($1) AS incoming({shape})");
                self.feeds.push(feed::Feed {
                    target: sql.table.clone(),
                    db: db.clone(),
                    create: create.clone(),
                    upsert: upsert(&rows, "true"),
                    remove: format!("DELETE FROM {table} WHERE {key}=ANY($1::text[])"),
                    prune: format!(
                        "DELETE FROM {table} AS dest WHERE NOT EXISTS
                          (SELECT FROM pg_temp.seen WHERE id=dest.{key})"
                    ),
                    page: format!(
                        "SELECT w.key, w.delivery, to_jsonb(src)
                        FROM (SELECT key,delivery FROM cohesive.feed_changes WHERE target=$1
                              ORDER BY pending_since,key LIMIT 64) AS w
                        LEFT JOIN ({source}) AS src ON src.id=w.key"
                    ),
                    baseline: format!(
                        "SELECT src.id,to_jsonb(src) FROM ({source}) AS src
                          WHERE $1::text IS NULL OR src.id>$1 ORDER BY src.id LIMIT 256"
                    ),
                });
                (
                    feed::capture(&sql.table, "OLD"),
                    feed::capture(&sql.table, "NEW"),
                )
            }
            (Policy::Transactional, None) => (
                format!("DELETE FROM {table} AS dest WHERE dest.{key}=OLD.key"),
                upsert(source, "src.id=NEW.key"),
            ),
            (Policy::Transactional, Some(_)) => {
                return Err("cross-database transactional publication".into());
            }
            (Policy::Asynchronous(_), None) => {
                self.batches.push(deferred::Batch {
                    target: sql.table.clone(),
                    upsert: upsert(source, "src.id=ANY($1::text[])"),
                    remove: format!(
                        "DELETE FROM {table} AS dest WHERE dest.{key}=ANY($1::text[])
                        AND NOT EXISTS (SELECT FROM ({source}) AS src WHERE src.id=dest.{key})"
                    ),
                });
                (
                    deferred::capture(&sql.table, "OLD"),
                    deferred::capture(&sql.table, "NEW"),
                )
            }
        };
        // A move invalidates the old key. On an ordinary update the conditional
        // upsert preserves an unchanged tuple. No other root is touched.
        self.trigger.push_str(&format!(
            "
               IF TG_OP <> 'INSERT' AND OLD.root={root} AND OLD.route=ARRAY[{route}]::text[]
                  AND (TG_OP='DELETE' OR (OLD.root,OLD.route,OLD.key) IS DISTINCT FROM (NEW.root,NEW.route,NEW.key)) THEN
                 {old};
               END IF;
               IF TG_OP <> 'DELETE' AND NEW.root={root} AND NEW.route=ARRAY[{route}]::text[] THEN
                 {new};
               END IF;"
        ));
        if sql.remote.is_some() {
            return Ok(());
        }
        self.create.push_str(&create);
        self.repair.push_str(&format!(
            "LOCK TABLE {table} IN SHARE ROW EXCLUSIVE MODE; {}; DELETE FROM {table} AS dest WHERE NOT EXISTS
            (SELECT FROM ({source}) AS src WHERE src.id=dest.{key});",
            upsert(source,"true")
        ));
        Ok(())
    }
}

impl PostgresApplication {
    fn stores(&self) -> &[Published] {
        self.deployment.as_ref().map_or(&[], |b| &b.readers)
    }

    pub(super) async fn published(&self, index: usize, key: &str) -> Result<PublishedRead> {
        let sql = self.stores().get(index).ok_or("unbound materialized GET")?;
        if let Some(db) = &sql.remote {
            return self.read_projection(sql, db, key).await;
        }
        if let Policy::Asynchronous(Freshness::Bounded(limit)) = sql.maintenance {
            let (fresh, row): (bool, Option<Json>) =
                sqlx::query_as(AssertSqlSafe(sql.read.as_str()))
                    .bind(key)
                    .bind(&sql.table)
                    .bind(limit as i64)
                    .fetch_one(&self.pool)
                    .await
                    .map_err(database)?;
            return Ok(if fresh {
                PublishedRead::Snapshot(row)
            } else {
                PublishedRead::Stale
            });
        }
        sqlx::query_scalar(AssertSqlSafe(sql.read.as_str()))
            .bind(key)
            .fetch_optional(&self.pool)
            .await
            .map(PublishedRead::Snapshot)
            .map_err(database)
    }

    async fn check_view(tx: &mut Transaction<'_, Postgres>, sql: &Published) -> Result<()> {
        super::qualification::verify_table(
            tx,
            "public",
            &sql.table,
            vec![sql.key_column.clone()],
            std::iter::once((sql.key_column.clone(), "text"))
                .chain(sql.values.iter().cloned())
                .collect(),
        )
        .await
    }

    pub(super) async fn verify_publication(
        &self,
        tx: &mut Transaction<'_, Postgres>,
    ) -> Result<()> {
        if self.stores().is_empty() {
            return Ok(());
        }
        for sql in self.stores().iter().filter(|s| s.remote.is_none()) {
            Self::check_view(tx, sql).await?;
        }
        if !self.projections.is_empty() {
            feed::verify_source(tx).await?;
        }
        let ddl = Maintenance::prepare(self.stores(), self.partition())?;
        if !ddl.batches.is_empty() {
            super::qualification::verify_table(
                tx,
                "cohesive",
                "publication_work",
                vec!["target".into(), "key".into()],
                vec![
                    ("target".into(), "text"),
                    ("key".into(), "text"),
                    ("pending_since".into(), "timestamptz"),
                ],
            )
            .await?;
        }
        // tgtype = row + insert + delete + update, AFTER, with no filter.
        let active: bool = sqlx::query_scalar(
            "SELECT EXISTS (SELECT FROM pg_trigger t JOIN pg_proc f ON f.oid=t.tgfoid
              WHERE t.tgrelid='cohesive.entities'::regclass AND t.tgname='publish_row'
                AND t.tgenabled IN ('O','A') AND t.tgtype=29 AND t.tgqual IS NULL
                AND t.tgattr=''::int2vector AND f.oid=to_regprocedure('cohesive.publish_row()')
                AND f.prosrc=$1 AND NOT f.prosecdef AND f.proconfig=ARRAY['search_path=pg_catalog'])")
            .bind(ddl.trigger)
            .fetch_one(&mut **tx)
            .await
            .map_err(database)?;
        if !active {
            return Err("missing or incompatible publication trigger".into());
        }
        Ok(())
    }

    pub(super) async fn install_publication(
        &self,
        tx: &mut Transaction<'_, Postgres>,
    ) -> Result<()> {
        if !self.stores().is_empty() {
            let ddl = Maintenance::prepare(self.stores(), self.partition())?;
            sqlx::raw_sql(AssertSqlSafe(ddl.create.as_str()))
                .execute(&mut **tx)
                .await
                .map_err(database)?;
        }
        Ok(())
    }

    /// Install a new publication on its exact source deployment or reconcile
    /// the existing target. Writers wait for this one transaction. Readers
    /// continue to see the last committed result during repair.
    /// # Errors
    /// A different deployment, schema drift or a failed write rolls back all changes.
    pub async fn resync(&self) -> Result<()> {
        if self.stores().is_empty() {
            return Err("no publication declared".into());
        }
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::query(
            "LOCK TABLE cohesive.deployment, cohesive.entities IN SHARE ROW EXCLUSIVE MODE",
        )
        .execute(&mut *tx)
        .await
        .map_err(database)?;
        let pins: Vec<Json> = sqlx::query_scalar("SELECT pin FROM cohesive.deployment LIMIT 2")
            .fetch_all(&mut *tx)
            .await
            .map_err(database)?;
        let [installed] = pins.as_slice() else {
            return Err("expected one deployment".into());
        };
        let expected = self.pin();
        if installed != &expected {
            let mut prior = expected.clone();
            prior
                .as_object_mut()
                .expect("deployment pin")
                .remove("publication");
            if installed != &prior {
                return Err("publication source deployment mismatch".into());
            }
            self.install_publication(&mut tx).await?;
            sqlx::query("UPDATE cohesive.deployment SET pin=$1")
                .bind(expected)
                .execute(&mut *tx)
                .await
                .map_err(database)?;
        }
        self.inspect_transaction(&mut tx).await?.verify()?;
        self.rebuild_publication(&mut tx).await?;
        tx.commit().await.map_err(database)?;
        self.resync_projections()
            .await
            .map_err(|e| format!("source committed, retry projection resync: {e}"))
    }

    // Even deferred views have a complete baseline before the first GET.
    pub(super) async fn initialize_deferred(
        &self,
        tx: &mut Transaction<'_, Postgres>,
    ) -> Result<()> {
        if self
            .stores()
            .iter()
            .any(|s| matches!(s.maintenance, Policy::Asynchronous(_)))
        {
            self.rebuild_publication(tx).await?;
        }
        Ok(())
    }

    async fn rebuild_publication(&self, tx: &mut Transaction<'_, Postgres>) -> Result<()> {
        let ddl = Maintenance::prepare(self.stores(), self.partition())?;
        if ddl.repair.is_empty() {
            return Ok(());
        }
        sqlx::raw_sql(AssertSqlSafe(ddl.repair.as_str()))
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        Ok(())
    }
}
