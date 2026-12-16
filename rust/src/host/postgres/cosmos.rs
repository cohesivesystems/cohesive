//! Bounded emulator profile. One Cosmos item owns one root's ordered rows
//! and immutable step receipts. Replace the entire item under its ETag.
//! This intentionally trades concurrency for a small, inspectable commit
//! boundary. There is no distributed transaction with the PostgreSQL host.
use super::{Candidate, Json, Occurrence, Receipt, Request, Result, Store, infra, json};
use crate::host::connection::post;
use serde::{Deserialize, Serialize};
use std::collections::HashSet;

pub(super) struct Remote {
    pub root: String,
    pub reads: Vec<usize>,
    pub rule: infra::ItemRule,
    pub connection: String,
    port: u16,
    address: Json,
    pin: Json,
    rows: usize,
    bytes: u64,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Document {
    pin: Json,
    version: i64,
    rows: Vec<(String, Json)>,
    receipts: Vec<(String, i64, Receipt)>,
}

impl Remote {
    pub fn new(
        plan: crate::plan::realization::RemotePlan,
        pin: Json,
        partition: &str,
        port: u16,
    ) -> Self {
        let spec = plan.spec;
        let address = json!({"database":spec.database, "container":spec.container,
            "partition":partition,"connection":spec.offer.connection,"provider":spec.offer.provider});
        Self {
            root: plan.root.clone(),
            reads: plan.reads,
            rule: plan.rule,
            connection: spec.offer.connection,
            port,
            address,
            pin: json!({"deployment":pin,"subject":plan.root}),
            rows: spec.rows as usize,
            bytes: spec.bytes,
        }
    }

    fn check(&self, doc: &Document) -> Result<()> {
        let mut keys = HashSet::new();
        let mut occurrences = HashSet::new();
        if doc.pin != self.pin
            || doc.version < 1
            || doc.rows.len() > self.rows
            || doc.rows.iter().any(|(key, _)| !keys.insert(key))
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

    async fn load(&self) -> Result<(String, Document)> {
        let (code, mut value) =
            post(self.port, "/read", self.address.clone(), 5000, self.bytes).await?;
        if code != 200 {
            return Err("Cosmos read unavailable".into());
        }
        let etag = value["etag"]
            .as_str()
            .filter(|s| !s.is_empty())
            .ok_or("missing Cosmos ETag")?
            .to_owned();
        let doc = serde_json::from_value(value["value"].take())
            .map_err(|_| "malformed Cosmos document")?;
        self.check(&doc)?;
        Ok((etag, doc))
    }

    async fn write(&self, etag: Option<String>, doc: Document) -> Result<bool> {
        self.check(&doc)?;
        let body = json!({"address":self.address, "etag":etag, "value":doc});
        // Reserve headroom for the returned ETag. Never knowingly publish
        // a document this same binding cannot subsequently read.
        if body.to_string().len() as u64 + 256 > self.bytes {
            return Err("Cosmos item exceeds deployment byte budget".into());
        }
        let (code, reply) = post(self.port, "/write", body, 5000, 1024).await?;
        match code {
            200 if reply["committed"] == true => Ok(true),
            409 | 412 => Ok(false),
            _ => Err("Cosmos publication unconfirmed".into()),
        }
    }

    pub async fn initialize(&self, rows: Vec<(String, Json)>) -> Result<()> {
        let doc = Document {
            pin: self.pin.clone(),
            version: 1,
            rows,
            receipts: Vec::new(),
        };
        if !self.write(None, doc).await? {
            return Err("Cosmos item already exists".into());
        }
        Ok(())
    }

    pub async fn snapshot(&self) -> Result<Vec<(String, Json)>> {
        Ok(self.load().await?.1.rows)
    }

    pub async fn point(&self, key: &str) -> Result<Option<Json>> {
        Ok(self
            .snapshot()
            .await?
            .into_iter()
            .find(|(k, _)| k == key)
            .map(|(_, v)| v))
    }
}

impl Store for &Remote {
    async fn lookup(&mut self, id: Occurrence<'_>) -> Result<Option<Receipt>> {
        Ok(self
            .load()
            .await?
            .1
            .receipts
            .into_iter()
            .find(|(instance, step, _)| instance == id.instance && *step == id.step)
            .map(|(_, _, r)| r))
    }

    async fn read(&mut self, request: &Request<'_>) -> Result<Option<(i64, Json)>> {
        let (_, doc) = self.load().await?;
        Ok(doc
            .rows
            .into_iter()
            .find(|(k, _)| k == request.key)
            .map(|(_, v)| (doc.version, v)))
    }

    async fn publish(&mut self, req: &Request<'_>, change: &Candidate) -> Result<bool> {
        let (etag, mut doc) = self.load().await?;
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
        self.write(Some(etag), doc).await
    }
}
