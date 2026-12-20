//! PostgreSQL owns the cut. MongoDB owns private, create-only candidates.
//! Writer exclusion during enumeration and stable resource bindings are
//! operator assumptions. No operation here publishes a read or write route.
use super::{AssertSqlSafe, Connection, Json, Result, connect, database, verify_table};
use crate::{
    MigrationPlan,
    plan::{
        Object,
        rooted::{Cut, ROW_BYTES, ROWS, SNAPSHOT_BYTES},
    },
};
use futures_util::TryStreamExt;
use mongodb::{
    Client, Collection, Database,
    bson::{Bson, Document, doc, oid::ObjectId},
    options::{ClientOptions, ReadConcern, ReadPreference, SelectionCriteria, WriteConcern},
};
use serde_json::json;

impl MigrationPlan {
    async fn observe(&self, url: &str) -> Result<Cut> {
        let mut conn = connect(url).await?;
        let mut tx = conn.begin().await.map_err(database)?;
        sqlx::query("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ, READ ONLY")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        // Never accept a silently filtered scope as complete.
        sqlx::query("SET LOCAL row_security = off")
            .execute(&mut *tx)
            .await
            .map_err(database)?;
        let mut snapshot = Object::new();
        let mut bytes = 0;
        for scan in &self.scans {
            verify_table(
                &mut tx,
                "public",
                &scan.table,
                vec![scan.key.clone()],
                scan.columns.clone(),
            )
            .await?;
            let mut rows = Vec::new();
            let mut stream = sqlx::query_scalar::<_, Json>(AssertSqlSafe(scan.sql.as_str()))
                .bind((ROWS + 1) as i64)
                .fetch(&mut *tx);
            while let Some(row) = stream.try_next().await.map_err(database)? {
                let size = row.to_string().len();
                bytes += size;
                if rows.len() >= ROWS || size > ROW_BYTES || bytes > SNAPSHOT_BYTES {
                    return Err(format!("{}: migration input budget exceeded", scan.input));
                }
                rows.push(row);
            }
            snapshot.insert(scan.input.clone(), Json::Array(rows));
        }
        tx.commit().await.map_err(database)?;
        self.capture(snapshot)
    }

    /// Create an isolated shadow or resume one by generation. With a page
    /// budget, stop at a durable boundary. Without one, finish and compare.
    /// # Errors
    /// Any cut drift, conflicting write, interrupted read or parity gap fails closed.
    pub async fn transfer(
        &self,
        source: &str,
        destination: &str,
        generation: Option<&str>,
        pages: Option<usize>,
    ) -> Result<Json> {
        if pages == Some(0) {
            return Err("expected positive page budget".into());
        }
        self.run(source, destination, generation, pages, false)
            .await
    }

    /// Re-read the source and the complete private candidate without writing.
    /// # Errors
    /// Refuses incomplete generations, changed cuts and unexpected documents.
    pub async fn verify(&self, source: &str, destination: &str, generation: &str) -> Result<Json> {
        self.run(source, destination, Some(generation), None, true)
            .await
    }

    async fn run(
        &self,
        source: &str,
        destination: &str,
        generation: Option<&str>,
        pages: Option<usize>,
        verify_only: bool,
    ) -> Result<Json> {
        let id = match generation {
            Some(id) if ObjectId::parse_str(id).is_ok() && id == id.to_ascii_lowercase() => {
                id.to_owned()
            }
            Some(_) => return Err("invalid migration generation".into()),
            None => ObjectId::new().to_hex(),
        };
        let cut = self.observe(source).await?;
        let mut options = ClientOptions::parse(destination)
            .await
            .map_err(|_| "invalid MongoDB resource")?;
        options.write_concern = Some(WriteConcern::majority());
        options.read_concern = Some(ReadConcern::majority());
        options.selection_criteria =
            Some(SelectionCriteria::ReadPreference(ReadPreference::Primary));
        let client = Client::with_options(options).map_err(|_| "invalid MongoDB resource")?;
        let db = client
            .default_database()
            .ok_or("expected a MongoDB database")?;
        let result = Candidate::open(db, &id, cut, generation.is_none()).await;
        let outcome = match result {
            Ok(candidate) => candidate.execute(self.page_size, pages, verify_only).await,
            Err(reason) => Err(reason),
        };
        client.shutdown().await;
        outcome.map_err(|reason| format!("generation {id}: {reason}"))
    }
}

