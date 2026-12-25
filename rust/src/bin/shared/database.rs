//! Native command-line deployment settings shared by run, stdio and dev.
//! Read configuration only when a caller explicitly provides deployment files.
use cohesive_host::Runtime;
#[cfg(feature = "databases")]
use std::env;
use std::fs;

/// Shared commands for the SDK and standalone deployment host.
#[cfg(feature = "databases")]
#[derive(clap::Subcommand)]
pub(super) enum Deployment {
    /// Install and seed a fresh deployment (COHESIVE_SETUP=1).
    Seed { deployment: String, file: String },
    /// Apply the declared data import (COHESIVE_SETUP=1).
    Import { deployment: String, file: String },
    /// Advance a subscriber's event-time watermark.
    Watermark {
        deployment: String,
        subscriber: String,
        #[arg(allow_negative_numbers = true)]
        milliseconds: i64,
    },
    /// Rebuild a publication on its pinned installation (COHESIVE_SETUP=1).
    Resync { deployment: String },
    /// Report index advice without opening a database.
    RecommendIndexes {
        deployment: String,
        observations: Option<String>,
    },
    /// Install declared indexes (COHESIVE_SETUP=1).
    PrepareIndexes { deployment: String },
    /// Inspect realized resources and check their guarantees.
    InspectInfra { deployment: String },
    /// Verify the deployment and serve its HTTP API.
    Serve { deployment: String },
}

#[cfg(feature = "databases")]
pub(super) fn open(path: &str) -> Result<cohesive_host::PostgresApplication, String> {
    connect(cohesive_host::PostgresDeployment::load(&read_file(path)?)?)
}

#[cfg(feature = "databases")]
fn setup(command: &str, path: &str) -> Result<cohesive_host::PostgresApplication, String> {
    if env::var("COHESIVE_SETUP").as_deref() != Ok("1") {
        return Err(format!("{command} requires COHESIVE_SETUP=1"));
    }
    open(path)
}

#[cfg(feature = "databases")]
impl Deployment {
    pub(super) async fn execute(self) -> Result<(), String> {
        match self {
            Self::Watermark {
                deployment,
                subscriber,
                milliseconds,
            } => {
                let pg = open(&deployment)?;
                let evicted = pg.advance_watermark(&subscriber, milliseconds).await?;
                println!(
                    "{}",
                    serde_json::json!({"subscriber":subscriber,"watermarkMs":milliseconds,"evicted":evicted})
                );
            }
            Self::RecommendIndexes {
                deployment,
                observations,
            } => {
                let plan = cohesive_host::PostgresDeployment::load(&read_file(&deployment)?)?;
                let data = observations.as_deref().map(read_file).transpose()?;
                println!(
                    "{}",
                    serde_json::json!(plan.recommend_indexes(data.as_deref())?)
                );
            }
            Self::Seed { deployment, file } => {
                setup("seed", &deployment)?
                    .initialize_json(&read_file(&file)?)
                    .await?
            }
            Self::Import { deployment, file } => {
                setup("import", &deployment)?
                    .import_json(&read_file(&file)?)
                    .await?
            }
            Self::Resync { deployment } => setup("resync", &deployment)?.resync().await?,
            Self::PrepareIndexes { deployment } => {
                setup("prepare-indexes", &deployment)?
                    .prepare_indexes()
                    .await?
            }
            Self::InspectInfra { deployment } => {
                let report = open(&deployment)?.inspect_infra().await?;
                println!("{}", serde_json::json!(report));
                report.verify()?;
            }
            Self::Serve { deployment } => {
                let pg = std::sync::Arc::new(open(&deployment)?);
                pg.verify().await?;
                let router = pg.http_router::<()>().await?;
                let addr = env::var("COHESIVE_ADDR").unwrap_or_else(|_| "127.0.0.1:8080".into());
                let listener = tokio::net::TcpListener::bind(addr)
                    .await
                    .map_err(|e| e.to_string())?;
                println!(
                    "listening http://{}",
                    listener.local_addr().map_err(|e| e.to_string())?
                );
                axum::serve(listener, router)
                    .await
                    .map_err(|e| e.to_string())?;
            }
        }
        Ok(())
    }
}

