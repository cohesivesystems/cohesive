//! Host-owned realizations, indexed by the same immutable operation slots
//! used by routes and process steps. No SQL or credentials in application IR.
use crate::{
    QueryDriver, QueryLimits, QueryPins, QueryPlan,
    plan::{Row, application::Application, query::live::Statement, runtime::QueryResult},
};
use serde_json::Value as Json;
use std::{collections::BTreeMap, pin::Pin, sync::Arc};

type Read<'a> = Pin<Box<dyn Future<Output = Result<QueryResult<Json>, String>> + Send + 'a>>;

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
pub(super) struct Queries {
    readers: BTreeMap<usize, Box<dyn Reader>>,
    #[cfg(unix)]
    pub(super) pins: QueryPins,
}

impl Queries {
    pub(super) fn bind<D: QueryDriver + Send + 'static>(
        app: &Application,
        deployment: &[u8],
        pins: QueryPins,
        driver: D,
        limits: QueryLimits,
    ) -> Result<Self, String> {
        let mut readers = BTreeMap::new();
        let driver = Arc::new(driver);
        for (i, query) in app.queries() {
            let id = query.id();
            let pin = pins
                .get(id)
                .ok_or_else(|| format!("{id}: missing physical pin"))?;
            let statement = query
                .place(Some(deployment))?
                .admit(pin, driver.as_ref(), limits)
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
        if pins.len() != readers.len() || readers.is_empty() {
            return Err("expected exactly the application's query pins".into());
        }
        Ok(Self {
            readers,
            #[cfg(unix)]
            pins,
        })
    }

    pub(super) fn ready(&self, app: &Application) -> Result<(), String> {
        if app.durable {
            return Err("durable application requires journal resume".into());
        }
        if app.queries().any(|(i, _)| !self.readers.contains_key(&i)) {
            return Err("unbound application queries: supply a deployment, pins and driver".into());
        }
        Ok(())
    }

    pub(super) async fn execute(
        &self,
        operation: usize,
        partition: &str,
        args: &Row,
    ) -> Result<QueryResult<Json>, String> {
        self.readers
            .get(&operation)
            .ok_or("unbound query")?
            .execute(partition, args)
            .await
    }
}