// Keep metadata and rows in disjoint native key domains. A BSON integer
// can never equal the text key "0". Never coerce JSON numbers through f64.
fn document(key: &str, value: &Json) -> Result<Document> {
    let mut row = Document::new();
    for (field, v) in value.as_object().ok_or("expected record")? {
        let scalar = match v {
            Json::String(s) => Bson::String(s.clone()),
            Json::Bool(b) => Bson::Boolean(*b),
            Json::Number(n) => Bson::Int64(n.as_i64().ok_or("invalid integer")?),
            _ => return Err("unexpected destination value".into()),
        };
        row.insert(field, scalar);
    }
    Ok(doc! {"_id":key, "row":row})
}

struct Candidate {
    store: Collection<Document>,
    generation: String,
    cut: Cut,
}

impl Candidate {
    fn checkpoint(&self, completed: usize) -> Document {
        doc! {"_id":0_i32, "generation":&self.generation, "pin":json!(self.cut.pin).to_string(),
        "completed":completed as i64}
    }

    async fn open(db: Database, id: &str, cut: Cut, create: bool) -> Result<Self> {
        let name = format!("migration_{id}");
        let candidate = Self {
            store: db.collection(&name),
            generation: id.into(),
            cut,
        };
        if create {
            db.create_collection(&name)
                .await
                .map_err(|_| "cannot create private collection")?;
            candidate
                .store
                .insert_one(candidate.checkpoint(0))
                .await
                .map_err(|_| "cannot initialize checkpoint")?;
        }
        Ok(candidate)
    }

    // Enumerate the entire candidate, including extra keys. A crash may
    // leave exact writes from the next page ahead of the durable cursor.
    async fn compare(
        &self,
        completed: usize,
        size: usize,
    ) -> Result<std::collections::HashSet<String>> {
        let allowed = self
            .cut
            .rows
            .iter()
            .take(completed + size)
            .map(|(key, row)| (key.as_str(), row))
            .collect::<std::collections::BTreeMap<_, _>>();
        let mut seen = std::collections::HashSet::new();
        let checkpoint = self.checkpoint(completed);
        let mut metadata = false;
        let mut cursor = self
            .store
            .find(doc! {})
            .await
            .map_err(|_| "cannot read candidate")?;
        while let Some(actual) = cursor
            .try_next()
            .await
            .map_err(|_| "incomplete candidate scan")?
        {
            if actual == checkpoint && !metadata {
                metadata = true;
                continue;
            }
            let key = actual
                .get_str("_id")
                .map_err(|_| "invalid candidate key or checkpoint")?;
            let expected = allowed.get(key).ok_or("unexpected candidate key")?;
            if actual != document(key, expected)? || !seen.insert(key.to_owned()) {
                return Err(format!("candidate mismatch for {key}"));
            }
        }
        if !metadata
            || self
                .cut
                .rows
                .keys()
                .take(completed)
                .any(|k| !seen.contains(k))
        {
            return Err("incomplete candidate generation".into());
        }
        Ok(seen)
    }

    async fn execute(self, size: usize, pages: Option<usize>, verify_only: bool) -> Result<Json> {
        let saved = self
            .store
            .find_one(doc! {"_id":0_i32})
            .await
            .map_err(|_| "cannot read checkpoint")?
            .ok_or("missing generation checkpoint")?;
        let mut completed = saved
            .get_i64("completed")
            .ok()
            .and_then(|n| usize::try_from(n).ok())
            .ok_or("invalid migration checkpoint")?;
        let total = self.cut.rows.len();
        if completed > total
            || (completed != total && !completed.is_multiple_of(size))
            || saved != self.checkpoint(completed)
        {
            return Err("migration plan, cut or checkpoint changed".into());
        }
        if verify_only && completed != total {
            return Err("migration still pending".into());
        }
        let seen = self.compare(completed, size).await?;
        let initial = completed;
        let mut pending = self.cut.rows.iter().skip(completed);
        for _ in 0..pages.unwrap_or(usize::MAX) {
            if completed == total {
                break;
            }
            let next = total.min(completed + size);
            for (key, row) in pending.by_ref().take(next - completed) {
                // The complete scan above validated every replay. Never
                // replace an occupied key, even under a competing writer.
                if !seen.contains(key) {
                    self.store
                        .insert_one(document(key, row)?)
                        .await
                        .map_err(|_| "candidate write failed")?;
                }
            }
            let saved = self
                .store
                .replace_one(self.checkpoint(completed), self.checkpoint(next))
                .await
                .map_err(|_| "checkpoint write failed")?;
            if saved.matched_count != 1 {
                return Err("concurrent checkpoint change".into());
            }
            completed = next;
        }
        if initial != completed && completed == total {
            self.compare(completed, 0).await?;
        }
        Ok(self.cut.status(self.generation, completed))
    }
}
