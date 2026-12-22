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

    pub(in crate::host::postgres) async fn read(&self, key: &str) -> Result<Json> {
        check_key(key)?;
        let path = format!("/{}/_doc/{key}", self.plan.alias);
        let (status, mut value) = self.send("GET", &path, None).await?;
        if value["_index"] == self.index() && value["_id"] == key {
            match status {
                404 if value["found"] == false && value.get("error").is_none() => {
                    return Ok(json!([]));
                }
                200 if value["found"] == true && value["_source"][&self.plan.column] == key => {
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

    async fn replace(&self, key: &str, items: Json, version: i64) -> Result<()> {
        check_key(key)?;
        let body = json!({(&self.plan.column):key,(&self.plan.items):items});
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
