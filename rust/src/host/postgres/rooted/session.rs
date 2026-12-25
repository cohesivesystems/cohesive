//! Worker-owned resources for a single bound rooted view.
use super::{
    BackfillPlan, ConnectOptions, PgConnection, Result, RootedImpact, database, postgres_options,
};
#[cfg(feature = "mongodb")]
use crate::host::mongo;
use sqlx::{Connection, postgres::PgConnectOptions};
use std::collections::BTreeMap;

/// A serial build and change worker. Reuse is local to the bound plan, resources,
/// view and page size. Each change still owns a fresh transaction. Call
/// [`Self::close`] before shutting down the async runtime.
pub struct BackfillSession<'a> {
    plan: &'a BackfillPlan,
    name: String,
    size: i64,
    options: PgConnectOptions,
    connection: Option<PgConnection>,
    #[cfg(feature = "mongodb")]
    readers: mongo::Readers<'a>,
}

impl BackfillPlan {
    /// Bind one resident worker. PostgreSQL connects on first use and MongoDB
    /// shares one driver client per logical resource. No source or generation
    /// state is cached. Create a new worker to change bindings.
    /// # Errors
    /// Rejects invalid provider configuration or view bounds. Live capability
    /// checks run at execution time, including on subsequent deliveries.
    pub async fn session(
        &self,
        resources: &BTreeMap<String, String>,
        url: &str,
        name: &str,
        size: i64,
    ) -> Result<BackfillSession<'_>> {
        self.validate_refresh(resources, name, size)?;
        Ok(BackfillSession {
            plan: self,
            name: name.to_owned(),
            size,
            options: postgres_options(url)?,
            connection: None,
            #[cfg(feature = "mongodb")]
            readers: mongo::Readers::open(&self.documents, resources).await?,
        })
    }
}

impl BackfillSession<'_> {
    /// Publish or resume a generation under the stable-input contract of
    /// [`BackfillPlan::rebuild`].
    /// # Errors
    /// Retry a failed build with the same inputs from its durable checkpoint.
    pub async fn rebuild(&mut self) -> Result<()> {
        self.run(None).await
    }

    /// Refresh the owners of one committed change, as in [`BackfillPlan::apply_change`].
    /// # Errors
    /// Rejects invalid changes, unavailable bindings or failed refreshes. After
    /// any failure, the caller owns redelivery, including uncertain commits.
    pub async fn apply_change(&mut self, bytes: &[u8]) -> Result<()> {
        self.run(Some(self.plan.impact(bytes)?)).await
    }

    pub(super) async fn run(&mut self, change: Option<RootedImpact>) -> Result<()> {
        #[cfg(feature = "mongodb")]
        self.readers.verify().await?;
        // A cancelled future or failed operation drops the checkout. Only a
        // confirmed commit can return a socket and its prepared statements.
        let mut db = match self.connection.take() {
            Some(db) => db,
            None => self.options.connect().await.map_err(database)?,
        };
        match change {
            Some(impact) => {
                self.plan
                    .refresh(
                        &mut db,
                        &self.name,
                        self.size,
                        &impact,
                        #[cfg(feature = "mongodb")]
                        &self.readers.inputs,
                    )
                    .await?
            }
            None => {
                self.plan
                    .build(
                        &mut db,
                        &self.name,
                        self.size,
                        #[cfg(feature = "mongodb")]
                        &self.readers.inputs,
                    )
                    .await?
            }
        }
        self.connection = Some(db);
        Ok(())
    }

    /// Release the PostgreSQL socket and drain every MongoDB client. Closing
    /// is best effort and does not affect previously acknowledged commits.
    pub async fn close(self) {
        if let Some(db) = self.connection {
            let _ = db.close().await;
        }
        #[cfg(feature = "mongodb")]
        self.readers.close().await;
    }
}

// The Python conformance harness owns the disposable stores and supplies the
// actual Lean artifact after the one-shot CLI has exercised crash recovery.
#[cfg(all(test, feature = "mongodb"))]
mod tests {
    use super::*;
    use mongodb::{
        Client,
        bson::{Document, doc},
    };

    async fn pid(session: &mut BackfillSession<'_>) -> i32 {
        sqlx::query_scalar("select pg_backend_pid()")
            .fetch_one(session.connection.as_mut().unwrap())
            .await
            .unwrap()
    }

    #[tokio::test]
    #[ignore = "run via rust/examples/rooted.py --mongo"]
    async fn resident_recovery() {
        let url = std::env::var("ROOTED_TEST_SQL").unwrap();
        let uri = std::env::var("ROOTED_TEST_DIRECTORY").unwrap();
        let file = std::env::var("ROOTED_TEST_ARTIFACT").unwrap();
        let plan = BackfillPlan::load(&std::fs::read(file).unwrap()).unwrap();
        let client = Client::with_uri_str(&uri).await.unwrap();
        let docs = client
            .default_database()
            .unwrap()
            .collection::<Document>("facilities");
        let resources = BTreeMap::from([("directory".into(), uri)]);
        let mut worker = plan.session(&resources, &url, "resident", 1).await.unwrap();
        let change = br#"{"input":"facilities","after":{"id":"next","name":"stale"}}"#;
        worker.rebuild().await.unwrap();
        let first = pid(&mut worker).await;
        worker.apply_change(change).await.unwrap();
        assert_eq!(first, pid(&mut worker).await);

        // MongoDB returns an empty cursor on collection loss. Never publish
        // nulls in that case, even after a successful catalog check.
        docs.drop().await.unwrap();
        assert!(
            worker
                .apply_change(change)
                .await
                .unwrap_err()
                .contains("missing MongoDB collection")
        );
        let read = async || {
            plan.get(&url, "resident", "C").await.unwrap().unwrap()["Stops"][0]["FacilityName"]
                .clone()
        };
        assert_eq!(read().await, "New");
        docs.insert_one(doc! {"_id":"next","Name":"Recovered"})
            .await
            .unwrap();

        let mut admin = super::super::connect(&url).await.unwrap();
        let killed: bool = sqlx::query_scalar("select pg_terminate_backend($1,5000)")
            .bind(first)
            .fetch_one(&mut admin)
            .await
            .unwrap();
        assert!(killed);
        assert!(worker.apply_change(change).await.is_err());
        assert!(worker.connection.is_none());
        assert_eq!(read().await, "New");
        worker.apply_change(change).await.unwrap();
        assert_ne!(first, pid(&mut worker).await);
        assert_eq!(read().await, "Recovered");

        // Cancellation while waiting for the publication lock must not return
        // a busy or aborted connection to the next caller.
        let mut tx = admin.begin().await.unwrap();
        sqlx::query("select id from cohesive_paged_generations where name='resident' for update")
            .execute(&mut *tx)
            .await
            .unwrap();
        let delivery = worker.apply_change(change);
        assert!(
            tokio::time::timeout(std::time::Duration::from_secs(1), delivery)
                .await
                .is_err()
        );
        assert!(worker.connection.is_none());
        tx.rollback().await.unwrap();
        worker.apply_change(change).await.unwrap();
        worker.close().await;
        client.shutdown().await;
    }
}
