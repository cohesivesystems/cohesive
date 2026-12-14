//! Host-owned realizations, indexed by the same immutable operation slots
//! used by routes and process steps. No SQL or credentials in application IR.
use crate::{
    QueryDriver, QueryLimits, QueryPlan,
    plan::{Row, application::Application, query::live::Statement},
};
use serde_json::Value as Json;
use std::{collections::BTreeMap, pin::Pin, sync::Arc};

type Read<'a> = Pin<Box<dyn Future<Output = Result<Json, String>> + Send + 'a>>;

// Erase the pool type once at the host boundary, outside the result row loop.
trait Reader: Send + Sync {
    fn execute<'a>(&'a self, partition: &'a str, args: &'a Row) -> Read<'a>;
}

struct Bound<D> {
    driver: Arc<D>,
    statement: Statement,
    query: Arc<QueryPlan>,
}

impl<D: QueryDriver + Send> Reader for Bound<D> {
    fn execute<'a>(&'a self, partition: &'a str, args: &'a Row) -> Read<'a> {
        Box::pin(
            self.statement
                .run(&self.query, self.driver.as_ref(), partition, args),
        )
    }
}

#[derive(Default)]
pub(super) struct Queries(BTreeMap<usize, Box<dyn Reader>>);

impl Queries {
    pub(super) fn bind<D: QueryDriver + Send + 'static>(
        app: &Application,
        deployment: &[u8],
        mut pins: BTreeMap<String, String>,
        driver: D,
        limits: QueryLimits,
    ) -> Result<Self, String> {
        let mut readers = BTreeMap::new();
        let driver = Arc::new(driver);
        for (i, query) in app.queries() {
            let id = query.id();
            let pin = pins
                .remove(id)
                .ok_or_else(|| format!("{id}: missing physical pin"))?;
            let statement = query
                .place(Some(deployment))?
                .admit(&pin, driver.as_ref(), limits)
                .map_err(|e| format!("{id}: {e}"))?;
            readers.insert(
                i,
                Box::new(Bound {
                    driver: driver.clone(),
                    statement,
                    query: query.clone(),
                }) as Box<dyn Reader>,
            );
        }
        if !pins.is_empty() || readers.is_empty() {
            return Err("expected exactly the application's query pins".into());
        }
        Ok(Self(readers))
    }

    pub(super) fn ready(&self, app: &Application) -> Result<(), String> {
        if app.queries().any(|(i, _)| !self.0.contains_key(&i)) {
            return Err("unbound application queries: supply a deployment, pins and driver".into());
        }
        Ok(())
    }

    pub(super) async fn execute(
        &self,
        operation: usize,
        partition: &str,
        args: &Row,
    ) -> Result<Json, String> {
        self.0
            .get(&operation)
            .ok_or("unbound query")?
            .execute(partition, args)
            .await
    }
}
