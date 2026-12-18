//! A generation is either building (last committed identity, initially
//! empty) or published (NULL). Readers see one revision in one statement.
//! The source must stay stable across pages, including retries.
use super::{
    ConnectOptions, Json, Result, database, postgres_options, qualification::verify_table,
};
use crate::BackfillPlan;
#[cfg(feature = "mongodb")]
use crate::host::mongo;
use sqlx::{AssertSqlSafe, Connection, PgConnection, Postgres, Transaction};
use std::collections::BTreeMap;

const INSTALL: &str = r#"
CREATE TABLE IF NOT EXISTS public.cohesive_paged_generations(
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text COLLATE "C" NOT NULL,
    revision text COLLATE "C" NOT NULL,
    last_root text COLLATE "C"
);
CREATE UNIQUE INDEX IF NOT EXISTS cohesive_paged_build
    ON public.cohesive_paged_generations(name,revision) WHERE last_root IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS cohesive_paged_live
    ON public.cohesive_paged_generations(name,revision) WHERE last_root IS NULL;
CREATE TABLE IF NOT EXISTS public.cohesive_paged_documents(
    scope bigint REFERENCES public.cohesive_paged_generations ON DELETE CASCADE,
    root text COLLATE "C",
    body jsonb NOT NULL,
    PRIMARY KEY(scope,root)
);"#;

async fn connect(url: &str) -> Result<PgConnection> {
    postgres_options(url)?.connect().await.map_err(database)
}

impl BackfillPlan {
    /// Install the generation store in the bound PostgreSQL resource.
    /// # Errors
    /// Returns a diagnostic if connection or DDL fails.
    pub async fn initialize(&self, url: &str) -> Result<()> {
        let mut db = connect(url).await?;
        sqlx::raw_sql(INSTALL)
            .execute(&mut db)
            .await
            .map_err(database)?;
        Ok(())
    }

    /// Read one published document without consulting any input. A missing
    /// key returns None even when the published generation is empty.
    /// # Errors
    /// Fails if no generation of this exact revision has been published.
    pub async fn get(&self, url: &str, name: &str, key: &str) -> Result<Option<Json>> {
        let mut db = connect(url).await?;
        sqlx::query_scalar(
            "SELECT d.body FROM public.cohesive_paged_generations g
             LEFT JOIN public.cohesive_paged_documents d ON d.scope=g.id AND d.root=$3
             WHERE g.name=$1 AND g.revision=$2 AND g.last_root IS NULL",
        )
        .bind(name)
        .bind(self.revision())
        .bind(key)
        .fetch_optional(&mut db)
        .await
        .map_err(database)?
        .ok_or_else(|| "no published generation for this revision".into())
    }

    fn validate_refresh(
        &self,
        _resources: &BTreeMap<String, String>,
        name: &str,
        size: i64,
    ) -> Result<()> {
        if name.trim().is_empty() || !(1..=self.max_roots).contains(&size) {
            return Err("expected a named view and a page size within maxRoots".into());
        }
        #[cfg(not(feature = "mongodb"))]
        if !_resources.is_empty() || !self.documents.is_empty() {
            return Err("document lookups require the mongodb feature".into());
        }
        Ok(())
    }

    async fn verify_root(&self, tx: &mut Transaction<'_, Postgres>) -> Result<()> {
        // A non-unique ordering key could silently skip roots across LIMIT.
        verify_table(
            tx,
            "public",
            &self.table,
            vec![self.key.clone()],
            vec![(self.key.clone(), "text")],
        )
        .await
    }

    /// Refresh direct roots from current committed inputs. The caller delivers
    /// complete logical images after the source commit and retries failures.
    /// One delivery owns the published generation across all acquisition pages.
    /// A pending rebuild must finish first. MongoDB reads are independent.
    /// # Errors
    /// Invalid changes, missing publication, bad bindings or failed acquisition
    /// abort the transaction. A lost commit acknowledgement is safe to retry.
    pub async fn apply_change(
        &self,
        resources: &BTreeMap<String, String>,
        url: &str,
        name: &str,
        size: i64,
        bytes: &[u8],
    ) -> Result<()> {
        let keys = self.affected(bytes)?;
        self.validate_refresh(resources, name, size)?;
        #[cfg(feature = "mongodb")]
        return mongo::with_readers(&self.documents, resources, async |readers| {
            self.refresh(url, name, size, &keys, readers).await
        })
        .await;
        #[cfg(not(feature = "mongodb"))]
        self.refresh(url, name, size, &keys).await
    }

