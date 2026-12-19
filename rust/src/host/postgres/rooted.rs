//! A generation is either building (last committed identity, initially
//! empty) or published (NULL). Readers see one revision in one statement.
//! The source must stay stable across pages, including retries.
use super::{
    ConnectOptions, Json, Result, database, postgres_options, qualification::verify_table,
};
#[cfg(feature = "mongodb")]
use crate::host::mongo;
use crate::{
    BackfillPlan,
    plan::{
        rooted::{Acquisition, RootedImpact},
        runtime::{RootedCheckpoint, RootedStatus},
    },
};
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
);
ALTER TABLE public.cohesive_paged_generations
    ADD COLUMN IF NOT EXISTS indexed boolean NOT NULL DEFAULT false;
CREATE TABLE IF NOT EXISTS public.cohesive_paged_dependencies(
    scope bigint NOT NULL,
    input_id text COLLATE "C" NOT NULL,
    lookup text COLLATE "C" NOT NULL,
    root text COLLATE "C" NOT NULL,
    PRIMARY KEY(scope,input_id,lookup,root),
    FOREIGN KEY(scope,root) REFERENCES public.cohesive_paged_documents ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS cohesive_paged_owner
    ON public.cohesive_paged_dependencies(scope,root);"#;

// Child bags and local scalar targets share one bounded SQL contract.
// Probe one past the limit so a partial result cannot be published.
async fn related(
    tx: &mut Transaction<'_, Postgres>,
    sql: &str,
    ids: &[String],
    limit: i64,
) -> Result<Vec<Json>> {
    if ids.is_empty() {
        return Ok(Vec::new());
    }
    let rows: Vec<Json> = sqlx::query_scalar(AssertSqlSafe(sql))
        .bind(ids)
        .bind(limit + 1)
        .fetch_all(&mut **tx)
        .await
        .map_err(database)?;
    if rows.len() > limit as usize {
        return Err("source row limit exceeded".into());
    }
    Ok(rows)
}

/// Only a private page scanned strictly beyond its locked checkpoint
/// can assume that none of its owners have previously been written.
#[derive(Clone, Copy)]
enum PageWrite {
    Append,
    Refresh,
}

async fn persist_dependencies(
    mode: PageWrite,
    tx: &mut Transaction<'_, Postgres>,
    generation: i64,
    ids: &[String],
    dependencies: &[(&str, String, String)],
) -> Result<()> {
    if matches!(mode, PageWrite::Append) && dependencies.is_empty() {
        return Ok(());
    }
    let mut inputs = Vec::with_capacity(dependencies.len());
    let mut keys = Vec::with_capacity(dependencies.len());
    let mut owners = Vec::with_capacity(dependencies.len());
    for (input, key, owner) in dependencies {
        inputs.push(*input);
        keys.push(key.as_str());
        owners.push(owner.as_str());
    }
    let query = match mode {
        // collect_keys deduplicates (lookup, root) per input. Let a conflict
        // fail the page instead of hiding a broken scan or acquisition plan.
        PageWrite::Append => sqlx::query(
            "INSERT INTO public.cohesive_paged_dependencies(scope,input_id,lookup,root)
             SELECT $1,i,k,r FROM unnest($2::text[],$3::text[],$4::text[]) AS refs(i,k,r)",
        )
        .bind(generation),
        // Even an unchanged document can switch between absent targets.
        // An empty wanted set removes the last edge for these owners.
        PageWrite::Refresh => sqlx::query(
            r#"WITH wanted AS (
             SELECT i COLLATE "C" AS input_id, k COLLATE "C" AS lookup, r COLLATE "C" AS root
             FROM unnest($3::text[],$4::text[],$5::text[]) AS refs(i,k,r)
           ), obsolete AS (
             SELECT input_id,lookup,root FROM public.cohesive_paged_dependencies
             WHERE scope=$1 AND root=ANY($2)
             EXCEPT SELECT * FROM wanted
           ), removed AS (
             DELETE FROM public.cohesive_paged_dependencies d USING obsolete o
             WHERE d.scope=$1 AND (d.input_id,d.lookup,d.root)=(o.input_id,o.lookup,o.root)
           )
           INSERT INTO public.cohesive_paged_dependencies(scope,input_id,lookup,root)
           SELECT $1,input_id,lookup,root FROM wanted ON CONFLICT DO NOTHING"#,
        )
        .bind(generation)
        .bind(ids),
    };
    let result = query
        .bind(inputs)
        .bind(keys)
        .bind(owners)
        .execute(&mut **tx)
        .await
        .map_err(database)?;
    if matches!(mode, PageWrite::Append) && result.rows_affected() != dependencies.len() as u64 {
        return Err("incomplete rooted dependency write".into());
    }
    Ok(())
}

