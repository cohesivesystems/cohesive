//! Native database execution. The typed stage and query remain borrowed
//! from the admitted physical plan for the lifetime of a prepared reader.
use super::*;
use std::time::Duration;
#[cfg(feature = "databases")]
mod driver;
#[cfg(feature = "databases")]
pub use driver::SqlxDriver;
#[cfg(feature = "databases")]
pub(crate) use driver::{postgres_options, sqlite_options};
mod result;
#[cfg(test)]
mod tests;

/// Per-invocation bounds. An exceeded bound fails the entire invocation.
#[derive(Debug, Clone, Copy)]
pub struct QueryLimits {
    /// Total top-level and collected rows across the result.
    pub max_rows: usize,
    /// UTF-8 bytes of provider JSON before converting it to Rust values.
    pub max_bytes: usize,
    /// Deadline for database acquisition and execution, including reads.
    pub timeout: Duration,
}

impl Default for QueryLimits {
    fn default() -> Self {
        Self {
            max_rows: 10_000,
            max_bytes: 8 * 1024 * 1024,
            timeout: Duration::from_secs(10),
        }
    }
}

use super::placement::{Action, Parameter, Strategy};
pub use super::sql::Dialect as QueryDialect;

/// One required argument in SQL placeholder order. The statement owns the
/// type and position. The caller supplies only the trusted scope and inputs.
#[derive(PartialEq)]
pub enum QueryParameter<'a> {
    /// Text, including enum wire tokens and the host partition.
    Text(&'a str),
    /// Signed 64-bit integer without a floating-point conversion.
    Integer(i64),
    /// Native PostgreSQL Boolean or SQLite zero/one integer.
    Flag(bool),
}

/// Read-only command borrowed for a single invocation. Only the planner
/// constructs commands. Implementations must never interpolate parameters.
pub struct QueryCommand<'a> {
    sql: &'a str,
    parameters: Vec<QueryParameter<'a>>,
    timeout: Duration,
}

impl QueryCommand<'_> {
    /// SQL emitted by the adapter for the exact pinned physical plan.
    pub fn sql(&self) -> &str {
        self.sql
    }

    /// All required values in placeholder order, including the partition.
    pub fn parameters(&self) -> &[QueryParameter<'_>] {
        &self.parameters
    }

    /// Per-request deadline budget for native cancellation or lock waits.
    pub fn timeout(&self) -> Duration {
        self.timeout
    }
}

/// A trusted binding to one database. Keep connection details outside
/// deployment evidence. Reuse sessions only within this execution domain.
pub trait QueryDriver: Sync {
    /// Stable execution domain from the host's connection registry.
    fn domain(&self) -> &str;
    /// Engine associated with the registered connection.
    fn dialect(&self) -> QueryDialect;
    /// Execute one read-only statement in one snapshot. Forward the sole
    /// non-null JSON column as UTF-8 in provider order, propagating every
    /// callback failure immediately. Release the reader on every exit,
    /// including cancellation by dropping the future. Redact provider
    /// diagnostics before returning them. Do not retry or change targets.
    fn read(
        &self,
        command: QueryCommand<'_>,
        accept: impl FnMut(&[u8]) -> Result<(), String> + Send,
    ) -> impl Future<Output = Result<(), String>> + Send;
}

/// A pinned query sharing the host's driver. Each call owns its parameter
/// values, result budget and in-flight reader. No caller snapshots are used.
pub struct LiveQuery<'a, D> {
    driver: &'a D,
    query: &'a QueryPlan,
    statement: Statement,
}

// Owned by the linked host after admission, independent of the temporary
// placement report. Only the borrowed plan and the driver live elsewhere.
pub(crate) struct Statement {
    sql: String,
    slots: Vec<Option<usize>>,
    aggregate_limit: Option<usize>,
    limits: QueryLimits,
}

