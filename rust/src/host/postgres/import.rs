//! Offline document writes into one installed PostgreSQL authority.
//! Projection is pure. Reference checks, conflicts and publication belong
//! to one transaction. Invocations use the ordinary receipt protocol.
use super::{
    Occurrence, PostgresApplication, Result, Step, concurrency, database, infra::ImportMode,
};
use serde_json::{Value as Json, json};

impl PostgresApplication {
    /// Apply a declared write or transition document to an existing installation.
    /// An upsert replaces the entire row. Identical bodies retain their version.
    /// # Errors
    /// Reject a seed, incompatible store, missing reference, duplicate insert,
    /// invalid document, conflicting occurrence, rejected transition or
    /// database error. A lost commit acknowledgement is
    /// ambiguous. Invocations can retry with the same occurrence IDs. Reconcile
    /// whole-row writes before resubmitting.
    pub async fn import_json(&self, bytes: &[u8]) -> Result<()> {
        let binding = self.deployment.as_ref().ok_or("expected deployment")?;
        if binding.imports.iter().any(|m| m.mode == ImportMode::Seed) {
            return Err("import requires insert, upsert or invoke mappings".into());
        }
        let batch = self.app.import_rows(&binding.imports, bytes)?;
        let mut tx = self.pool.begin().await.map_err(database)?;

        // Respect serialized commands from their first observation. Take
        // gates in stable address order before any table-level write lock.
        let mut gates = batch
            .rows
            .iter()
            .map(|w| (w.root, w.key.as_str()))
            .chain(batch.calls.iter().map(|c| (c.root, c.key.as_str())))
            .filter(|(root, _)| self.app.serialized_root(*root))
            .map(|(root, key)| (self.app.root(root).entity.as_str(), key))
            .collect::<Vec<_>>();
        gates.sort_unstable();
        gates.dedup();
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

        // Every row observes earlier writes on the same connection. A
        // rejection aborts even the receipts of earlier successful rows.
        for call in batch.calls {
            self.invoke_import(&mut tx, &call)
                .await
                .map_err(|why| format!("{}: {why}", call.origin))?;
        }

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
                ImportMode::Seed | ImportMode::Invoke(_) => {
                    return Err("expected a whole-row write".into());
                }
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

    async fn invoke_import(
        &self,
        tx: &mut sqlx::Transaction<'static, sqlx::Postgres>,
        call: &crate::plan::import::Call,
    ) -> Result<()> {
        let op = self.app.operation(
            Occurrence::imported(&call.occurrence),
            call.operation,
            &call.key,
            &call.args,
        )?;
        let decision = op
            .execute(Step::in_document(self, tx))
            .await?
            .ok_or("missing transition subject")?;
        if decision["applied"] != true {
            return Err(format!("transition rejected ({})", decision["outcome"]));
        }
        Ok(())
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