/// Match names exactly, preserving case and punctuation. The coordinator takes
/// a PostgreSQL URL, as does each projection database. Gateways take ports.
#[cfg(feature = "databases")]
pub(super) fn connect(
    deployment: cohesive_host::PostgresDeployment,
) -> Result<cohesive_host::PostgresApplication, String> {
    const PREFIX: &str = "COHESIVE_RESOURCE_";
    let primary = deployment.coordinator_name().to_owned();
    let url =
        env::var(format!("{PREFIX}{primary}")).map_err(|_| format!("missing {PREFIX}{primary}"))?;
    let names: Vec<_> = env::vars_os()
        .filter_map(|(key, _)| {
            let key = key.to_str()?.strip_prefix(PREFIX)?;
            (key != primary).then(|| key.to_owned())
        })
        .collect();
    let (databases, names): (Vec<_>, Vec<_>) = names
        .into_iter()
        .partition(|name| deployment.projection_names().any(|n| n == name));
    let urls = databases
        .iter()
        .map(|name| {
            env::var(format!("{PREFIX}{name}")).map_err(|_| format!("missing {PREFIX}{name}"))
        })
        .collect::<Result<Vec<_>, _>>()?;
    let targets = databases
        .iter()
        .zip(&urls)
        .map(|(n, u)| (n.as_str(), u.as_str()))
        .collect::<Vec<_>>();
    let gateways = names
        .iter()
        .map(|name| {
            let port = env::var(format!("{PREFIX}{name}"))
                .ok()
                .and_then(|v| v.parse().ok())
                .ok_or_else(|| format!("invalid port for {name}"))?;
            Ok((name.as_str(), port))
        })
        .collect::<Result<Vec<_>, String>>()?;
    deployment.connect_databases((&primary, &url), &gateways, &targets)
}

pub(super) fn read_file(path: &str) -> Result<Vec<u8>, String> {
    fs::read(path).map_err(|e| format!("{path}: {e}"))
}

/// Query deployment and pins form a single optional argument pair.
/// The library-only drivers have no command-line dependency.
#[derive(clap::Args)]
pub(super) struct QueryFiles {
    #[cfg_attr(feature = "databases", arg(num_args = 2, action = clap::ArgAction::Set, value_names = ["DEPLOYMENT", "PINS"]))]
    #[cfg_attr(not(feature = "databases"), arg(skip))]
    pub(super) paths: Vec<String>,
}

pub(super) fn bind(runtime: Runtime, files: &[String]) -> Result<Runtime, String> {
    match files {
        [] => Ok(runtime),
        #[cfg(feature = "databases")]
        [deployment, pins] => {
            let pins = Runtime::decode_query_pins(&read_file(pins)?)?;
            let (driver, limits) = database(8)?;
            runtime.with_queries(&read_file(deployment)?, pins, driver, limits)
        }
        _ => Err("expected a deployment and pins with the databases feature".into()),
    }
}

#[cfg(feature = "databases")]
pub(super) fn query_limits() -> Result<cohesive_host::QueryLimits, String> {
    use cohesive_host::QueryLimits;
    use std::time::Duration;

    fn limit<T: std::str::FromStr>(name: &str, default: T) -> Result<T, String> {
        match env::var(name) {
            Ok(value) => value.parse().map_err(|_| format!("invalid {name}")),
            Err(env::VarError::NotPresent) => Ok(default),
            Err(_) => Err(format!("invalid {name}")),
        }
    }

    let defaults = QueryLimits::default();
    Ok(QueryLimits {
        max_rows: limit("COHESIVE_QUERY_MAX_ROWS", defaults.max_rows)?,
        max_bytes: limit("COHESIVE_QUERY_MAX_BYTES", defaults.max_bytes)?,
        timeout: Duration::from_millis(limit(
            "COHESIVE_QUERY_TIMEOUT_MS",
            defaults.timeout.as_millis() as u64,
        )?),
    })
}

// Credentials and the domain-to-database registration belong to the host,
// independently of the model, deployment file and incoming JSON lines.
#[cfg(feature = "databases")]
pub(super) fn database(
    capacity: u32,
) -> Result<(cohesive_host::SqlxDriver, cohesive_host::QueryLimits), String> {
    use cohesive_host::SqlxDriver;
    use std::path::Path;
    let limits = query_limits()?;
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
