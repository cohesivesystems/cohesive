//! Native command-line deployment settings shared by run, stdio and dev.
//! Read configuration only when a caller explicitly provides deployment files.
use cohesive_host::Runtime;
#[cfg(feature = "databases")]
use std::env;
use std::fs;

pub(super) fn read_file(path: &str) -> Result<Vec<u8>, String> {
    fs::read(path).map_err(|e| format!("{path}: {e}"))
}

pub(super) fn bind(runtime: Runtime, files: &[String]) -> Result<Runtime, String> {
    match files {
        [] => Ok(runtime),
        #[cfg(feature = "databases")]
        [deployment, pins] => {
            let pins =
                serde_json::from_slice(&read_file(pins)?).map_err(|_| "invalid query pins")?;
            let (driver, limits) = database(8)?;
            runtime.with_queries(&read_file(deployment)?, pins, driver, limits)
        }
        _ => Err("expected a deployment and pins with the databases feature".into()),
    }
}

// Credentials and the domain-to-database registration belong to the host,
// independently of the model, deployment file and incoming JSON lines.
#[cfg(feature = "databases")]
pub(super) fn database(
    capacity: u32,
) -> Result<(cohesive_host::SqlxDriver, cohesive_host::QueryLimits), String> {
    use cohesive_host::{QueryLimits, SqlxDriver};
    use std::{path::Path, time::Duration};

    fn limit<T: std::str::FromStr>(name: &str, default: T) -> Result<T, String> {
        match env::var(name) {
            Ok(value) => value.parse().map_err(|_| format!("invalid {name}")),
            Err(env::VarError::NotPresent) => Ok(default),
            Err(_) => Err(format!("invalid {name}")),
        }
    }

    let defaults = QueryLimits::default();
    let limits = QueryLimits {
        max_rows: limit("COHESIVE_QUERY_MAX_ROWS", defaults.max_rows)?,
        max_bytes: limit("COHESIVE_QUERY_MAX_BYTES", defaults.max_bytes)?,
        timeout: Duration::from_millis(limit(
            "COHESIVE_QUERY_TIMEOUT_MS",
            defaults.timeout.as_millis() as u64,
        )?),
    };
    let domain =
        env::var("COHESIVE_DATABASE_DOMAIN").map_err(|_| "missing COHESIVE_DATABASE_DOMAIN")?;
    let driver = match (
        env::var_os("COHESIVE_SQLITE_PATH"),
        env::var_os("COHESIVE_POSTGRES_URL"),
    ) {
        (Some(path), None) => SqlxDriver::sqlite(&domain, Path::new(&path), capacity)?,
        (None, Some(url)) => SqlxDriver::postgres(
            &domain,
            url.to_str().ok_or("invalid PostgreSQL URL")?,
            capacity,
        )?,
        _ => return Err("set exactly one of COHESIVE_SQLITE_PATH or COHESIVE_POSTGRES_URL".into()),
    };
    Ok((driver, limits))
}
