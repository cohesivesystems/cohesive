//! Local Elasticsearch adapter for one exclusively owned first generation.
//! Acknowledged whole-document replacements may replay after a lost checkpoint.
//! External versions fence any earlier request still in flight after a timeout.
use super::{Json, Publication, Result, json};
use crate::host::connection::request;

const TIMEOUT_MS: u64 = 1200;
const LIMIT: u64 = 4 * 1024 * 1024;

impl Publication {
    async fn send(
        &self,
        method: &'static str,
        path: &str,
        body: Option<Json>,
    ) -> Result<(u16, Json)> {
        request(self.port, method, path, body, TIMEOUT_MS, LIMIT).await
    }

    /// Reject foreign aliases, including unexpected routing, filters and multiple owners.
    pub(super) async fn bound(&self) -> Result<bool> {
        let name = &self.plan.alias;
        let (status, value) = self.send("GET", &format!("/_alias/{name}"), None).await?;
        match status {
            404 if value["status"] == 404 && value["error"].is_string() => Ok(false),
            200 if value == json!({(self.index()):{"aliases":{(name):{}}}}) => Ok(true),
            _ => Err(format!(
                "cannot verify Elasticsearch alias ownership ({status})"
            )),
        }
    }

    pub(super) async fn ensure(&self) -> Result<()> {
        let (status, body) = self
            .send(
                "PUT",
                &format!("/{}", self.index()),
                Some(json!({"mappings":{"enabled":false}})),
            )
            .await?;
        if (status == 200 && body["acknowledged"] == true)
            || (status == 400 && body["error"]["type"] == "resource_already_exists_exception")
        {
            return Ok(());
        }
        Err(format!("Elasticsearch index creation failed ({status})"))
    }

    // Preserve the projected record in _source. Only the physical _id needs
    // a bounded, path-safe representation. Legacy text IDs stay unchanged.
    fn document_key(&self, key: &str) -> Result<(String, Json)> {
        if self.plan.key_fields.is_some() {
            let fields: std::collections::BTreeMap<String, Json> =
                serde_json::from_str(key).map_err(|e| format!("invalid publication key: {e}"))?;
            let compact = serde_json::to_string(&fields).map_err(|e| e.to_string())?;
            Ok((crate::plan::fingerprint(&compact), json!(fields)))
        } else {
            check_key(key)?;
            Ok((key.to_owned(), Json::String(key.to_owned())))
        }
    }

    pub(in crate::host::postgres) async fn read(&self, key: &str) -> Result<Json> {
        let (key, expected) = self.document_key(key)?;
        let path = format!("/{}/_doc/{key}", self.plan.alias);
        let (status, mut value) = self.send("GET", &path, None).await?;
        if value["_index"] == self.index() && value["_id"] == key {
            match status {
                404 if value["found"] == false && value.get("error").is_none() => {
                    return Ok(json!([]));
                }
                200 if value["found"] == true
                    && value["_source"][&self.plan.column] == expected =>
                {
                    return value["_source"]
                        .get_mut(&self.plan.items)
                        .map(Json::take)
                        .ok_or_else(|| "missing page collection".into());
                }
                _ => (),
            }
        }
        Err(format!(
            "unavailable or invalid Elasticsearch document ({status})"
        ))
    }
}

pub(super) fn check_key(key: &str) -> Result<()> {
    if key.len() > 512 || !crate::plan::valid_id(key) {
        return Err("invalid publication key".into());
    }
    Ok(())
}

impl crate::PageDestination for Publication {
    async fn prepare(&self) -> Result<()> {
        if !self.bound().await? {
            self.ensure().await?;
        }
        Ok(())
    }
    async fn promote(&self) -> Result<()> {
        if self.bound().await? {
            return Ok(());
        }
        let action = json!({"actions":[{"add":{"index":self.index(),"alias":self.plan.alias}}]});
        let (status, body) = self.send("POST", "/_aliases", Some(action)).await?;
        if status == 200 && body["acknowledged"] == true && body["errors"] != true {
            return Ok(());
        }
        Err(format!("Elasticsearch promotion failed ({status})"))
    }

    fn batch_size(&self) -> usize {
        32
    }

