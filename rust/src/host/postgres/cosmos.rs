//! One conditional item per physical partition. Identity-based routes use
//! an immutable, ordered directory of offline seeds. It distinguishes an
//! absent subject from a lost item and never participates in a state commit.
use super::{
    Candidate, Json, Occurrence, Receipt, Request, Result, Store, infra, json, opaque, partition,
};
use crate::host::connection::post;
use serde::{Deserialize, Serialize};
use std::{collections::HashSet, sync::OnceLock};
use tokio::sync::OnceCell;

pub(super) struct Remote {
    pub root: String,
    pub reads: Vec<usize>,
    pub rule: infra::ItemRule,
    pub connection: String,
    port: u16,
    address: Json,
    scope: String,
    pin: OnceLock<Json>,
    rows: usize,
    bytes: u64,
    components: Vec<infra::Component>,
    directory: Option<OnceCell<Vec<String>>>,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Document {
    pin: Json,
    version: i64,
    rows: Vec<(String, Json)>,
    receipts: Vec<(String, i64, Receipt)>,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Directory {
    pin: Json,
    keys: Vec<String>,
}

impl Remote {
    pub fn new(plan: crate::plan::realization::RemotePlan, partition: &str, port: u16) -> Self {
        let spec = plan.spec;
        let address = json!({"database":spec.database, "container":spec.container,
            "connection":spec.offer.connection,"provider":spec.offer.provider});
        let keyed = plan.components.contains(&infra::Component::Identity);
        Self {
            root: plan.root.clone(),
            reads: plan.reads,
            rule: plan.rule,
            connection: spec.offer.connection,
            port,
            address,
            scope: partition.to_owned(),
            pin: OnceLock::new(),
            rows: spec.rows as usize,
            bytes: spec.bytes,
            components: plan.components,
            directory: keyed.then(OnceCell::new),
        }
    }

    // A recoverable split is bound only after observing the coordinator's
    // installation. A different account seeded with identical application
    // bytes cannot satisfy this identity, even after reconnect.
    pub(super) fn bind(&self, deployment: &Json) -> Result<()> {
        let expected = json!({"deployment":deployment,"subject":self.root});
        if self.pin.get_or_init(|| expected.clone()) != &expected {
            return Err("Cosmos installation changed".into());
        }
        Ok(())
    }

    fn pin(&self) -> Result<&Json> {
        self.pin
            .get()
            .ok_or_else(|| "unverified Cosmos installation".into())
    }

    // The emulator uses one string partition path. Encode tuples as a
    // canonical JSON array string. A scalar stays the exact original key.
    fn address(&self, key: &str) -> Json {
        let mut address = self.address.clone();
        let parts = partition::components(&self.components, &self.scope, key);
        address["partition"] = match parts.as_slice() {
            [one] => json!(one),
            _ => Json::String(json!(parts).to_string()),
        };
        address
    }

    fn directory_address(&self) -> Json {
        let mut address = self.address.clone();
        address["partition"] = json!(self.scope);
        address["item"] = json!("directory");
        address
    }

    fn check(&self, key: &str, doc: &Document) -> Result<()> {
        let mut keys = HashSet::new();
        let mut occurrences = HashSet::new();
        if &doc.pin != self.pin()?
            || doc.version < 1
            || doc.rows.len() > self.rows
            || (self.directory.is_some() && (doc.rows.len() != 1 || doc.rows[0].0 != key))
            || doc
                .rows
                .iter()
                .any(|(key, _)| !opaque(key) || !keys.insert(key))
            || doc.receipts.len() != (doc.version - 1) as usize
            || doc.receipts.iter().any(|(instance, step, receipt)| {
                receipt.root != self.root
                    || !keys.contains(&receipt.key)
                    || !occurrences.insert((instance, step))
            })
        {
            return Err("wrong Cosmos scope, malformed state or row budget exceeded".into());
        }
        Ok(())
    }

    async fn fetch(&self, address: Json, limit: u64) -> Result<(String, Json)> {
        if limit == 0 {
            return Err("Cosmos read budget exhausted".into());
        }
        let (code, mut value) = post(self.port, "/read", address, 5000, limit).await?;
        if code != 200 {
            return Err("Cosmos read unavailable".into());
        }
        let etag = value["etag"]
            .as_str()
            .filter(|s| !s.is_empty())
            .ok_or("missing Cosmos ETag")?
            .to_owned();
        Ok((etag, value["value"].take()))
    }

    async fn keys(&self) -> Result<Option<&[String]>> {
        let Some(index) = &self.directory else {
            return Ok(None);
        };
        let keys = index
            .get_or_try_init(|| async {
                let (_, value) = self.fetch(self.directory_address(), self.bytes).await?;
                let directory: Directory =
                    serde_json::from_value(value).map_err(|_| "malformed Cosmos directory")?;
                let mut seen = HashSet::new();
                if &directory.pin != self.pin()?
                    || directory.keys.len() > self.rows
                    || directory.keys.iter().any(|k| !opaque(k) || !seen.insert(k))
                {
                    return Err("invalid Cosmos directory".to_owned());
                }
                Ok(directory.keys)
            })
            .await?;
        Ok(Some(keys))
    }

    async fn load(&self, key: &str, limit: u64) -> Result<(String, Document)> {
        let (etag, value) = self.fetch(self.address(key), limit).await?;
        let doc = serde_json::from_value(value).map_err(|_| "malformed Cosmos document")?;
        self.check(key, &doc)?;
        Ok((etag, doc))
    }

    async fn write(
        &self,
        address: Json,
        etag: Option<String>,
        value: impl Serialize,
        limit: u64,
    ) -> Result<bool> {
        let body = json!({"address":address, "etag":etag, "value":value});
        if body.to_string().len() as u64 + 256 > limit {
            return Err("Cosmos item exceeds deployment byte budget".into());
        }
        let (code, reply) = post(self.port, "/write", body, 5000, 1024).await?;
        match code {
            200 if reply["committed"] == true => Ok(true),
            409 | 412 => Ok(false),
            _ => Err("Cosmos publication unconfirmed".into()),
        }
    }

    // Reserve equal shares of a scan for immutable members, including
    // revalidation. A publish must leave the whole collection readable
    // without coordinating writes with other physical partitions.
    fn item_limit(&self, count: usize) -> u64 {
        if count <= 1 {
            self.bytes
        } else {
            self.bytes / (count as u64 * 2)
        }
    }

    async fn seed(&self, key: &str, rows: Vec<(String, Json)>, limit: u64) -> Result<()> {
        let doc = Document {
            pin: self.pin()?.clone(),
            version: 1,
            rows,
            receipts: Vec::new(),
        };
        self.check(key, &doc)?;
        if !self.write(self.address(key), None, doc, limit).await? {
            return Err("Cosmos item already exists".into());
        }
        Ok(())
    }

    pub async fn initialize(&self, rows: Vec<(String, Json)>) -> Result<()> {
        if self.directory.is_none() {
            return self.seed("", rows, self.bytes).await;
        }
        let keys: Vec<_> = rows.iter().map(|(key, _)| key.clone()).collect();
        if keys.len() > self.rows || keys.iter().collect::<HashSet<_>>().len() != keys.len() {
            return Err("invalid Cosmos seed set".into());
        }
        for (key, row) in keys.iter().zip(rows) {
            self.seed(key, vec![row], self.item_limit(keys.len()))
                .await?;
        }
        if !self
            .write(
                self.directory_address(),
                None,
                Directory {
                    pin: self.pin()?.clone(),
                    keys,
                },
                self.bytes,
            )
            .await?
        {
            return Err("Cosmos directory already exists".into());
        }
        Ok(())
    }

    pub async fn snapshot(&self) -> Result<Vec<(String, Json)>> {
        let Some(keys) = self.keys().await? else {
            return Ok(self.load("", self.bytes).await?.1.rows);
        };
        // Two collects in the same order give every unchanged item a
        // common observation instant between passes. Never return a torn
        // snapshot or retry indefinitely under contention.
        let limit = self.item_limit(keys.len());
        let mut rows = Vec::with_capacity(keys.len());
        let mut tags = Vec::with_capacity(keys.len());
        for key in keys {
            let (tag, doc) = self.load(key, limit).await?;
            tags.push(tag);
            rows.extend(doc.rows);
        }
        if keys.len() > 1 {
            for (key, tag) in keys.iter().zip(tags) {
                let (current, _) = self.load(key, limit).await?;
                if current != tag {
                    return Err("Cosmos snapshot changed during acquisition".into());
                }
            }
        }
        Ok(rows)
    }

    pub async fn point(&self, key: &str) -> Result<Option<Json>> {
        let Some(item) = self.session(key).await? else {
            return Ok(None);
        };
        Ok(self
            .load(key, item.limit)
            .await?
            .1
            .rows
            .into_iter()
            .find(|(k, _)| k == key)
            .map(|(_, v)| v))
    }

    /// Bind the occurrence lookup before reading the subject or publishing.
    pub async fn session<'a>(&'a self, key: &'a str) -> Result<Option<Item<'a>>> {
        let keys = self.keys().await?;
        if keys.is_some_and(|keys| !keys.iter().any(|k| k == key)) {
            return Ok(None);
        }
        let limit = self.item_limit(keys.map_or(1, <[String]>::len));
        Ok(Some(Item {
            remote: self,
            key,
            limit,
            observed: None,
        }))
    }
}

pub(super) struct Item<'a> {
    remote: &'a Remote,
    key: &'a str,
    limit: u64,
    observed: Option<(String, Document)>,
}

impl Store for Item<'_> {
    async fn lookup(&mut self, id: Occurrence<'_>) -> Result<Option<Receipt>> {
        // A receipt and its row share one conditional item. Reuse that
        // observation for this attempt. A conflict always looks up afresh.
        let (etag, doc) = self.remote.load(self.key, self.limit).await?;
        let receipt = doc
            .receipts
            .iter()
            .find(|(instance, step, _)| instance == id.instance && *step == id.step)
            .map(|(_, _, r)| r.clone());
        self.observed = Some((etag, doc));
        Ok(receipt)
    }

