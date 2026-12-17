//! Connection ownership and provider codecs for one pinned SQL statement.
//! Only commands constructed by LiveQuery reach SQLx. Credentials, providers'
//! diagnostic text and bound values never enter the placement explanation.
use super::{QueryCommand, QueryDialect, QueryDriver, QueryParameter};
use futures_util::TryStreamExt;
use serde_json::value::RawValue;
use sqlx::{
    AssertSqlSafe, ColumnIndex, ConnectOptions, Database, Decode, Encode, Executor, Pool, Row,
    Type,
    pool::PoolConnection,
    postgres::{PgConnectOptions, PgPoolOptions, PgSslMode},
    sqlite::{SqliteConnectOptions, SqlitePoolOptions},
};
use std::{
    net::IpAddr,
    path::Path,
    sync::Arc,
    time::{Duration, Instant},
};

pub(crate) fn postgres_options(url: &str) -> Result<PgConnectOptions, String> {
    if !(url.starts_with("postgres://") || url.starts_with("postgresql://")) {
        return Err("expected a PostgreSQL URL".into());
    }
    let mut options: PgConnectOptions = url
        .parse()
        .map_err(|_| "invalid PostgreSQL configuration")?;
    if matches!(options.get_ssl_mode(), PgSslMode::Disable) {
        let addr = options
            .get_host()
            .parse::<IpAddr>()
            .ok()
            .filter(IpAddr::is_loopback)
            .ok_or("PostgreSQL plaintext requires a loopback IP")?;
        options = options.hostaddr(addr);
    } else {
        options = options.ssl_mode(PgSslMode::VerifyFull);
    }
    Ok(options)
}

/// Both SQLite profiles require an existing host-bound file.
pub(crate) fn sqlite_options(file: &Path) -> Result<SqliteConnectOptions, String> {
    if !file.is_absolute() {
        return Err("expected an absolute SQLite file path".into());
    }
    Ok(SqliteConnectOptions::new()
        .filename(file)
        .create_if_missing(false)
        .pragma("trusted_schema", "OFF")
        .busy_timeout(Duration::from_millis(250))
        .row_buffer_size(8)
        .disable_statement_logging())
}

enum Connections {
    Postgres(sqlx::PgPool),
    Sqlite(sqlx::SqlitePool),
}

/// A lazy read-only SQLx pool associated with one trusted deployment domain.
/// Construct on a Tokio runtime and share across invocations. The host is
/// responsible for mapping the domain to the correct database and credentials.
pub struct SqlxDriver {
    domain: String,
    connections: Connections,
}

impl SqlxDriver {
    /// Register a PostgreSQL 16 URL. Require certificate and hostname
    /// verification except for explicitly disabled TLS on IP loopback.
    /// The first admitted request opens a connection. Use a read-only role.
    pub fn postgres(domain: &str, url: &str, max_connections: u32) -> Result<Self, String> {
        validate(domain, max_connections)?;
        let options = postgres_options(url)?;
        let options = options.disable_statement_logging().options([
            ("default_transaction_read_only", "on"),
            ("search_path", "pg_catalog"),
        ]);
        let pool = PgPoolOptions::new()
            .max_connections(max_connections)
            .connect_lazy_with(options);
        Ok(Self {
            domain: domain.into(),
            connections: Connections::Postgres(pool),
        })
    }

    /// Read an existing SQLite file by absolute path. No creation, migrations,
    /// writable handles, journal mode changes or URI configuration are required.
    pub fn sqlite(domain: &str, file: &Path, max_connections: u32) -> Result<Self, String> {
        validate(domain, max_connections)?;
        let options = sqlite_options(file)?
            .read_only(true)
            .pragma("query_only", "ON");
        let pool = SqlitePoolOptions::new()
            .max_connections(max_connections)
            .connect_lazy_with(options);
        Ok(Self {
            domain: domain.into(),
            connections: Connections::Sqlite(pool),
        })
    }

    /// Close idle connections and wait for outstanding checkouts to finish.
    pub async fn close(&self) {
        match &self.connections {
            Connections::Postgres(pool) => pool.close().await,
            Connections::Sqlite(pool) => pool.close().await,
        }
    }
}

fn validate(domain: &str, max: u32) -> Result<(), String> {
    if domain.trim().is_empty() || max == 0 {
        return Err("expected a database domain and positive pool capacity".into());
    }
    Ok(())
}

// Discard a checkout on error or if the caller drops the future mid-read.
// Only a fully drained statement returns its session to the reusable pool.
struct Checkout<DB: Database> {
    conn: PoolConnection<DB>,
    drained: bool,
}

impl<DB: Database> Checkout<DB> {
    async fn acquire(pool: &Pool<DB>) -> Result<Self, String> {
        let conn = pool
            .acquire()
            .await
            .map_err(|_| "database connection failed")?;
        Ok(Self {
            conn,
            drained: false,
        })
    }
}

