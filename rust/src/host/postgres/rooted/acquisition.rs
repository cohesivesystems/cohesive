//! Read one dependency level at a time. All SQL stays on the transaction
//! holding the generation lock. No task or cursor escapes page admission.
use super::{BackfillPlan, Json, Postgres, Result, Transaction, database};
#[cfg(feature = "mongodb")]
use crate::host::mongo;
use crate::plan::rooted::TableRead;
use futures_util::TryStreamExt;
use sqlx::AssertSqlSafe;

// Each branch selects its ordinal and one JSONB payload. PostgreSQL can
// interleave branches. Never infer the destination from result order.
async fn postgres(
    tx: &mut Transaction<'_, Postgres>,
    sql: Option<&str>,
    keys: Vec<Vec<&str>>,
    limit: i64,
) -> Result<Vec<Vec<Json>>> {
    let mut batches = vec![Vec::new(); keys.len()];
    if keys.iter().all(Vec::is_empty) {
        return Ok(batches);
    }
    let mut query =
        sqlx::query_as::<_, (i32, Json)>(AssertSqlSafe(sql.ok_or("missing PostgreSQL batch")?));
    for ids in keys {
        let take = if ids.is_empty() { 0 } else { limit + 1 };
        query = query.bind(ids).bind(take);
    }
    let mut rows = query.fetch(&mut **tx);
    while let Some((slot, row)) = rows.try_next().await.map_err(database)? {
        let target = batches
            .get_mut(slot as usize)
            .ok_or("unexpected PostgreSQL batch slot")?;
        if target.len() >= limit as usize {
            return Err("source row limit exceeded".into());
        }
        target.push(row);
    }
    Ok(batches)
}

// Join every admitted reader even on failure, then report errors in plan
// order. The SQL batch consumes one slot only if it has keys to read.
#[cfg(feature = "mongodb")]
async fn providers<A, B, F: Future<Output = Result<B>>>(
    sql: impl Future<Output = Result<A>>,
    active: bool,
    reads: Vec<F>,
    width: usize,
) -> Result<(A, Vec<B>)> {
    use futures_util::future::join_all;
    let mut documents = Vec::with_capacity(reads.len());
    let mut pending = reads.into_iter();
    let first = pending.by_ref().take(width - usize::from(active));
    let (tables, ready) = tokio::join!(sql, join_all(first));
    let tables = tables?;
    for row in ready {
        documents.push(row?);
    }
    while pending.len() != 0 {
        for row in join_all(pending.by_ref().take(width)).await {
            documents.push(row?);
        }
    }
    Ok((tables, documents))
}

impl BackfillPlan {
    pub(super) async fn hydrate<'a>(
        &'a self,
        tx: &mut Transaction<'_, Postgres>,
        sources: &[String],
        ids: &[String],
        roots: &[Json],
        dependencies: &mut Vec<(&'a str, String, String)>,
        #[cfg(feature = "mongodb")] readers: &[mongo::Reader<'_>],
    ) -> Result<(Vec<Vec<Json>>, serde_json::Map<String, Json>)> {
        let mut children = Vec::new();
        let mut snapshot = serde_json::Map::new();
        for round in &self.rounds {
            let mut keys = Vec::with_capacity(round.tables.len());
            for table in &round.tables {
                let ids: Vec<&str> = match table {
                    TableRead::Children(_) => ids.iter().map(String::as_str).collect(),
                    TableRead::Lookup(request) => request
                        .collect_keys(roots, &children, &snapshot, sources, dependencies)?
                        .into_iter()
                        .collect(),
                };
                keys.push(ids);
            }
            #[cfg(feature = "mongodb")]
            let active = keys.iter().any(|k| !k.is_empty());
            let sql = postgres(tx, round.postgres.as_deref(), keys, self.source_rows);
            #[cfg(feature = "mongodb")]
            let tables = {
                let mut reads = Vec::with_capacity(round.documents.len());
                for &slot in &round.documents {
                    let request = &self.documents[slot].request;
                    let keys =
                        request.collect_keys(roots, &children, &snapshot, sources, dependencies)?;
                    reads.push(readers[slot].acquire(keys, self.source_rows));
                }
                let (tables, documents) =
                    providers(sql, active, reads, self.concurrent_reads).await?;
                for (&slot, rows) in round.documents.iter().zip(documents) {
                    snapshot.insert(
                        self.documents[slot].request.input.clone(),
                        Json::Array(rows),
                    );
                }
                tables
            };
            #[cfg(not(feature = "mongodb"))]
            let tables = {
                if !round.documents.is_empty() {
                    return Err("MongoDB feature required".into());
                }
                sql.await?
            };
            for (table, rows) in round.tables.iter().zip(tables) {
                match table {
                    TableRead::Children(_) => children.push(rows),
                    TableRead::Lookup(request) => {
                        snapshot.insert(request.input.clone(), Json::Array(rows));
                    }
                }
            }
        }
        Ok((children, snapshot))
    }
}

#[cfg(all(test, feature = "mongodb"))]
mod tests {
    use super::*;
    use std::{cell::Cell, time::Duration};
    use tokio::sync::Barrier;

    #[tokio::test]
    async fn sql_and_independent_readers_overlap_within_the_bound() {
        let gate = Barrier::new(3);
        let active = Cell::new(0);
        let peak = Cell::new(0);
        let read = async |slot| {
            active.set(active.get() + 1);
            peak.set(peak.get().max(active.get()));
            if slot < 3 {
                gate.wait().await;
            }
            active.set(active.get() - 1);
            Ok(slot)
        };
        let readers = (1..6).map(&read).collect();
        let work = providers(read(0), true, readers, 3);
        let (first, rest) = tokio::time::timeout(Duration::from_secs(3), work)
            .await
            .unwrap()
            .unwrap();
        assert_eq!(peak.get(), 3);
        assert_eq!((first, rest), (0, vec![1, 2, 3, 4, 5]));
    }

    #[tokio::test]
    async fn failing_batch_drains_started_siblings_and_preserves_error_priority() {
        let finished = Cell::new(0);
        let read = async || {
            tokio::task::yield_now().await;
            finished.set(finished.get() + 1);
            Err::<(), String>("external".into())
        };
        let sql = async { Err::<(), String>("sql".into()) };
        let err = providers(sql, true, vec![read(), read(), read()], 3)
            .await
            .unwrap_err();
        assert_eq!(err, "sql");
        assert_eq!(finished.get(), 2);
    }

    #[tokio::test]
    async fn one_slot_finishes_sql_before_starting_the_first_reader() {
        let ready = Cell::new(false);
        let sql = async {
            tokio::task::yield_now().await;
            ready.set(true);
            Ok(())
        };
        let read = async {
            assert!(ready.get());
            Ok(())
        };
        providers(sql, true, vec![read], 1).await.unwrap();
    }
}