    async fn refresh(
        &self,
        url: &str,
        name: &str,
        size: i64,
        keys: &[String],
        #[cfg(feature = "mongodb")] readers: &[mongo::Reader<'_>],
    ) -> Result<()> {
        let mut db = connect(url).await?;
        let mut tx = db.begin().await.map_err(database)?;
        // A fresh statement snapshot *after* acquiring the gate prevents a
        // queued, older delivery from publishing a pre-lock source snapshot.
        sqlx::query("SET TRANSACTION ISOLATION LEVEL READ COMMITTED")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        let generation: i64 = sqlx::query_scalar(
            "SELECT id FROM public.cohesive_paged_generations
             WHERE name=$1 AND revision=$2 AND last_root IS NULL FOR UPDATE",
        )
        .bind(name)
        .bind(self.revision())
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?
        .ok_or("no published generation for this revision")?;
        let pending: bool = sqlx::query_scalar(
            "SELECT EXISTS(SELECT 1 FROM public.cohesive_paged_generations
             WHERE name=$1 AND revision=$2 AND last_root IS NOT NULL)",
        )
        .bind(name)
        .bind(self.revision())
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        if pending {
            return Err("rebuild in progress for this revision".into());
        }
        self.verify_root(&mut tx).await?;
        for page in keys.chunks(size as usize) {
            let roots: Vec<Json> = sqlx::query_scalar(AssertSqlSafe(self.by_keys.as_str()))
                .bind(page)
                .bind(page.len() as i64 + 1)
                .fetch_all(&mut *tx)
                .await
                .map_err(database)?;
            let ids = self.keys(&roots)?;
            if ids.iter().any(|id| !page.contains(id)) || ids.windows(2).any(|w| w[0] >= w[1]) {
                return Err("unexpected or repeated root in refresh".into());
            }
            let missing: Vec<_> = page.iter().filter(|id| !ids.contains(id)).collect();
            if !missing.is_empty() {
                sqlx::query(
                    "DELETE FROM public.cohesive_paged_documents WHERE scope=$1 AND root=ANY($2)",
                )
                .bind(generation)
                .bind(missing)
                .execute(&mut *tx)
                .await
                .map_err(database)?;
            }
            if !ids.is_empty() {
                self.replace(
                    &mut tx,
                    generation,
                    &ids,
                    roots,
                    #[cfg(feature = "mongodb")]
                    readers,
                )
                .await?;
            }
        }
        tx.commit().await.map_err(database)
    }

    /// Build or continue a named view with stable inputs. Each nonempty page
    /// commits its documents and cursor together. A final empty scan promotes
    /// the candidate and retires its predecessor in one transaction.
    /// Supply MongoDB URLs by logical resource name in `resources`.
    /// Each directory read occurs while the page owns the generation lock.
    /// # Errors
    /// Bounds, invalid input or database failures stop the build. Retry
    /// against the same inputs to continue from durable progress.
    pub async fn rebuild(
        &self,
        resources: &BTreeMap<String, String>,
        url: &str,
        name: &str,
        size: i64,
    ) -> Result<()> {
        self.validate_refresh(resources, name, size)?;
        #[cfg(feature = "mongodb")]
        return mongo::with_readers(&self.documents, resources, async |readers| {
            self.build(url, name, size, readers).await
        })
        .await;
        #[cfg(not(feature = "mongodb"))]
        self.build(url, name, size).await
    }

    async fn build(
        &self,
        url: &str,
        name: &str,
        size: i64,
        #[cfg(feature = "mongodb")] readers: &[mongo::Reader<'_>],
    ) -> Result<()> {
        let mut db = connect(url).await?;
        let mut tx = db.begin().await.map_err(database)?;
        self.verify_root(&mut tx).await?;
        let generation: i64 = sqlx::query_scalar(
            "INSERT INTO public.cohesive_paged_generations(name,revision,last_root) VALUES($1,$2,'')
             ON CONFLICT (name,revision) WHERE last_root IS NOT NULL
             DO UPDATE SET name=excluded.name RETURNING id")
            .bind(name).bind(self.revision()).fetch_one(&mut *tx).await.map_err(database)?;
        tx.commit().await.map_err(database)?;
        while self
            .page(
                &mut db,
                generation,
                size,
                #[cfg(feature = "mongodb")]
                readers,
            )
            .await?
        {}
        Ok(())
    }

    async fn page(
        &self,
        db: &mut PgConnection,
        generation: i64,
        size: i64,
        #[cfg(feature = "mongodb")] readers: &[mongo::Reader<'_>],
    ) -> Result<bool> {
        let mut tx = db.begin().await.map_err(database)?;
        // Competing workers acquire the same row *before* reading its cursor.
        // A retired or already published generation cannot accept more pages.
        let cursor: Option<String> = sqlx::query_scalar(
            "SELECT last_root FROM public.cohesive_paged_generations
             WHERE id=$1 AND last_root IS NOT NULL FOR UPDATE",
        )
        .bind(generation)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        let Some(cursor) = cursor else {
            return Ok(false);
        };
        let query = if cursor.is_empty() {
            sqlx::query_scalar(AssertSqlSafe(self.first.as_str()))
        } else {
            sqlx::query_scalar(AssertSqlSafe(self.after.as_str())).bind(cursor)
        };
        let roots: Vec<Json> = query
            .bind(size)
            .fetch_all(&mut *tx)
            .await
            .map_err(database)?;
        if roots.is_empty() {
            sqlx::query(
                "DELETE FROM public.cohesive_paged_generations old
                         USING public.cohesive_paged_generations new
                         WHERE new.id=$1 AND old.name=new.name AND old.revision=new.revision
                         AND old.last_root IS NULL",
            )
            .bind(generation)
            .execute(&mut *tx)
            .await
            .map_err(database)?;
            sqlx::query("UPDATE public.cohesive_paged_generations SET last_root=NULL WHERE id=$1")
                .bind(generation)
                .execute(&mut *tx)
                .await
                .map_err(database)?;
            tx.commit().await.map_err(database)?;
            return Ok(false);
        }
        let ids = self.keys(&roots)?;
        self.replace(
            &mut tx,
            generation,
            &ids,
            roots,
            #[cfg(feature = "mongodb")]
            readers,
        )
        .await?;
        sqlx::query("UPDATE public.cohesive_paged_generations SET last_root=$2 WHERE id=$1")
            .bind(generation)
            .bind(ids.last())
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        tx.commit().await.map_err(database)?;
        Ok(true)
    }

    // Pages and deliveries have different transaction boundaries, but hydration,
    // row limits, ordering, optional joins and document writes must agree.
    async fn replace(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        generation: i64,
        ids: &[String],
        roots: Vec<Json>,
        #[cfg(feature = "mongodb")] readers: &[mongo::Reader<'_>],
    ) -> Result<()> {
        let mut children = Vec::with_capacity(self.children.len());
        for sql in &self.children {
            let rows: Vec<Json> = sqlx::query_scalar(AssertSqlSafe(sql.as_str()))
                .bind(ids)
                .bind(self.source_rows + 1)
                .fetch_all(&mut **tx)
                .await
                .map_err(database)?;
            if rows.len() > self.source_rows as usize {
                return Err("source row limit exceeded".into());
            }
            children.push(rows);
        }
        let snapshot = serde_json::Map::new();
        #[cfg(feature = "mongodb")]
        let snapshot = {
            let mut snapshot = snapshot;
            for reader in readers {
                reader
                    .acquire(&roots, &children, self.source_rows, &mut snapshot)
                    .await?;
            }
            snapshot
        };
        let rows = self.project(roots, children, snapshot)?;
        sqlx::query(
            "INSERT INTO public.cohesive_paged_documents(scope,root,body)
                     SELECT $1,root,body FROM unnest($2::text[],$3::jsonb[]) AS docs(root,body)
                     ON CONFLICT(scope,root) DO UPDATE SET body=EXCLUDED.body
                     WHERE cohesive_paged_documents.body IS DISTINCT FROM EXCLUDED.body",
        )
        .bind(generation)
        .bind(ids)
        .bind(rows)
        .execute(&mut **tx)
        .await
        .map_err(database)?;
        Ok(())
    }
}