impl<DB: Database> Drop for Checkout<DB> {
    fn drop(&mut self) {
        if !self.drained {
            self.conn.close_on_drop();
        }
    }
}

impl QueryDriver for SqlxDriver {
    fn domain(&self) -> &str {
        &self.domain
    }
    fn dialect(&self) -> QueryDialect {
        match self.connections {
            Connections::Postgres(_) => QueryDialect::Postgres,
            Connections::Sqlite(_) => QueryDialect::Sqlite,
        }
    }

    async fn read(
        &self,
        command: QueryCommand<'_>,
        accept: impl FnMut(&[u8]) -> Result<(), String> + Send,
    ) -> Result<(), String> {
        match &self.connections {
            Connections::Postgres(pool) => {
                let mut lease = Checkout::acquire(pool).await?;
                // Session-local settings are reapplied on every checkout. A
                // dropped client future alone cannot stop server-side work.
                let millis = command.timeout().as_millis().clamp(1, i32::MAX as u128);
                let qualified: bool = sqlx::query_scalar(
                    "SELECT current_setting('server_version_num')::int / 10000 = 16 \
                        AND current_setting('server_encoding') = 'UTF8' \
                        AND current_setting('transaction_read_only') = 'on' \
                        AND set_config('statement_timeout',$1,false) IS NOT NULL",
                )
                .bind(millis.to_string())
                .fetch_one(&mut *lease.conn)
                .await
                .map_err(|_| "PostgreSQL session setup failed")?;
                if !qualified {
                    return Err("expected read-only PostgreSQL 16 with UTF8 encoding".into());
                }
                stream::<sqlx::Postgres>(&mut lease.conn, command, accept).await?;
                lease.drained = true;
            }
            Connections::Sqlite(pool) => {
                let mut lease = Checkout::acquire(pool).await?;
                // The worker can be inside sqlite3_step after its Rust stream
                // is dropped. Losing the token interrupts the next VM callback.
                let token = Arc::new(());
                let alive = Arc::downgrade(&token);
                let start = Instant::now();
                let timeout = command.timeout();
                lease
                    .conn
                    .lock_handle()
                    .await
                    .map_err(|_| "SQLite handle unavailable")?
                    .set_progress_handler(1000, move || {
                        alive.strong_count() > 0 && start.elapsed() < timeout
                    });
                stream::<sqlx::Sqlite>(&mut lease.conn, command, accept).await?;
                lease
                    .conn
                    .lock_handle()
                    .await
                    .map_err(|_| "SQLite handle unavailable")?
                    .remove_progress_handler();
                lease.drained = true;
            }
        }
        Ok(())
    }
}

// PostgreSQL query_canceled and SQLite SQLITE_INTERRUPT can race the
// outer deadline. Keep that diagnostic useful without leaking provider text.
fn statement_error(error: sqlx::Error) -> &'static str {
    match error
        .as_database_error()
        .and_then(|db| db.code())
        .as_deref()
    {
        Some("57014" | "9") => "database query cancelled or timed out",
        _ => "database statement failed",
    }
}

// A single typed binding and decoding path for both dialects. SQLx decodes
// PostgreSQL's binary JSONB framing or SQLite's TEXT into borrowed JSON.
// The generated command supplies quoted identifiers and trusted SQL grammar.
// Every runtime value, including the partition, uses a separate placeholder.
async fn stream<'a, DB: Database>(
    conn: &mut DB::Connection,
    cmd: QueryCommand<'a>,
    mut accept: impl FnMut(&[u8]) -> Result<(), String> + Send,
) -> Result<(), String>
where
    for<'c> &'c mut DB::Connection: Executor<'c, Database = DB>,
    &'a str: Encode<'a, DB> + Type<DB>,
    i64: Encode<'a, DB> + Type<DB>,
    bool: Encode<'a, DB> + Type<DB>,
    DB::Arguments: sqlx::IntoArguments<DB>,
    usize: ColumnIndex<DB::Row>,
    for<'r> &'r RawValue: Decode<'r, DB> + Type<DB>,
{
    let mut query = sqlx::query::<DB>(AssertSqlSafe(cmd.sql()));
    for p in cmd.parameters {
        match p {
            QueryParameter::Text(v) => query.try_bind(v),
            QueryParameter::Integer(v) => query.try_bind(v),
            QueryParameter::Flag(v) => query.try_bind(v),
        }
        .map_err(|_| "database parameter encoding failed")?;
    }
    let mut rows = query.fetch(conn);
    while let Some(row) = rows.try_next().await.map_err(statement_error)? {
        if row.len() != 1 {
            return Err("expected one database result column".into());
        }
        let raw: &RawValue = row
            .try_get(0usize)
            .map_err(|_| "invalid database JSON column")?;
        accept(raw.get().as_bytes())?;
    }
    Ok(())
}
