//! One durable file, one writer at a time. Stage the complete immutable
//! candidate and conditionally switch a single head. Cleanup runs in the
//! same transaction, so a reader needs only one joined SELECT.
use super::*;
use crate::plan::query::live::sqlite_options;
use sqlx::{ConnectOptions, SqliteConnection, sqlite::SqliteSynchronous};
use std::{path::Path, time::Duration};

pub(super) struct Store;
struct Writer {
    db: SqliteConnection,
    name: String,
    prior: Option<i64>,
}

const INSTALL: &str = "
CREATE TABLE IF NOT EXISTS cohesive_sync_generations(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL, binding TEXT NOT NULL, state TEXT NOT NULL, digest TEXT NOT NULL
) STRICT;
CREATE TABLE IF NOT EXISTS cohesive_sync_heads(
    name TEXT PRIMARY KEY, generation INTEGER NOT NULL UNIQUE REFERENCES cohesive_sync_generations(id)
) STRICT;";

fn database(_: sqlx::Error) -> String {
    "SQLite publication operation failed".into()
}

async fn connect(file: &str) -> Result<SqliteConnection> {
    let mut db = sqlite_options(Path::new(file))?
        .synchronous(SqliteSynchronous::Full)
        .foreign_keys(true)
        .busy_timeout(Duration::from_secs(5))
        .connect()
        .await
        .map_err(database)?;
    let mode: String = sqlx::query_scalar("PRAGMA journal_mode")
        .fetch_one(&mut db)
        .await
        .map_err(database)?;
    if !matches!(mode.as_str(), "wal" | "delete" | "truncate" | "persist") {
        return Err("SQLite publication requires durable journaling".into());
    }
    Ok(db)
}

async fn read(db: &mut SqliteConnection, name: &str) -> Result<Option<(i64, PublicationRecord)>> {
    // A dangling head must never be confused with an unprovisioned consumer.
    let row: Option<(i64, String, String, String)> = sqlx::query_as(
        "SELECT h.generation,g.binding,g.state,g.digest FROM cohesive_sync_heads h
         LEFT JOIN cohesive_sync_generations g ON g.id=h.generation AND g.name=h.name
         WHERE h.name=?",
    )
    .bind(name)
    .fetch_optional(db)
    .await
    .map_err(database)?;
    row.map(|(id, binding, text, digest)| {
        let state =
            strict::request_object(text.as_bytes()).map_err(|_| "invalid SQLite generation")?;
        Ok((
            id,
            PublicationRecord {
                binding,
                state,
                digest,
            },
        ))
    })
    .transpose()
}

impl PublicationStore for Store {
    fn inspect<'a>(
        &'a self,
        resource: &'a str,
        name: &'a str,
    ) -> BoxFuture<'a, Result<PublicationRecord>> {
        Box::pin(async move {
            read(&mut connect(resource).await?, name)
                .await?
                .map(|(_, r)| r)
                .ok_or_else(|| "missing or incompatible subscription".into())
        })
    }

    fn acquire<'a>(
        &'a self,
        resource: &'a str,
        name: &'a str,
        access: PublicationAccess,
    ) -> BoxFuture<'a, Result<PublicationTurn>> {
        Box::pin(async move {
            let mut db = connect(resource).await?;
            // Dedicated connection. Cancellation before commit rolls back on close.
            sqlx::query("BEGIN IMMEDIATE")
                .execute(&mut db)
                .await
                .map_err(database)?;
            if access == PublicationAccess::Provision {
                sqlx::raw_sql(INSTALL)
                    .execute(&mut db)
                    .await
                    .map_err(database)?;
            }
            let (prior, current) = read(&mut db, name).await?.unzip();
            Ok(PublicationTurn {
                current,
                writer: Box::new(Writer {
                    db,
                    name: name.to_owned(),
                    prior,
                }),
            })
        })
    }
}

impl PublicationWriter for Writer {
    fn publish(mut self: Box<Self>, next: PublicationRecord) -> BoxFuture<'static, Result<()>> {
        Box::pin(async move {
            let id: i64 = sqlx::query_scalar(
                "INSERT INTO cohesive_sync_generations(name,binding,state,digest)
                 VALUES(?,?,?,?) RETURNING id",
            )
            .bind(&self.name)
            .bind(&next.binding)
            .bind(next.state.to_string())
            .bind(&next.digest)
            .fetch_one(&mut self.db)
            .await
            .map_err(database)?;
            let moved =
                match self.prior {
                    Some(prior) => sqlx::query(
                        "UPDATE cohesive_sync_heads SET generation=? WHERE name=? AND generation=?
                         AND EXISTS (SELECT 1 FROM cohesive_sync_generations
                                     WHERE id=cohesive_sync_heads.generation AND binding=?)",
                    )
                    .bind(id)
                    .bind(&self.name)
                    .bind(prior)
                    .bind(&next.binding)
                    .execute(&mut self.db)
                    .await,
                    None => {
                        sqlx::query("INSERT INTO cohesive_sync_heads(name,generation) VALUES(?,?)")
                            .bind(&self.name)
                            .bind(id)
                            .execute(&mut self.db)
                            .await
                    }
                }
                .map_err(database)?;
            if moved.rows_affected() != 1 {
                return Err("subscription checkpoint was not persisted".into());
            }
            if let Some(prior) = self.prior {
                let removed =
                    sqlx::query("DELETE FROM cohesive_sync_generations WHERE id=? AND name=?")
                        .bind(prior)
                        .bind(&self.name)
                        .execute(&mut self.db)
                        .await
                        .map_err(database)?;
                if removed.rows_affected() != 1 {
                    return Err("SQLite generation retirement failed".into());
                }
            }
            if read(&mut self.db, &self.name).await? != Some((id, next)) {
                return Err("SQLite promotion mismatch".into());
            }
            sqlx::query("COMMIT")
                .execute(&mut self.db)
                .await
                .map_err(database)?;
            Ok(())
        })
    }
}
