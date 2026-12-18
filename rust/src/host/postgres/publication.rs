//! Synchronous publication on a single PostgreSQL authority. The trigger
//! covers external writers and host downtime. Readers see the previous
//! committed table until an installation or repair commits in full.
use super::{Json, Postgres, PostgresApplication, Result, Transaction, database, infra};
use crate::{plan::publication::Published, sql::Dialect::Postgres as Pg};
use sqlx::AssertSqlSafe;

struct Maintenance {
    create: String,
    trigger: String,
    repair: String,
}

use super::literal;

impl Maintenance {
    // Only quoted schema metadata enters DDL. The expression and both
    // scope predicates come from the admitted projection, never request data.
    fn prepare(p: &infra::PublicationPlan, sql: &Published, scope: &str) -> Result<Self> {
        let name = |s: &str| Pg.ddl_name(s).map_err(|e| e.to_string());
        let table = format!("public.{}", name(&p.table)?);
        let key = name(&p.key_column)?;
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
        let root = literal(p.root_id());
        let route = literal(scope);
        let source = &sql.source;
        let upsert = |restriction: &str| {
            format!(
                "INSERT INTO {table} AS dest ({columns})
             SELECT src.* FROM ({source}) AS src WHERE {restriction}
             ON CONFLICT ({key}) DO UPDATE SET {updates}
             WHERE {changes}"
            )
        };
        // A move invalidates the old key. On an ordinary update the conditional
        // upsert preserves an unchanged tuple. No other root is touched.
        let trigger = format!(
            "BEGIN
               IF TG_OP <> 'INSERT' AND OLD.root={root} AND OLD.route=ARRAY[{route}]::text[]
                  AND (TG_OP='DELETE' OR (OLD.root,OLD.route,OLD.key) IS DISTINCT FROM (NEW.root,NEW.route,NEW.key)) THEN
                 DELETE FROM {table} AS dest WHERE dest.{key}=OLD.key;
               END IF;
               IF TG_OP <> 'DELETE' AND NEW.root={root} AND NEW.route=ARRAY[{route}]::text[] THEN
                 {};
               END IF;
               RETURN NULL;
             END;",
            upsert("src.id=NEW.key")
        );
        let create = format!(
            r#"CREATE TABLE {table} ({definitions});
            CREATE FUNCTION cohesive.publish_row() RETURNS trigger LANGUAGE plpgsql
            SET search_path=pg_catalog AS {};
            CREATE TRIGGER publish_row AFTER INSERT OR UPDATE OR DELETE ON cohesive.entities
            FOR EACH ROW EXECUTE FUNCTION cohesive.publish_row();"#,
            literal(&trigger)
        );
        let repair = format!(
            "LOCK TABLE {table} IN SHARE ROW EXCLUSIVE MODE; {}; DELETE FROM {table} AS dest WHERE NOT EXISTS
            (SELECT FROM ({source}) AS src WHERE src.id=dest.{key});",
            upsert("true")
        );
        Ok(Self {
            create,
            trigger,
            repair,
        })
    }
}

impl PostgresApplication {
    pub(super) fn publication(&self) -> Option<(&infra::PublicationPlan, &Published)> {
        let b = self.deployment.as_ref()?;
        Some((
            b.infrastructure.publication.as_ref()?,
            b.publication.as_ref()?,
        ))
    }

    pub(super) async fn published(&self, key: &str) -> Result<Option<Json>> {
        let (_, sql) = self.publication().ok_or("missing publication")?;
        sqlx::query_scalar(AssertSqlSafe(sql.read.as_str()))
            .bind(key)
            .fetch_optional(&self.pool)
            .await
            .map_err(database)
    }

    pub(super) async fn verify_publication(
        &self,
        tx: &mut Transaction<'_, Postgres>,
    ) -> Result<()> {
        let Some((p, sql)) = self.publication() else {
            return Ok(());
        };
        super::qualification::verify_table(
            tx,
            "public",
            &p.table,
            vec![p.key_column.clone()],
            std::iter::once((p.key_column.clone(), "text"))
                .chain(sql.values.iter().cloned())
                .collect(),
        )
        .await?;
        let ddl = Maintenance::prepare(p, sql, self.partition())?;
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
        if let Some((p, sql)) = self.publication() {
            let ddl = Maintenance::prepare(p, sql, self.partition())?;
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
        let (p, sql) = self.publication().ok_or("no publication declared")?;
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
        let ddl = Maintenance::prepare(p, sql, self.partition())?;
        sqlx::raw_sql(AssertSqlSafe(ddl.repair.as_str()))
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        tx.commit().await.map_err(database)
    }
}
