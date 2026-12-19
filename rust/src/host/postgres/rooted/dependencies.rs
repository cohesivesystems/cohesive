//! Membership storage and current-owner discovery for rooted generations.
use super::{BackfillPlan, PageWrite, Postgres, Result, Transaction, database};
use sqlx::AssertSqlSafe;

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

    pub(super) async fn owners(
        &self,
        tx: &mut Transaction<'_, Postgres>,
        generation: &Generation,
        input: &str,
        keys: &[String],
        cursor: &str,
        size: i64,
    ) -> Result<Vec<String>> {
        let query = if generation.sources.iter().any(|i| i == input) {
            let route = self.candidates.get(input).ok_or("unknown pinned lookup")?;
            sqlx::query_scalar(AssertSqlSafe(route.sql.as_str()))
                .bind(cursor)
                .bind(keys)
                .bind(size)
        } else {
            sqlx::query_scalar(if self.grouped() { GROUPED } else { REVERSE })
                .bind(generation.id)
                .bind(cursor)
                .bind(size)
                .bind(keys)
                .bind(input)
        };
        query.fetch_all(&mut **tx).await.map_err(database)
    }
}

// JSON pairs have unambiguous escaping even for user keys containing separators.
// One row per owner deduplicates both keys before applying the cursor and limit.
const GROUPED: &str = r#"SELECT root FROM public.cohesive_paged_groups
    WHERE scope=$1 AND root>$2 AND keys && ARRAY(
        SELECT jsonb_build_array($5::text,k)::text FROM unnest($4::text[]) AS x(k))
    ORDER BY root LIMIT $3"#;

// Include every refreshed owner to clear the last lost key. Avoid locking
// unchanged rows during live refresh. A private conflict forces a short count.
const PACK: &str = r#"WITH packed AS (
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

pub(super) async fn persist_dependencies(
    grouped: bool,
    mode: PageWrite,
    tx: &mut Transaction<'_, Postgres>,
    generation: i64,
    ids: &[String],
    dependencies: &[(&str, String, String)],
) -> Result<()> {
    if !grouped && matches!(mode, PageWrite::Append) && dependencies.is_empty() {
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
    if grouped {
        let refresh = matches!(mode, PageWrite::Refresh);
        let result = sqlx::query(PACK)
            .bind(generation)
            .bind(ids)
            .bind(inputs)
            .bind(keys)
            .bind(owners)
            .bind(refresh)
            .execute(&mut **tx)
            .await
            .map_err(database)?;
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
