//! Offline document writes into one installed PostgreSQL authority.
//! Projection is pure. Reference checks, conflicts and publication belong
//! to one transaction. No transition, workflow or receipt is synthesized.
use super::{PostgresApplication, Result, concurrency, database, infra::ImportMode};
use serde_json::{Value as Json, json};

impl PostgresApplication {
    /// Apply a declared insert/upsert document to an existing installation.
    /// An upsert replaces the entire row. Identical bodies retain their version.
    /// # Errors
    /// Reject a seed, incompatible store, missing reference, duplicate insert,
    /// invalid document or database error. A lost commit acknowledgement is
    /// ambiguous. Reconcile the store before resubmitting the document.
    pub async fn import_json(&self, bytes: &[u8]) -> Result<()> {
        let binding = self.deployment.as_ref().ok_or("expected deployment")?;
        if binding.imports.iter().any(|m| m.mode == ImportMode::Seed) {
            return Err("import requires insert or upsert mappings".into());
        }
        let batch = self.app.import_rows(&binding.imports, bytes)?;
        let mut tx = self.pool.begin().await.map_err(database)?;

        // Respect serialized commands from their first observation. Take
        // gates in stable address order before any table-level write lock.
        let mut gates = batch
            .rows
            .iter()
            .filter(|w| self.app.serialized_root(w.root))
            .map(|w| (self.app.root(w.root).entity.as_str(), w.key.as_str()))
            .collect::<Vec<_>>();
        gates.sort_unstable();
        for (root, key) in gates {
            concurrency::lock(&mut tx, self.partition(), root, key).await?;
        }

        // This is a maintenance operation. Readers can continue. Fence
        // competing writers through the reference check and publication.
        sqlx::query("LOCK TABLE cohesive.deployment IN SHARE MODE")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        sqlx::query("LOCK TABLE cohesive.entities IN SHARE ROW EXCLUSIVE MODE")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        self.inspect_transaction(&mut tx).await?.verify()?;

        if !batch.required.is_empty() {
            let required = batch
                .required
                .into_iter()
                .map(|((root, key), origin)| {
                    json!({
                        "root": root, "key": key,
                        "route": self.route(&root, &key), "origin": origin
                    })
                })
                .collect();
            let missing: Option<String> = sqlx::query_scalar(
                "SELECT r.origin FROM jsonb_to_recordset($1) AS r(root text, key text, route text[], origin text)
                 WHERE NOT EXISTS (SELECT 1 FROM cohesive.entities e
                   WHERE e.root=r.root AND e.route=r.route AND e.key=r.key)
                 ORDER BY r.origin COLLATE \"C\" LIMIT 1")
                .bind(Json::Array(required))
                .fetch_optional(&mut *tx)
                .await
                .map_err(database)?;
            if let Some(origin) = missing {
                return Err(format!("{origin}: unresolved reference"));
            }
        }

        // One set-based statement per nonempty root, in linked order.
        // Preserve the ordinal of replacements and the document order
        // of newly inserted rows. The primary key also fences concurrent creation.
        for rows in batch.rows.chunk_by(|a, b| a.root == b.root) {
            let root = &self.app.root(rows[0].root).entity;
            let values = rows
                .iter()
                .map(|row| {
                    json!({
                        "key":row.key, "route":self.route(root,&row.key), "body":row.body
                    })
                })
                .collect();
            let replace = match rows[0].mode {
                ImportMode::Seed => return Err("unexpected seed in import".into()),
                ImportMode::Insert => false,
                ImportMode::Upsert => true,
            };
            let result = sqlx::query(WRITE)
                .bind(root)
                .bind(Json::Array(values))
                .bind(replace)
                .execute(&mut *tx)
                .await
                .map_err(database)?;
            // An insert is all-or-nothing. A conflicting row failed the
            // replacement guard, so roll back even earlier successful roots.
            if !replace && result.rows_affected() != rows.len() as u64 {
                return Err(format!("{root}: insert identity already exists"));
            }
        }
        tx.commit().await.map_err(database)
    }
}

const WRITE: &str = "INSERT INTO cohesive.entities AS current_row(root,key,route,body)
    SELECT $1, item.key,item.route,item.body
    FROM jsonb_array_elements($2) WITH ORDINALITY AS doc(value, position)
    CROSS JOIN LATERAL jsonb_to_record(doc.value) AS item(key text,route text[],body jsonb)
    ORDER BY doc.position
    ON CONFLICT(root,route,key) DO UPDATE
    SET body=EXCLUDED.body, version=current_row.version+1
    WHERE $3 AND current_row.body IS DISTINCT FROM EXCLUDED.body";
