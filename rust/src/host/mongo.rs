//! Bounded acquisition of direct scalar documents by native text identity.
//! A missing collection, incomplete cursor or invalid value fails the page.
//! Only an absent key in a successful read represents a missing partner.
use crate::plan::rooted::DocumentLookup;
use futures_util::TryStreamExt;
use mongodb::{
    Client, Collection,
    bson::{Bson, Document, doc},
    options::Collation,
};
use serde_json::{Map, Value as Json};
use std::collections::{BTreeMap, BTreeSet};

type Result<T> = std::result::Result<T, String>;

pub(crate) struct Reader<'a> {
    edge: &'a DocumentLookup,
    source: Collection<Document>,
    projection: Document,
}

// A short-lived CLI can drop Tokio while the driver is still returning
// sessions to its pool. Drain every client, including partial setup failures.
pub(crate) async fn with_readers(
    edges: &[DocumentLookup],
    resources: &BTreeMap<String, String>,
    run: impl AsyncFnOnce(&[Reader<'_>]) -> Result<()>,
) -> Result<()> {
    let mut clients = Vec::new();
    let result = match prepare(edges, resources, &mut clients).await {
        Ok(readers) => run(&readers).await,
        Err(error) => Err(error),
    };
    for client in clients {
        client.shutdown().await;
    }
    result
}

async fn prepare<'a>(
    edges: &'a [DocumentLookup],
    resources: &BTreeMap<String, String>,
    clients: &mut Vec<Client>,
) -> Result<Vec<Reader<'a>>> {
    let mut databases = BTreeMap::new();
    let mut readers = Vec::new();
    for edge in edges {
        let domain = &edge.domain;
        if !databases.contains_key(domain) {
            let url = resources
                .get(domain)
                .ok_or_else(|| format!("missing lookup resource {domain}"))?;
            let client = Client::with_uri_str(url)
                .await
                .map_err(|_| format!("invalid MongoDB resource {domain}"))?;
            clients.push(client.clone());
            let db = client
                .default_database()
                .ok_or_else(|| format!("{domain}: expected a database name"))?;
            databases.insert(domain, db);
        }
        let db = &databases[domain];
        // MongoDB also returns an empty cursor for misspelled collections.
        // Require the collection to exist for the entire stable-input rebuild.
        let names = db
            .list_collection_names()
            .filter(doc! {"name":&edge.collection,"type":"collection"})
            .await
            .map_err(|_| format!("{}: MongoDB catalog unavailable", edge.input))?;
        if !names.contains(&edge.collection) {
            return Err(format!("{}: missing MongoDB collection", edge.input));
        }
        let mut projection = Document::new();
        for (_, physical) in &edge.fields {
            projection.insert(physical, 1);
        }
        readers.push(Reader {
            edge,
            source: db.collection(&edge.collection),
            projection,
        });
    }
    Ok(readers)
}

impl Reader<'_> {
    pub(crate) async fn acquire(
        &self,
        roots: &[Json],
        children: &[Vec<Json>],
        limit: i64,
        snapshot: &mut Map<String, Json>,
    ) -> Result<()> {
        let edge = self.edge;
        let mut keys = BTreeSet::new();
        let referring = edge.child.map_or(roots, |slot| children[slot].as_slice());
        for row in referring {
            keys.insert(
                row[&edge.foreign_key]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .ok_or_else(|| format!("{}: invalid lookup key", edge.input))?,
            );
        }
        let mut rows = Vec::new();
        if !keys.is_empty() {
            let failed = |_| format!("{}: MongoDB lookup failed", edge.input);
            let ids: Vec<_> = keys.iter().copied().collect();
            let mut cursor = self
                .source
                .find(doc! {"_id":{"$in":ids}})
                .collation(Collation::builder().locale("simple").build())
                .projection(self.projection.clone())
                .limit(limit + 1)
                .await
                .map_err(failed)?;
            while let Some(doc) = cursor.try_next().await.map_err(failed)? {
                if rows.len() >= limit as usize {
                    return Err("source row limit exceeded".into());
                }
                if !doc.get_str("_id").is_ok_and(|id| keys.remove(id)) {
                    return Err(format!(
                        "{}: unexpected or duplicate MongoDB key",
                        edge.input
                    ));
                }
                rows.push(edge.decode(doc)?);
            }
        }
        snapshot.insert(edge.input.clone(), Json::Array(rows));
        Ok(())
    }
}

impl DocumentLookup {
    // Admit only lossless scalar BSON representations. The shared mapping
    // checks their exact declared kinds before projection.
    fn decode(&self, mut doc: Document) -> Result<Json> {
        let mut row = Map::new();
        for (logical, physical) in &self.fields {
            let value = match doc.remove(physical) {
                Some(Bson::String(v)) => Json::String(v),
                Some(Bson::Int32(v)) => v.into(),
                Some(Bson::Int64(v)) => v.into(),
                Some(Bson::Boolean(v)) => v.into(),
                _ => {
                    return Err(format!(
                        "{}: malformed or missing BSON field {logical}",
                        self.input
                    ));
                }
            };
            row.insert(logical.clone(), value);
        }
        Ok(Json::Object(row))
    }
}
