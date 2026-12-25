//! A locked row is the entire publication. Each writer owns a dedicated,
//! unpooled connection. Dropping it before COMMIT rolls back the transaction.
use super::*;
use crate::host::postgres::{database, synchronous_connection};
use sqlx::PgConnection;

pub(super) struct Store;
struct Writer {
    db: PgConnection,
    name: String,
    prior: Option<String>,
}

const INSTALL: &str = r#"
CREATE TABLE IF NOT EXISTS public.cohesive_sync_publications(
    name text COLLATE "C" PRIMARY KEY,
    binding text NOT NULL,
    state jsonb NOT NULL,
    digest text NOT NULL
);"#;

pub(in crate::host) async fn read(
    db: &mut PgConnection,
    name: &str,
    lock: bool,
) -> Result<Option<PublicationRecord>> {
    let query = if lock {
        "SELECT binding,state,digest FROM public.cohesive_sync_publications WHERE name=$1 FOR UPDATE"
    } else {
        "SELECT binding,state,digest FROM public.cohesive_sync_publications WHERE name=$1"
    };
    let row: Option<(String, Value, String)> = sqlx::query_as(query)
        .bind(name)
        .fetch_optional(db)
        .await
        .map_err(database)?;
    Ok(row.map(|(binding, state, digest)| PublicationRecord {
        binding,
        state,
        digest,
    }))
}

impl PublicationStore for Store {
    fn inspect<'a>(
        &'a self,
        resource: &'a str,
        name: &'a str,
    ) -> BoxFuture<'a, Result<PublicationRecord>> {
        Box::pin(async move {
            read(&mut synchronous_connection(resource).await?, name, false)
                .await?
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
            let mut db = synchronous_connection(resource).await?;
            sqlx::query("BEGIN")
                .execute(&mut db)
                .await
                .map_err(database)?;
            if access == PublicationAccess::Provision {
                install(&mut db).await?;
            }
            let current = read(&mut db, name, true).await?;
            let prior = current.as_ref().map(|r| r.digest.clone());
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
            save(&mut self.db, &self.name, self.prior, next).await?;
            sqlx::query("COMMIT")
                .execute(&mut self.db)
                .await
                .map_err(database)?;
            Ok(())
        })
    }
}

// The caller supplies either the standalone publisher or a borrowed application transaction.
pub(in crate::host) async fn install(db: &mut PgConnection) -> Result<()> {
    // Serialize even concurrent first installations of the table.
    sqlx::query("SELECT pg_advisory_xact_lock(hashtextextended('cohesive_sync_publications', 0))")
        .execute(&mut *db)
        .await
        .map_err(database)?;
    sqlx::raw_sql(INSTALL)
        .execute(&mut *db)
        .await
        .map_err(database)?;
    Ok(())
}

pub(in crate::host) async fn save(
    db: &mut PgConnection,
    name: &str,
    prior: Option<String>,
    next: PublicationRecord,
) -> Result<()> {
    let saved: Option<bool> = match prior {
        Some(prior) => sqlx::query_scalar(
            "UPDATE public.cohesive_sync_publications SET state=$4,digest=$5
                     WHERE name=$1 AND binding=$2 AND digest=$3
                     RETURNING state=$4 AND digest=$5 AND binding=$2 AND name=$1",
        )
        .bind(name)
        .bind(&next.binding)
        .bind(prior)
        .bind(&next.state)
        .bind(&next.digest)
        .fetch_optional(&mut *db)
        .await
        .map_err(database)?,
        None => sqlx::query_scalar(
            "INSERT INTO public.cohesive_sync_publications(name,binding,state,digest)
                     VALUES($1,$2,$3,$4) ON CONFLICT(name) DO NOTHING
                     RETURNING state=$3 AND digest=$4 AND binding=$2 AND name=$1",
        )
        .bind(name)
        .bind(&next.binding)
        .bind(&next.state)
        .bind(&next.digest)
        .fetch_optional(&mut *db)
        .await
        .map_err(database)?,
    };
    if saved != Some(true) {
        return Err("subscription checkpoint was not persisted".into());
    }
    Ok(())
}
