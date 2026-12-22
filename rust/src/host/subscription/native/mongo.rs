//! Consume one event with exact pre/post images. An update lookup can
//! observe a later version and cannot serve as the post-image here.
use super::{ChangeFeedCursor, Json, MAX_ROWS, Result, RootedChange};
use crate::{ChangeFeedReader, FeedSource as Feed, plan::rooted::cdc::providers::Mongo};
use crate::{host::mongo::decode_fields, plan::fingerprint};
use futures_util::TryStreamExt;
use futures_util::future::BoxFuture;
use mongodb::{
    Database,
    bson::{Document, doc},
    change_stream::event::{OperationType, ResumeToken},
    options::{FullDocumentBeforeChangeType, FullDocumentType},
};
use std::time::Duration;

fn encode(token: ResumeToken) -> Result<String> {
    let value = serde_json::to_string(&token).map_err(|_| "unencodable MongoDB token")?;
    if serde_json::from_str::<ResumeToken>(&value).ok() != Some(token) {
        return Err("lossy MongoDB resume token".into());
    }
    Ok(value)
}

struct Stream<'a> {
    feed: &'a Feed,
    fields: &'a [(String, String)],
    db: Database,
}

impl Stream<'_> {
    async fn scope(&self) -> Result<String> {
        let name = &self.feed.table;
        let spec = self
            .db
            .list_collections()
            .filter(doc! {"name":name,"type":"collection"})
            .await
            .map_err(|_| "MongoDB catalog unavailable")?
            .try_next()
            .await
            .map_err(|_| "MongoDB collection unavailable")?
            .ok_or("missing MongoDB collection")?;
        if !spec
            .options
            .change_stream_pre_and_post_images
            .is_some_and(|v| v.enabled)
        {
            return Err("MongoDB change stream requires pre/post images".into());
        }
        let uuid = spec.info.uuid.ok_or("missing MongoDB collection UUID")?;
        Ok(fingerprint(
            &serde_json::json!([self.db.name(), name, uuid.bytes]).to_string(),
        ))
    }

    async fn read(
        &self,
        prior: Option<&ChangeFeedCursor>,
    ) -> Result<(Vec<Json>, Vec<RootedChange>, ChangeFeedCursor)> {
        let scope = self.scope().await?;
        let collection = self.db.collection::<Document>(&self.feed.table);
        let mut watch = collection
            .watch()
            .batch_size(1)
            .max_await_time(Duration::from_millis(100))
            .full_document(FullDocumentType::Required)
            .full_document_before_change(FullDocumentBeforeChangeType::Required);
        if let Some(saved) = prior {
            if saved.scope != scope {
                return Err("MongoDB collection changed".into());
            }
            watch = watch.resume_after(
                serde_json::from_str::<ResumeToken>(&saved.token)
                    .map_err(|_| "invalid MongoDB checkpoint")?,
            );
        }
        let mut stream = watch
            .await
            .map_err(|_| "MongoDB change stream unavailable or history expired")?;
        let mut rows = vec![];
        let mut changes = vec![];
        let decode = |d| decode_fields(&self.feed.input, self.fields, d);
        if prior.is_none() {
            // Establish the stream before scanning with the writer fence held.
            let mut docs = collection
                .find(doc! {})
                .limit((MAX_ROWS + 1) as i64)
                .await
                .map_err(|_| "MongoDB baseline unavailable")?;
            while let Some(doc) = docs
                .try_next()
                .await
                .map_err(|_| "MongoDB baseline interrupted")?
            {
                rows.push(decode(doc)?);
            }
        }
        let event = stream
            .next_if_any()
            .await
            .map_err(|_| "MongoDB change stream interrupted or images missing")?;
        if !stream.is_alive() {
            return Err("MongoDB stream ended; rebuild required".into());
        }
        let token = if let Some(e) = event {
            if prior.is_none() {
                return Err("MongoDB write during baseline".into());
            }
            if e.txn_number.is_some() || e.lsid.is_some() {
                return Err("MongoDB multi-document transaction unsupported".into());
            }
            let before = e.full_document_before_change.map(decode).transpose()?;
            let after = e.full_document.map(decode).transpose()?;
            match (e.operation_type, before.is_some(), after.is_some()) {
                (OperationType::Insert, false, true)
                | (OperationType::Delete, true, false)
                | (OperationType::Update | OperationType::Replace, true, true) => {}
                _ => {
                    return Err("unsupported or incomplete MongoDB change; rebuild required".into());
                }
            }
            changes.push(RootedChange {
                input: self.feed.input.clone(),
                before,
                after,
            });
            e.id
        } else {
            stream
                .resume_token()
                .ok_or("missing MongoDB resume token")?
        };
        Ok((
            rows,
            changes,
            ChangeFeedCursor {
                scope,
                token: encode(token)?,
            },
        ))
    }
}

