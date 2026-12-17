//! Non-unique text equality indexes over routed JSON documents. A partial
//! hash index avoids imposing a B-tree entry size limit on domain text.
//! PostgreSQL rechecks collisions. The full logical predicate still runs.
use super::{PostgresApplication, Result, database};
use crate::plan::fingerprint;
use serde::Serialize;
use sqlx::{AssertSqlSafe, Postgres, Transaction};

/// Only admitted schema metadata becomes syntax. Escape both delimiters
/// explicitly so session string-literal settings cannot change the parse.
/// Queries and DDL must have the same constants even in a generic plan.
fn literal(value: &str) -> String {
    format!("E'{}'", value.replace('\\', "\\\\").replace('\'', "''"))
}

pub(super) fn predicate(root: &str) -> String {
    format!("root={}", literal(root))
}

pub(super) fn expression(field: &str) -> String {
    format!(r#"(body ->> {}) COLLATE "C""#, literal(field))
}

#[derive(Serialize)]
pub(super) struct Observation {
    root: String,
    field: String,
    name: String,
    pub(super) valid: bool,
}

// Compare the catalog's expressions under pg_catalog search_path and
// standard_conforming_strings=on. Require the exact built-in text operator
// class, collation, single expression, root restriction and live state.
const VALID: &str = r#"
    SELECT EXISTS (
      SELECT FROM pg_index i
      JOIN pg_class idx ON idx.oid=i.indexrelid
      JOIN pg_am am ON am.oid=idx.relam
      JOIN pg_opclass op ON op.oid=i.indclass[0]
      WHERE i.indrelid=to_regclass('cohesive.entities') AND idx.relname::text=$1
        AND am.amname='hash' AND op.opcdefault AND op.opcmethod=am.oid
        AND op.opcnamespace='pg_catalog'::regnamespace AND op.opcintype='text'::regtype
        AND i.indisvalid AND i.indisready AND i.indislive AND NOT i.indisunique
        AND i.indnatts=1 AND i.indnkeyatts=1 AND i.indkey[0]=0 AND i.indoption[0]=0
        AND i.indcollation[0]='"C"'::regcollation
        AND pg_get_expr(i.indexprs,i.indrelid)=$2 AND pg_get_expr(i.indpred,i.indrelid)=$3
    )"#;

impl PostgresApplication {
    fn indexes(&self) -> impl Iterator<Item = (&str, &str, String)> {
        self.deployment
            .iter()
            .flat_map(|d| &d.infrastructure.placements)
            .flat_map(|p| {
                p.indexes.iter().flatten().map(move |field| {
                    let root = p.root_id();
                    let hash = fingerprint(&format!("{root}\0{field}"));
                    (root, field.as_str(), format!("ix_text_{}", &hash[..48]))
                })
            })
    }

    pub(super) async fn inspect_indexes(
        &self,
        tx: &mut Transaction<'_, Postgres>,
    ) -> Result<Vec<Observation>> {
        let mut checks = Vec::new();
        for (root, field, name) in self.indexes() {
            let valid = sqlx::query_scalar(VALID)
                .bind(&name)
                .bind(format!("(body ->> '{}'::text)", field.replace('\'', "''")))
                .bind(format!("(root = '{}'::text)", root.replace('\'', "''")))
                .fetch_one(&mut **tx)
                .await
                .map_err(database)?;
            checks.push(Observation {
                root: root.into(),
                field: field.into(),
                name,
                valid,
            });
        }
        Ok(checks)
    }

    pub(super) async fn create_indexes(&self, tx: &mut Transaction<'_, Postgres>) -> Result<()> {
        for (root, field, name) in self.indexes() {
            // Name is fixed ASCII plus a digest. All metadata literals go
            // through the same encoder as the catalog reader.
            let ddl = format!(
                "CREATE INDEX IF NOT EXISTS {name} ON cohesive.entities USING hash ({}) WHERE {}",
                expression(field),
                predicate(root)
            );
            sqlx::query(AssertSqlSafe(ddl))
                .execute(&mut **tx)
                .await
                .map_err(database)?;
        }
        Ok(())
    }

    /// Offline, additive setup for an existing store. Never drop or replace
    /// an operator's index. An incompatible object aborts the entire batch.
    /// # Errors
    /// Reject a mismatched deployment, unsupported settings, DDL failure
    /// or an index that does not exactly implement the declared access path.
    pub async fn prepare_indexes(&self) -> Result<()> {
        let mut tx = self.pool.begin().await.map_err(database)?;
        sqlx::query("LOCK TABLE cohesive.entities IN SHARE ROW EXCLUSIVE MODE")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        self.create_indexes(&mut tx).await?;
        self.inspect_transaction(&mut tx).await?.verify()?;
        tx.commit().await.map_err(database)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn schema_literals_escape_quotes_and_backslashes() {
        assert_eq!(literal(r"Café's\id"), r"E'Café''s\\id'");
    }
}
