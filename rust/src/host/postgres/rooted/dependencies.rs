//! Membership storage and current-owner discovery for rooted generations.
use super::{BackfillPlan, Json, PageWrite, Postgres, Result, Transaction, database};
use sqlx::AssertSqlSafe;
use std::sync::LazyLock;

pub(super) struct Generation {
    pub id: i64,
    pub sources: Vec<String>,
}

// Only a live, unconditional B-tree with the column's own deterministic text
// equality qualifies. INCLUDE and trailing keys alone cannot support the seek.
// The source comparison uses native equality. Output order is always ordinal.
const INDEXES: &str = r#"
    SELECT DISTINCT c.relname::text,a.attname::text
    FROM unnest($1::text[], $2::text[]) AS needs(t,k)
    JOIN pg_catalog.pg_class c ON c.relname::text=needs.t AND c.relnamespace='public'::regnamespace
    JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attname::text=needs.k
    JOIN pg_catalog.pg_collation col ON col.oid=a.attcollation
    JOIN pg_catalog.pg_index i ON i.indrelid=c.oid AND i.indkey[0]=a.attnum
    JOIN pg_catalog.pg_opclass op ON op.oid=i.indclass[0]
    JOIN pg_catalog.pg_am am ON am.oid=op.opcmethod
    WHERE a.atttypid='text'::regtype AND NOT a.attisdropped AND col.collisdeterministic
      AND i.indcollation[0]=a.attcollation AND am.amname='btree'
      AND op.opcnamespace='pg_catalog'::regnamespace AND op.opcname='text_ops'
      AND i.indisvalid AND i.indisready AND i.indislive AND i.indpred IS NULL"#;

impl BackfillPlan {
    pub(super) async fn qualified(
        &self,
        tx: &mut Transaction<'_, Postgres>,
    ) -> Result<Vec<String>> {
        if self.candidates.is_empty() {
            return Ok(Vec::new());
        }
        let (tables, columns): (Vec<_>, Vec<_>) = self
            .candidates
            .values()
            .flat_map(|r| r.indexes.iter().map(|(t, k)| (t.as_str(), k.as_str())))
            .unzip();
        let found: Vec<(String, String)> = sqlx::query_as(INDEXES)
            .bind(tables)
            .bind(columns)
            .fetch_all(&mut **tx)
            .await
            .map_err(database)?;
        Ok(self
            .candidates
            .iter()
            .filter(|(_, r)| r.indexes.iter().all(|key| found.contains(key)))
            .map(|(name, _)| name.clone())
            .collect())
    }

    pub(super) async fn check_routes(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        pinned: &[String],
    ) -> Result<()> {
        if pinned.is_empty() {
            return Ok(());
        }
        let available = self.qualified(tx).await?;
        if let Some(input) = pinned.iter().find(|i| !available.contains(i)) {
            return Err(format!(
                "{input}: restore the pinned source lookup index or rebuild the view"
            ));
        }
        Ok(())
    }

    /// Bind once after locking the generation. Only grouped membership is
    /// frozen. The source route still observes current rows on every seek.
    pub(super) async fn owners<'a>(
        &'a self,
        tx: &mut Transaction<'_, Postgres>,
        generation: &Generation,
        input: &'a str,
        keys: &'a [String],
        size: i64,
    ) -> Result<Owners<'a>> {
        if generation.sources.iter().any(|i| i == input) {
            let route = self.candidates.get(input).ok_or("unknown pinned lookup")?;
            return Ok(Owners::Source(&route.sql, keys, size));
        }
        if !self.grouped() {
            return Ok(Owners::Edges(generation.id, input, keys, size));
        }
        sqlx::query(GROUPED)
            .bind(generation.id)
            .bind(keys)
            .bind(input)
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        // FETCH requires a literal count. Only the admitted positive page
        // size is rendered. Names, lookup keys and scope stay bound.
        Ok(Owners::Grouped(format!(
            "FETCH FORWARD {size} FROM cohesive_owners"
        )))
    }
}

// One ordered GIN membership search for the entire delivery. The unique
// (scope,root) key deduplicates before/after matches. The generation gate
// excludes competing writers. Our own updates touch only visited owners.
// NO SCROLL and implicit WITHOUT HOLD release the portal on commit/rollback.
const GROUPED: &str = "DECLARE cohesive_owners NO SCROLL CURSOR FOR
    SELECT root FROM public.cohesive_paged_groups
    WHERE scope=$1 AND keys && ARRAY(
        SELECT jsonb_build_array($3::text,k)::text FROM unnest($2::text[]) AS x(k))
    ORDER BY root";

pub(super) enum Owners<'a> {
    Source(&'a str, &'a [String], i64),
    Edges(i64, &'a str, &'a [String], i64),
    Grouped(String),
}

impl Owners<'_> {
    pub(super) async fn next(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        cursor: &str,
    ) -> Result<Vec<String>> {
        let query = match self {
            Self::Source(sql, keys, size) => sqlx::query_scalar(AssertSqlSafe(*sql))
                .bind(cursor)
                .bind(*keys)
                .bind(*size),
            Self::Edges(id, input, keys, size) => sqlx::query_scalar(REVERSE)
                .bind(*id)
                .bind(cursor)
                .bind(*size)
                .bind(*keys)
                .bind(*input),
            Self::Grouped(fetch) => sqlx::query_scalar(AssertSqlSafe(fetch.as_str())),
        };
        query.fetch_all(&mut **tx).await.map_err(database)
    }
}