impl PhysicalPlan<'_> {
    /// Check the approved physical pin, database domain and dialect before
    /// any I/O. Only a complete single-statement placement is executable.
    /// Reuse this binding for requests with different partitions or arguments.
    pub fn live<'a, D: QueryDriver>(
        &'a self,
        pin: &str,
        driver: &'a D,
        limits: QueryLimits,
    ) -> Check<LiveQuery<'a, D>> {
        Ok(LiveQuery {
            driver,
            query: self.query,
            statement: self.admit(pin, driver, limits)?,
        })
    }

    pub(crate) fn admit(
        &self,
        pin: &str,
        driver: &impl QueryDriver,
        limits: QueryLimits,
    ) -> Check<Statement> {
        self.check_pin(pin)?;
        let Strategy::Statement(dialect) = &self.strategy else {
            return Err("live query requires one admitted database statement".into());
        };
        let [stage] = self.manifest.stages.as_slice() else {
            return Err("expected one stage for the statement strategy".into());
        };
        let Action::Statement(crate::plan::codec::placement::Statement {
            statement,
            parameters,
            aggregate,
        }) = &stage.action
        else {
            return Err("expected a SQL statement stage".into());
        };
        if stage.location != driver.domain() || *dialect != driver.dialect() {
            return Err("database domain or dialect mismatch".into());
        }
        if limits.max_bytes == 0 || limits.max_rows == 0 || limits.timeout.is_zero() {
            return Err("positive database limits required".into());
        }
        let slots = parameters
            .iter()
            .map(|p| match p {
                Parameter::Partition => Ok(None),
                Parameter::Argument(name) => {
                    self.query.params.resolve(name).map(|(slot, _)| Some(slot))
                }
            })
            .collect::<Check<_>>()?;
        Ok(Statement {
            sql: statement.clone(),
            slots,
            limits,
            aggregate_limit: aggregate.as_ref().map(|c| c.max_input_rows),
        })
    }
}

impl<D: QueryDriver> LiveQuery<'_, D> {
    /// Validate exactly one `{"args":{...}}` request, bind the trusted
    /// partition separately and return a complete result or a named query
    /// failure. Protocol, driver and limit violations publish no prefix.
    pub async fn execute(&self, partition: &str, request: &[u8]) -> Check<Json> {
        let crate::plan::runtime::QueryRequest { args } =
            strict::request_object(request).map_err(|_| "invalid database query input")?;
        let args = self.query.arguments(partition, args)?;
        self.statement
            .run(self.query, self.driver, partition, &args)
            .await
            .map(Into::into)
    }
}

impl Statement {
    pub(crate) async fn run(
        &self,
        query: &QueryPlan,
        driver: &impl QueryDriver,
        partition: &str,
        args: &Row,
    ) -> Check<QueryResult<Json>> {
        let parameters = self
            .slots
            .iter()
            .map(|slot| match slot.map(|i| &args[i]) {
                None => QueryParameter::Text(partition),
                Some(Value::Text(v)) => QueryParameter::Text(v),
                Some(Value::Integer(v)) => QueryParameter::Integer(*v),
                Some(Value::Flag(v)) => QueryParameter::Flag(*v),
                _ => unreachable!("scalar query parameters"),
            })
            .collect();
        let command = QueryCommand {
            sql: &self.sql,
            parameters,
            timeout: self.limits.timeout,
        };
        let mut output = result::Results::new(
            &query.result,
            &query.enums,
            self.aggregate_limit,
            &self.limits,
        );
        command.stream(driver, |raw| output.accept(raw)).await?;
        output.finish()
    }
}

impl<'a> QueryCommand<'a> {
    /// Only prepared adapter SQL may cross this boundary.
    pub(in crate::plan) fn scan(sql: &'a str, timeout: Duration) -> Self {
        Self {
            sql,
            parameters: Vec::new(),
            timeout,
        }
    }

    pub(in crate::plan) async fn stream(
        self,
        driver: &impl QueryDriver,
        mut accept: impl FnMut(&[u8]) -> Check<()> + Send,
    ) -> Check<()> {
        // A callback error poisons the invocation even if an adapter
        // mistakenly swallows it while draining or closing its reader.
        let mut accepted = Ok(());
        let timeout = self.timeout;
        let read = driver.read(self, |raw| {
            if accepted.is_ok() {
                accepted = accept(raw);
            }
            accepted.clone()
        });
        tokio::time::timeout(timeout, read)
            .await
            .map_err(|_| "database query timed out")??;
        accepted
    }
}