// Cache only the driver pool. Every poll still checks the collection UUID
// and opens a new change stream at the transactionally committed cursor.
struct Reader {
    mapping: Mongo,
    connection: tokio::sync::Mutex<Option<Connection>>,
}

struct Connection {
    runtime: tokio::runtime::Id,
    resource: String,
    db: Database,
}

impl Mongo {
    pub(crate) fn reader(self) -> impl ChangeFeedReader {
        Reader {
            mapping: self,
            connection: Default::default(),
        }
    }
}

impl Reader {
    async fn database(&self, url: &str) -> Result<Database> {
        let runtime = tokio::runtime::Handle::current().id();
        let resource = fingerprint(url);
        let mut slot = self.connection.lock().await;
        if let Some(c) = slot.as_ref()
            && c.runtime == runtime
            && c.resource == resource
        {
            return Ok(c.db.clone());
        }
        let client = crate::host::mongo::majority_client(url).await?;
        let Some(db) = client.default_database() else {
            client.shutdown().await;
            return Err("expected a MongoDB database".into());
        };
        // Replace only after successful binding. Dropping the old handle
        // allows outstanding clones to finish without shutting down their pool.
        *slot = Some(Connection {
            runtime,
            resource,
            db: db.clone(),
        });
        Ok(db)
    }

    async fn acquire(
        &self,
        feed: &Feed,
        url: &str,
        prior: Option<&ChangeFeedCursor>,
    ) -> Result<(Vec<Json>, Vec<RootedChange>, ChangeFeedCursor)> {
        let db = self.database(url).await?;
        Stream {
            feed,
            fields: &self.mapping.0,
            db,
        }
        .read(prior)
        .await
    }
}

impl ChangeFeedReader for Reader {
    fn baseline<'a>(
        &'a self,
        feed: &'a Feed,
        url: &'a str,
    ) -> BoxFuture<'a, Result<(Vec<Json>, ChangeFeedCursor)>> {
        Box::pin(async move {
            let (rows, _, cursor) = self.acquire(feed, url, None).await?;
            Ok((rows, cursor))
        })
    }

    fn next<'a>(
        &'a self,
        feed: &'a Feed,
        url: &'a str,
        cursor: &'a ChangeFeedCursor,
    ) -> BoxFuture<'a, Result<(Vec<RootedChange>, String)>> {
        Box::pin(async move {
            let (_, changes, next) = self.acquire(feed, url, Some(cursor)).await?;
            Ok((changes, next.token))
        })
    }
}

#[tokio::test]
async fn rebind_only_after_a_valid_resource_change() {
    let reader = Reader {
        mapping: Mongo(Vec::new()),
        connection: Default::default(),
    };
    let first = "mongodb://127.0.0.1:1/first";
    let other = "mongodb://127.0.0.1:1/other";
    // Clones of a driver Database share the same client reference. Keep the
    // original alive so an allocator cannot recycle its address on rebind.
    let original = reader.database(first).await.unwrap();
    assert_eq!(original.name(), "first");
    for invalid in ["bad url", "mongodb://127.0.0.1:1/"] {
        assert!(reader.database(invalid).await.is_err());
        let reused = reader.database(first).await.unwrap();
        assert!(std::ptr::eq(original.client(), reused.client()));
    }
    let replacement = reader.database(other).await.unwrap();
    assert_eq!(replacement.name(), "other");
    assert!(!std::ptr::eq(original.client(), replacement.client()));
}