// Seek each changed identity independently, then union at most two bounded
// pages. A shared owner is visited once even if both identities match.
const REVERSE: &str = "SELECT DISTINCT d.root FROM unnest($4::text[]) AS keys(lookup)
    CROSS JOIN LATERAL (
        SELECT root FROM public.cohesive_paged_dependencies
        WHERE scope=$1 AND input_id=$5 AND lookup=keys.lookup AND root>$2
        ORDER BY root LIMIT $3
    ) AS d ORDER BY d.root LIMIT $3";

async fn connect(url: &str) -> Result<PgConnection> {
    postgres_options(url)?.connect().await.map_err(database)
}

// A NULL cursor promotes the candidate. Check the actual new value in
// the page transaction so a suppressed update cannot silently retire the
// previous publication or cause an endless replay of the same page.
async fn checkpoint(
    tx: &mut Transaction<'_, Postgres>,
    generation: i64,
    next: Option<&str>,
) -> Result<()> {
    let saved: Option<Option<String>> = sqlx::query_scalar(
        "UPDATE public.cohesive_paged_generations SET last_root=$2
         WHERE id=$1 AND last_root IS NOT NULL RETURNING last_root",
    )
    .bind(generation)
    .bind(next)
    .fetch_optional(&mut **tx)
    .await
    .map_err(database)?;
    if saved.as_ref().map(|cursor| cursor.as_deref()) != Some(next) {
        return Err("rooted checkpoint was not persisted".into());
    }
    Ok(())
}

impl BackfillPlan {
    /// Install generation storage and mark pre-index generations for rebuild.
    /// Upgrade all writers together before using reverse lookup delivery.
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

    /// Observe the published and pending generations of this exact revision
    /// in one statement. No source tables or MongoDB bindings are consulted.
    /// This observation is advisory. A build always reads its own locked cursor.
    /// # Errors
    /// Fails for a blank instance name or an unavailable generation store.
    pub async fn status(&self, url: &str, name: &str) -> Result<Json> {
        if name.trim().is_empty() {
            return Err("expected a named view".into());
        }
        let mut db = connect(url).await?;
        let generations: Vec<(String, Option<String>)> = sqlx::query_as(
            "SELECT id::text,last_root FROM public.cohesive_paged_generations
             WHERE name=$1 AND revision=$2",
        )
        .bind(name)
        .bind(self.revision())
        .fetch_all(&mut db)
        .await
        .map_err(database)?;
        let mut status = RootedStatus {
            name: name.into(),
            revision: self.revision().into(),
            published: None,
            pending: None,
        };
        for (generation, cursor) in generations {
            match cursor {
                None => status.published = Some(generation),
                Some(key) => {
                    status.pending = Some(RootedCheckpoint {
                        generation,
                        last_root: (!key.is_empty()).then_some(key),
                    })
                }
            }
        }
        Ok(serde_json::json!(status))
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

    /// Refresh direct or reverse-dependent roots from current committed inputs. The caller delivers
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
        let impact = self.impact(bytes)?;
        self.validate_refresh(resources, name, size)?;
        #[cfg(feature = "mongodb")]
        return mongo::with_readers(&self.documents, resources, async |readers| {
            self.refresh(url, name, size, &impact, readers).await
        })
        .await;
        #[cfg(not(feature = "mongodb"))]
        self.refresh(url, name, size, &impact).await
    }