    async fn read(&mut self, request: &Request<'_>) -> Result<Option<(i64, Json)>> {
        let (_, doc) = self.observed.as_ref().ok_or("missing Cosmos observation")?;
        Ok(doc
            .rows
            .iter()
            .find(|(k, _)| k == request.key)
            .map(|(_, v)| (doc.version, v.clone())))
    }

    async fn publish(&mut self, req: &Request<'_>, change: &Candidate) -> Result<bool> {
        let (etag, mut doc) = self.observed.take().ok_or("missing Cosmos observation")?;
        let occurrence = req.occurrence;
        if change.version != Some(doc.version)
            || doc
                .receipts
                .iter()
                .any(|(key, slot, _)| key == occurrence.instance && *slot == occurrence.step)
        {
            return Ok(false);
        }
        let (_, row) = doc
            .rows
            .iter_mut()
            .find(|(k, _)| k == req.key)
            .ok_or("missing remote subject")?;
        if let Some(after) = change.write() {
            *row = after.clone();
        }
        doc.version = doc
            .version
            .checked_add(1)
            .ok_or("remote version exhausted")?;
        doc.receipts.push((
            occurrence.instance.to_owned(),
            occurrence.step,
            Receipt {
                root: req.root.to_owned(),
                key: req.key.to_owned(),
                operation: req.operation.to_owned(),
                payload: req.payload.clone(),
                decision: change.decision.clone(),
            },
        ));
        self.remote.check(self.key, &doc)?;
        self.remote
            .write(self.remote.address(self.key), Some(etag), doc, self.limit)
            .await
    }
}
