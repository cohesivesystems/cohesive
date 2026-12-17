//! A projected edit is a separate operation from a read. The host must
//! explicitly opt into a writable resource. Each invocation owns one commit.
use super::{Artifact, Check, Exact, HashSet, Json, check_target, json};
use crate::plan::{codec::UpdateSpec, query::sql::rooted};

/// One admitted, existing-row update. No user values enter the SQL text.
pub struct UpdatePlan {
    spec: UpdateSpec,
    revision: String,
    sql: crate::sql::Template,
    physical: Vec<String>,
}

impl UpdatePlan {
    /// Verify the digest and admit a keyed projection and its SQLite placement.
    /// # Errors
    /// Rejects malformed frames, unknown fields and ambiguous destinations.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let frame = Artifact::decode(bytes)?;
        let Exact(raw) =
            serde_json::from_str(frame.model.get()).map_err(|e| format!("update: {e}"))?;
        let spec: UpdateSpec = serde_json::from_value(raw).map_err(|e| format!("update: {e}"))?;
        check_target(&spec.target)?;
        if spec.source.is_empty() {
            return Err("missing update source".into());
        }
        let edit = &spec.edit;
        edit.validate(&mut HashSet::new(), &mut HashSet::from([edit.key.as_str()]))?;
        let (sql, physical) = rooted::update(edit, &spec.sqlite)?;
        Ok(Self {
            spec,
            revision: frame.sha256,
            sql,
            physical,
        })
    }

    /// Logical resource the host must supply with write permission.
    pub fn domain(&self) -> &str {
        &self.spec.sqlite.domain
    }

    /// Inspect the projected inputs, destination and prepared SQL without opening the file.
    pub fn explain(&self) -> Json {
        json!({"target":self.spec.target, "revision":self.revision, "source":self.spec.source,
            "edit":self.spec.edit, "sqlite":self.spec.sqlite, "sql":self.sql.text(), "parameters":self.sql.parameters(), "columns":self.physical})
    }
}

#[cfg(feature = "databases")]
pub use sqlite::Writer;

#[cfg(feature = "databases")]
mod sqlite {
    use super::*;
    use crate::plan::{Kind, Object, query::live::sqlite_options, strict};
    use sqlx::{AssertSqlSafe, ConnectOptions, Connection, SqliteConnection};
    use std::path::Path;

    /// An exclusive handle to this plan's SQLite connection.
    pub struct Writer<'a> {
        plan: &'a UpdatePlan,
        db: SqliteConnection,
    }

    impl UpdatePlan {
        /// Bind an existing absolute file path supplied by the trusted host.
        /// # Errors
        /// Fails if the file cannot be opened. Never creates a database.
        pub async fn open(&self, file: &Path) -> Check<Writer<'_>> {
            let db = sqlite_options(file)?
                .connect()
                .await
                .map_err(|_| "cannot open SQLite update resource")?;
            Ok(Writer { plan: self, db })
        }

        fn physical_fields(&self) -> impl Iterator<Item = &str> {
            let edit = &self.spec.edit;
            std::iter::once(edit.key.as_str())
                .chain(edit.columns.iter().map(|(_, field)| field.as_str()))
        }

        // Check inside the write transaction so DDL cannot change the binding
        // between validation and use. Reject affinity conversions (e.g. "01" to 1).
        async fn check_table(&self, db: &mut SqliteConnection) -> Check<()> {
            // A trigger can suppress a matched update or write unrelated rows.
            // This profile only admits tables with ordinary update semantics.
            let columns: Vec<(String, String, bool, i64)> = sqlx::query_as(
                r#"SELECT name, type, "notnull", pk FROM pragma_table_xinfo(?1, 'main')
                   WHERE hidden=0 AND NOT EXISTS (
                     SELECT 1 FROM main.sqlite_schema
                     WHERE type='trigger' AND tbl_name = ?1 COLLATE NOCASE)"#,
            )
            .bind(&self.spec.sqlite.table)
            .fetch_all(db)
            .await
            .map_err(|_| "SQLite schema unavailable")?;
            if columns.iter().filter(|c| c.3 != 0).count() != 1 {
                return Err(
                    "expected a trigger-free SQLite table with a single primary key".into(),
                );
            }
            let edit = &self.spec.edit;
            for (index, (name, field)) in
                self.physical.iter().zip(self.physical_fields()).enumerate()
            {
                let (_, ty, required, pk) = columns
                    .iter()
                    .find(|c| name.eq_ignore_ascii_case(&c.0))
                    .ok_or_else(|| format!("missing SQLite column {name}"))?;
                let expected = match edit.fields.resolve(field)?.1 {
                    Kind::Text => "TEXT",
                    Kind::Flag | Kind::Integer => "INTEGER",
                    _ => return Err("unsupported SQLite update field".into()),
                };
                if !ty.eq_ignore_ascii_case(expected)
                    || (*pk == 1) != (index == 0)
                    || (*required && edit.nullable.iter().any(|n| n == field))
                {
                    return Err(format!("incompatible SQLite column {name}"));
                }
            }
            Ok(())
        }
    }

    impl Writer<'_> {
        /// Apply one exact object. Returns false only for an absent key.
        /// # Errors
        /// Rejects incomplete or malformed edits, incompatible schemas and database failures.
        pub async fn execute(&mut self, bytes: &[u8]) -> Check<bool> {
            let row: Object =
                strict::request_object(bytes).map_err(|_| "expected one edit object")?;
            let edit = &self.plan.spec.edit;
            edit.check_row(&row, 0, &HashSet::new())?;
            if row.len() != edit.fields.0.len() {
                return Err("unexpected edit field".into());
            }
            let mut tx = self
                .db
                .begin_with("BEGIN IMMEDIATE")
                .await
                .map_err(|_| "SQLite update unavailable")?;
            self.plan.check_table(&mut tx).await?;
            let mut query = sqlx::query(AssertSqlSafe(self.plan.sql.text()));
            for field in self.plan.sql.parameters() {
                query = match &row[field] {
                    Json::String(s) => query.bind(s.as_str()),
                    Json::Null => query.bind(None::<&str>),
                    Json::Number(n) => query.bind(n.as_i64().ok_or("expected signed integer")?),
                    Json::Bool(b) => query.bind(*b),
                    _ => return Err("expected scalar update field".into()),
                };
            }
            let affected = query
                .execute(&mut *tx)
                .await
                .map_err(|_| "SQLite update failed")?
                .rows_affected();
            if affected > 1 {
                return Err("ambiguous update identity".into());
            }
            tx.commit()
                .await
                .map_err(|_| "SQLite update commit failed")?;
            Ok(affected == 1)
        }
    }
}