    async fn refresh(
        &self,
        url: &str,
        name: &str,
        size: i64,
        impact: &RootedImpact,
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
        let (generation, indexed): (i64, bool) = sqlx::query_as(
            "SELECT id,indexed FROM public.cohesive_paged_generations
             WHERE name=$1 AND revision=$2 AND last_root IS NULL FOR UPDATE",
        )
        .bind(name)
        .bind(self.revision())
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?
        .ok_or("no published generation for this revision")?;
        if !indexed && self.tracks_dependencies() {
            return Err("rebuild required for lookup dependencies".into());
        }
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
        let mut direct = impact.keys.chunks(size as usize);
        let mut cursor = String::new();
        loop {
            let batch: Vec<String>;
            let page = if let Some(input) = &impact.lookup {
                batch = sqlx::query_scalar(REVERSE)
                    .bind(generation)
                    .bind(&cursor)
                    .bind(size)
                    .bind(&impact.keys)
                    .bind(input)
                    .fetch_all(&mut *tx)
                    .await
                    .map_err(database)?;
                let Some(last) = batch.last() else { break };
                cursor.clone_from(last);
                batch.as_slice()
            } else if let Some(ids) = direct.next() {
                ids
            } else {
                break;
            };
            let roots: Vec<Json> = sqlx::query_scalar(AssertSqlSafe(self.by_keys.as_str()))
                .bind(page)
                .bind(page.len() as i64 + 1)
                .fetch_all(&mut *tx)
                .await
                .map_err(database)?;
            let ids = self.keys(&roots)?;
            // Direct pages have at most two keys in change order. Reverse
            // pages and point results are both sorted under C collation.
            let requested = |id| {
                if impact.lookup.is_some() {
                    page.binary_search(id).is_ok()
                } else {
                    page.contains(id)
                }
            };
            if ids.iter().any(|id| !requested(id)) || ids.windows(2).any(|w| w[0] >= w[1]) {
                return Err("unexpected or repeated root in refresh".into());
            }
            let missing: Vec<_> = page
                .iter()
                .filter(|id| ids.binary_search(id).is_err())
                .collect();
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
                    PageWrite::Refresh,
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
        let (generation, indexed, cursor): (i64, bool, String) = sqlx::query_as(
            "INSERT INTO public.cohesive_paged_generations(name,revision,last_root,indexed)
             VALUES($1,$2,'',true)
             ON CONFLICT (name,revision) WHERE last_root IS NOT NULL
             DO UPDATE SET name=excluded.name RETURNING id,indexed,last_root",
        )
        .bind(name)
        .bind(self.revision())
        .fetch_one(&mut *tx)
        .await
        .map_err(database)?;
        if !indexed && self.tracks_dependencies() {
            return Err("legacy partial build requires a fresh view name".into());
        }
        // The upsert holds the candidate lock. A separate statement now
        // sees the last committed page even if we waited for another worker.
        // This indexed boundary check is independent of source availability.
        let last: Option<String> = sqlx::query_scalar(
            "SELECT root FROM public.cohesive_paged_documents
             WHERE scope=$1 ORDER BY root DESC LIMIT 1",
        )
        .bind(generation)
        .fetch_optional(&mut *tx)
        .await
        .map_err(database)?;
        if last.as_deref().unwrap_or_default() != cursor {
            return Err("rooted checkpoint does not match staged documents".into());
        }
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
            checkpoint(&mut tx, generation, None).await?;
            tx.commit().await.map_err(database)?;
            return Ok(false);
        }
        let ids = self.keys(&roots)?;
        let written = self
            .replace(
                PageWrite::Append,
                &mut tx,
                generation,
                &ids,
                roots,
                #[cfg(feature = "mongodb")]
                readers,
            )
            .await?;
        // Private scan pages append strictly after the cursor. Every
        // requested root must produce one newly written document.
        if written != ids.len() as u64 {
            return Err("incomplete rooted page write".into());
        }
        checkpoint(&mut tx, generation, ids.last().map(String::as_str)).await?;
        tx.commit().await.map_err(database)?;
        Ok(true)
    }

    // Pages and deliveries have different transaction boundaries, but hydration,
    // row limits, ordering, optional joins and document writes must agree.
    async fn replace(
        &self,
        mode: PageWrite,
        tx: &mut Transaction<'_, Postgres>,
        generation: i64,
        ids: &[String],
        roots: Vec<Json>,
        #[cfg(feature = "mongodb")] readers: &[mongo::Reader<'_>],
    ) -> Result<u64> {
        let mut children = Vec::with_capacity(self.children.len());
        for sql in &self.children {
            children.push(related(tx, sql, ids, self.source_rows).await?);
        }
        let mut snapshot = serde_json::Map::new();
        let mut dependencies = Vec::new();
        for step in &self.order {
            let request = match *step {
                Acquisition::Table(i) => &self.lookups[i].request,
                Acquisition::Document(i) => &self.documents[i].request,
            };
            let keys = request.collect_keys(&roots, &children, &snapshot, &mut dependencies)?;
            let rows = match *step {
                Acquisition::Table(i) => {
                    let ids: Vec<_> = keys.into_iter().map(str::to_owned).collect();
                    related(tx, &self.lookups[i].sql, &ids, self.source_rows).await?
                }
                #[cfg(feature = "mongodb")]
                Acquisition::Document(i) => readers[i].acquire(keys, self.source_rows).await?,
                #[cfg(not(feature = "mongodb"))]
                Acquisition::Document(_) => return Err("MongoDB feature required".into()),
            };
            snapshot.insert(request.input.clone(), Json::Array(rows));
        }
        let rows = self.project(roots, children, snapshot)?;
        let write = sqlx::query(match mode {
            PageWrite::Append => {
                "INSERT INTO public.cohesive_paged_documents(scope,root,body)
                     SELECT $1,root,body FROM unnest($2::text[],$3::jsonb[]) AS docs(root,body)"
            }
            PageWrite::Refresh => {
                "INSERT INTO public.cohesive_paged_documents(scope,root,body)
                     SELECT $1,root,body FROM unnest($2::text[],$3::jsonb[]) AS docs(root,body)
                     ON CONFLICT(scope,root) DO UPDATE SET body=EXCLUDED.body
                     WHERE cohesive_paged_documents.body IS DISTINCT FROM EXCLUDED.body"
            }
        })
        .bind(generation)
        .bind(ids)
        .bind(rows)
        .execute(&mut **tx)
        .await
        .map_err(database)?;
        if self.tracks_dependencies() {
            persist_dependencies(mode, tx, generation, ids, &dependencies).await?;
        }
        Ok(write.rows_affected())
    }
}