// Include every refreshed owner to clear the last lost key. Avoid locking
// unchanged rows during live refresh. A private conflict forces a short count.
const PACK: &str = r#"packed AS (
    SELECT r COLLATE "C" AS root,
      array_agg(jsonb_build_array(i,k)::text ORDER BY i COLLATE "C",k COLLATE "C") AS keys
    FROM unnest($3::text[], $4::text[], $5::text[]) AS d(i,k,r) GROUP BY r COLLATE "C"
), wanted AS (
    SELECT id AS root,coalesce(p.keys,ARRAY[]::text[]) AS keys
    FROM unnest($2::text[]) AS x(id) LEFT JOIN packed p ON p.root=id
)
INSERT INTO public.cohesive_paged_groups AS g(scope,root,keys)
SELECT $1,w.root,w.keys FROM wanted w
WHERE NOT $6 OR NOT EXISTS (
    SELECT FROM public.cohesive_paged_groups old
    WHERE old.scope=$1 AND old.root=w.root AND old.keys=w.keys)
ON CONFLICT(scope,root) DO UPDATE SET keys=excluded.keys
WHERE $6 AND g.keys IS DISTINCT FROM excluded.keys"#;

// The page owns all affected rows under the generation lock. A grouped
// refresh can reconcile the document and its membership in one statement.
// The two writes target different tables and neither reads the other's data.
// Only private appends require an exact document count, so keep those separate.
fn refresh(documents: usize) -> String {
    format!(
        "INSERT INTO public.cohesive_paged_documents(scope,root,body)
             SELECT $1,root,body FROM unnest($2::text[],${documents}::jsonb[]) AS docs(root,body)
             ON CONFLICT(scope,root) DO UPDATE SET body=EXCLUDED.body
             WHERE cohesive_paged_documents.body IS DISTINCT FROM EXCLUDED.body"
    )
}

static REFRESH: LazyLock<String> = LazyLock::new(|| refresh(3));
static REFRESH_GROUP: LazyLock<String> =
    LazyLock::new(|| format!("WITH refreshed AS ({}), {PACK}", refresh(7)));
static APPEND_GROUP: LazyLock<String> = LazyLock::new(|| format!("WITH {PACK}"));

impl BackfillPlan {
    pub(super) async fn persist(
        &self,
        mode: PageWrite,
        tx: &mut Transaction<'_, Postgres>,
        generation: &Generation,
        ids: &[String],
        rows: Vec<Json>,
        dependencies: &mut Vec<(&str, String, String)>,
    ) -> Result<()> {
        let stored = generation.sources.len() < self.lookup_count;
        let grouped = stored && self.grouped();
        let refresh = matches!(mode, PageWrite::Refresh);
        let scope = generation.id;
        if !(refresh && grouped) {
            let sql = if refresh {
                REFRESH.as_str()
            } else {
                "INSERT INTO public.cohesive_paged_documents(scope,root,body)
             SELECT $1,root,body FROM unnest($2::text[],$3::jsonb[]) AS docs(root,body)"
            };
            let written = sqlx::query(AssertSqlSafe(sql))
                .bind(scope)
                .bind(ids)
                .bind(&rows)
                .execute(&mut **tx)
                .await
                .map_err(database)?
                .rows_affected();
            if !refresh && written != ids.len() as u64 {
                return Err("incomplete rooted page write".into());
            }
        }
        if !stored {
            return Ok(());
        }
        // Intermediate requests can be dropped only after the last dependent read.
        dependencies.retain(|(name, _, _)| !generation.sources.iter().any(|s| s == name));
        if !grouped && !refresh && dependencies.is_empty() {
            return Ok(());
        }
        let mut inputs = Vec::with_capacity(dependencies.len());
        let mut keys = Vec::with_capacity(dependencies.len());
        let mut owners = Vec::with_capacity(dependencies.len());
        for (input, key, owner) in dependencies.iter() {
            inputs.push(*input);
            keys.push(key.as_str());
            owners.push(owner.as_str());
        }
        if grouped {
            let sql = if refresh {
                &REFRESH_GROUP
            } else {
                &APPEND_GROUP
            };
            let query = sqlx::query(AssertSqlSafe(sql.as_str()))
                .bind(scope)
                .bind(ids)
                .bind(inputs)
                .bind(keys)
                .bind(owners)
                .bind(refresh);
            let query = if refresh { query.bind(&rows) } else { query };
            let result = query.execute(&mut **tx).await.map_err(database)?;
            if !refresh && result.rows_affected() != ids.len() as u64 {
                return Err("incomplete rooted dependency group write".into());
            }
            return Ok(());
        }
        let query = match mode {
            // collect_keys deduplicates (lookup, root) per input. Let a conflict
            // fail the page instead of hiding a broken scan or acquisition plan.
            PageWrite::Append => sqlx::query(
                "INSERT INTO public.cohesive_paged_dependencies(scope,input_id,lookup,root)
             SELECT $1,i,k,r FROM unnest($2::text[],$3::text[],$4::text[]) AS refs(i,k,r)",
            )
            .bind(scope),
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
            .bind(scope)
            .bind(ids),
        };
        let result = query
            .bind(inputs)
            .bind(keys)
            .bind(owners)
            .execute(&mut **tx)
            .await
            .map_err(database)?;
        if matches!(mode, PageWrite::Append) && result.rows_affected() != dependencies.len() as u64
        {
            return Err("incomplete rooted dependency write".into());
        }
        Ok(())
    }
}

// Seek each changed identity independently, then union at most two bounded
// pages. A shared owner is visited once even if both identities match.
const REVERSE: &str = "SELECT DISTINCT d.root FROM unnest($4::text[]) AS keys(lookup)
    CROSS JOIN LATERAL (
        SELECT root FROM public.cohesive_paged_dependencies
        WHERE scope=$1 AND input_id=$5 AND lookup=keys.lookup AND root>$2
        ORDER BY root LIMIT $3
    ) AS d ORDER BY d.root LIMIT $3";
