//! Offline document writes into one installed PostgreSQL authority.
//! Projection is pure. Reference checks, conflicts and publication belong
//! to each declared transaction. Invocations use the ordinary receipt protocol.
use super::{
    Occurrence, PostgresApplication, Result, Step, database,
    infra::{ImportMode, ImportUnit, Isolation},
};
use crate::plan::import::Batch;
use serde_json::{Value as Json, json};
use std::collections::BTreeMap;

impl PostgresApplication {
    /// Apply a declared write or transition document to an existing installation.
    /// The full input is validated before any unit starts. After a failed
    /// unit, earlier committed units remain visible and later ones never start.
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
        let scope = binding.imports[0].scope.as_ref();
        let isolation = scope.map_or(Isolation::ReadCommitted, |s| s.isolation);
        let unit = scope.map_or(&ImportUnit::Document, |s| &s.unit);
        for (i, group) in self.groups(batch, unit).into_iter().enumerate() {
            self.apply_group(group, isolation)
                .await
                .map_err(|why| format!("import unit {} ({i} earlier committed): {why}", i + 1))?;
        }
        Ok(())
    }

    // Partition grouping follows first encounter, never lexical key order.
    // Keep source order within each group. Different entity tables do not
    // share a partition even if their physical components happen to match.
    fn groups(&self, batch: Batch, unit: &ImportUnit) -> Vec<Batch> {
        if *unit == ImportUnit::Document || (batch.rows.is_empty() && batch.calls.is_empty()) {
            return vec![batch];
        }
        let mut groups: Vec<Batch> = Vec::new();
        let mut partitions = BTreeMap::new();
        let mut index = |position: usize, root: usize, key: &str, groups: &mut Vec<Batch>| {
            let slot = match unit {
                ImportUnit::Row => position,
                ImportUnit::Batch(size) => position / *size as usize,
                ImportUnit::Partition => {
                    let route: Vec<_> = self
                        .route(&self.app.root(root).entity, key)
                        .into_iter()
                        .map(str::to_owned)
                        .collect();
                    *partitions.entry((root, route)).or_insert(groups.len())
                }
                ImportUnit::Document => 0,
            };
            if slot == groups.len() {
                groups.push(Batch::default());
            }
            slot
        };
        // Calls and raw writes are mutually exclusive by admission.
        for (i, row) in batch.rows.into_iter().enumerate() {
            let slot = index(i, row.root, &row.key, &mut groups);
            groups[slot].rows.push(row);
        }
        for (i, call) in batch.calls.into_iter().enumerate() {
            let slot = index(i, call.root, &call.key, &mut groups);
            groups[slot].calls.push(call);
        }
        groups
    }

    async fn apply_group(&self, batch: Batch, isolation: Isolation) -> Result<()> {
        let subjects = batch
            .rows
            .iter()
            .map(|w| (w.root, w.key.as_str()))
            .chain(batch.calls.iter().map(|c| (c.root, c.key.as_str())));
        let mut tx = self.begin_scope(isolation, subjects).await?;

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
        for call in &batch.calls {
            self.invoke_import(&mut tx, call)
                .await
                .map_err(|why| format!("{}: {why}", call.origin))?;
        }

        self.write_rows(&mut tx, &batch).await?;
        let required: BTreeMap<_, _> = batch.rows.into_iter().flat_map(|w| w.required).collect();
        if !required.is_empty() {
            let required = required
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

        tx.commit().await.map_err(database)
    }

    async fn write_rows(
        &self,
        tx: &mut sqlx::Transaction<'_, sqlx::Postgres>,
        batch: &Batch,
    ) -> Result<()> {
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
                .execute(&mut **tx)
                .await
                .map_err(database)?;
            // An insert is all-or-nothing. A conflicting row failed the
            // replacement guard, so roll back even earlier successful roots.
            if !replace && result.rows_affected() != rows.len() as u64 {
                return Err(format!("{root}: insert identity already exists"));
            }
        }
        Ok(())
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
            .execute(Step::in_scope(self, tx))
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