    async fn replace_batch(&self, pages: Vec<(String, Json)>, version: i64) -> Result<()> {
        let mut buffer = Vec::new();
        let mut keys = Vec::new();
        for (raw, items) in pages {
            let (key, field) = self.document_key(&raw)?;
            let action = json!({"index":{"_id":key,"version":version,"version_type":"external"}});
            let doc = json!({(&self.plan.column):field,(&self.plan.items):items});
            let line = format!("{action}\n{doc}\n");
            if !keys.is_empty() && (buffer.len() + line.len() > BULK_BYTES || keys.len() == 32) {
                self.flush(std::mem::take(&mut buffer), &keys, version)
                    .await?;
                keys.clear();
            }
            if line.len() > BULK_BYTES {
                self.replace(&raw, doc[&self.plan.items].clone(), version)
                    .await?;
            } else {
                keys.push(key);
                buffer.extend_from_slice(line.as_bytes());
            }
        }
        if !keys.is_empty() {
            self.flush(buffer, &keys, version).await?;
        }
        Ok(())
    }

    async fn replace(&self, key: &str, items: Json, version: i64) -> Result<()> {
        let (key, field) = self.document_key(key)?;
        let body = json!({(&self.plan.column):field,(&self.plan.items):items});
        let path = format!(
            "/{}/_doc/{key}?version_type=external&version={version}",
            self.index()
        );
        let (status, reply) = self.send("PUT", &path, Some(body)).await?;
        if matches!(status, 200 | 201)
            && reply["_index"] == self.index()
            && reply["_id"] == key
            && reply["_version"] == version
            && reply["_shards"]["failed"] == 0
        {
            return Ok(());
        }
        Err(format!("Elasticsearch page replacement failed ({status})"))
    }
}

const BULK_BYTES: usize = 1024 * 1024;

impl Publication {
    async fn flush(&self, bytes: Vec<u8>, keys: &[String], version: i64) -> Result<()> {
        let path = format!("/{}/_bulk", self.index());
        let (status, reply) = crate::host::connection::send(
            self.port,
            "POST",
            &path,
            bytes,
            "application/x-ndjson",
            TIMEOUT_MS,
            LIMIT,
        )
        .await?;
        if status != 200 || !confirmed(&reply, self.index(), keys, version) {
            return Err(format!(
                "unconfirmed Elasticsearch bulk replacement ({status})"
            ));
        }
        Ok(())
    }
}

// Bulk HTTP success alone does not attest to any individual replacement.
fn confirmed(reply: &Json, index: &str, keys: &[String], version: i64) -> bool {
    reply["errors"] == false
        && reply["items"].as_array().is_some_and(|items| {
            items.len() == keys.len()
                && items.iter().zip(keys).all(|(item, key)| {
                    let op = &item["index"];
                    matches!(op["status"].as_u64(), Some(200 | 201))
                        && op.get("error").is_none()
                        && op["_index"] == index
                        && op["_id"] == key.as_str()
                        && op["_version"] == version
                        && op["_shards"]["failed"] == 0
                })
        })
}

#[test]
fn every_bulk_item_must_confirm_the_ordered_replacement() {
    let keys = ["a".to_string(), "b".to_string()];
    let item = |key| json!({"index":{"status":201,"_id":key,"_index":"generation","_version":7,"_shards":{"failed":0}}});
    let reply = json!({"errors":false,"items":[item("a"),item("b")]});
    assert!(confirmed(&reply, "generation", &keys, 7));
    assert!(!confirmed(&reply, "generation", &keys, 8));
    assert!(!confirmed(&reply, "other", &keys, 7));
    assert!(!confirmed(&reply, "generation", &keys[..1], 7));
    for (path, value) in [
        ("/errors", json!(true)),
        ("/items/1/index/_id", json!("a")),
        ("/items/1/index/status", json!(409)),
        ("/items/1/index/_version", json!(6)),
        ("/items/1/index/_shards/failed", json!(1)),
    ] {
        let mut malformed = reply.clone();
        *malformed.pointer_mut(path).unwrap() = value;
        assert!(!confirmed(&malformed, "generation", &keys, 7));
    }
}
