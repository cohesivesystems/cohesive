//! Bounded acquisition of direct scalar documents by native text identity.
//! A missing collection, incomplete cursor or invalid value fails the page.
//! Only an absent key in a successful read represents a missing partner.
use crate::plan::rooted::DocumentLookup;
use futures_util::TryStreamExt;
use mongodb::{
    Client, Collection,
    bson::{Bson, Document, doc},
    options::{
        ClientOptions, Collation, ReadConcern, ReadPreference, SelectionCriteria, WriteConcern,
    },
};
use serde_json::{Map, Value as Json};
use std::collections::{BTreeMap, BTreeSet};

type Result<T> = std::result::Result<T, String>;

pub(crate) struct Reader<'a> {
    edge: &'a DocumentLookup,
    source: Collection<Document>,
    projection: Document,
}

// Each domain owns one client. Inputs preserve their original acquisition
// order, independent of how catalog checks are grouped.
pub(super) struct Readers<'a> {
    domains: BTreeMap<&'a str, (mongodb::Database, Vec<&'a DocumentLookup>)>,
    pub(super) inputs: Vec<Reader<'a>>,
}

impl<'a> Readers<'a> {
    pub(super) async fn open(
        edges: &'a [DocumentLookup],
        resources: &BTreeMap<String, String>,
    ) -> Result<Self> {
        let mut readers = Self {
            domains: BTreeMap::new(),
            inputs: Vec::with_capacity(edges.len()),
        };
        for edge in edges {
            if let Err(error) = readers.bind(edge, resources).await {
                readers.close().await;
                return Err(error);
            }
        }
        Ok(readers)
    }

    async fn bind(
        &mut self,
        edge: &'a DocumentLookup,
        resources: &BTreeMap<String, String>,
    ) -> Result<()> {
        use std::collections::btree_map::Entry;
        let domain = edge.domain.as_str();
        let (db, inputs) = match self.domains.entry(domain) {
            Entry::Occupied(entry) => entry.into_mut(),
            Entry::Vacant(entry) => {
                let url = resources
                    .get(domain)
                    .ok_or_else(|| format!("missing lookup resource {domain}"))?;
                let client = Client::with_uri_str(url)
                    .await
                    .map_err(|_| format!("invalid MongoDB resource {domain}"))?;
                let Some(db) = client.default_database() else {
                    client.shutdown().await;
                    return Err(format!("{domain}: expected a database name"));
                };
                entry.insert((db, Vec::new()))
            }
        };
        inputs.push(edge);
        let mut projection = Document::new();
        for (_, physical) in &edge.fields {
            projection.insert(physical, 1);
        }
        self.inputs.push(Reader {
            edge,
            source: db.collection(&edge.collection),
            projection,
        });
        Ok(())
    }

    pub(super) async fn verify(&self) -> Result<()> {
        // A missing collection otherwise looks like a successful lookup of
        // an absent key. Recheck once per domain on every operation.
        for (db, edges) in self.domains.values() {
            let requested: Vec<_> = edges.iter().map(|e| e.collection.as_str()).collect();
            let names = db
                .list_collection_names()
                .filter(doc! {"name":{"$in":requested},"type":"collection"})
                .await
                .map_err(|_| format!("{}: MongoDB catalog unavailable", edges[0].request.input))?;
            for edge in edges {
                if !names.contains(&edge.collection) {
                    return Err(format!(
                        "{}: missing MongoDB collection",
                        edge.request.input
                    ));
                }
            }
        }
        Ok(())
    }

    // Drain partial setup and one-shot CLI clients before dropping Tokio.
    pub(super) async fn close(self) {
        drop(self.inputs);
        for (db, _) in self.domains.into_values() {
            db.client().clone().shutdown().await;
        }
    }
}

impl Reader<'_> {
    pub(crate) async fn acquire(&self, mut keys: BTreeSet<&str>, limit: i64) -> Result<Vec<Json>> {
        let edge = self.edge;
        let mut rows = Vec::new();
        if !keys.is_empty() {
            let failed = |_| format!("{}: MongoDB lookup failed", edge.request.input);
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
                        edge.request.input
                    ));
                }
                rows.push(edge.decode(doc)?);
            }
        }
        Ok(rows)
    }
}

impl DocumentLookup {
    // Admit only lossless scalar BSON representations. The shared mapping
    // checks their exact declared kinds before projection.
    fn decode(&self, doc: Document) -> Result<Json> {
        decode_fields(&self.request.input, &self.fields, doc)
    }
}

pub(super) fn decode_fields(
    input: &str,
    fields: &[(String, String)],
    mut doc: Document,
) -> Result<Json> {
    let mut row = Map::new();
    for (logical, physical) in fields {
        let value = match doc.remove(physical) {
            Some(Bson::String(v)) => Json::String(v),
            Some(Bson::Int32(v)) => v.into(),
            Some(Bson::Int64(v)) => v.into(),
            Some(Bson::Boolean(v)) => v.into(),
            _ => {
                return Err(format!(
                    "{}: malformed or missing BSON field {logical}",
                    input
                ));
            }
        };
        row.insert(logical.clone(), value);
    }
    Ok(Json::Object(row))
}

// Both initial acquisition and CDC must observe majority-committed state.
pub(super) async fn majority_client(url: &str) -> Result<Client> {
    let mut options = ClientOptions::parse(url)
        .await
        .map_err(|_| "invalid MongoDB resource")?;
    options.write_concern = Some(WriteConcern::majority());
    options.read_concern = Some(ReadConcern::majority());
    options.selection_criteria = Some(SelectionCriteria::ReadPreference(ReadPreference::Primary));
    Client::with_options(options).map_err(|_| "invalid MongoDB resource".into())
}
