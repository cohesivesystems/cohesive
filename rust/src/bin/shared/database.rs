//! Native command-line deployment settings shared by run, stdio and dev.
//! Read configuration only when a caller explicitly provides deployment files.
use cohesive_host::Runtime;
#[cfg(feature = "databases")]
use std::env;
use std::fs;

/// Both the SDK and the standalone binary interpret the same verified deployment.
/// Seed provisions fresh storage. Resync may add a publication to its exact source installation.
pub(super) async fn deployment(args: &[String]) -> Result<bool, String> {
    let Some(cmd) = args.first().map(String::as_str) else {
        return Ok(false);
    };
    if !matches!(
        cmd,
        "seed"
            | "import"
            | "watermark"
            | "resync"
            | "recommend-indexes"
            | "prepare-indexes"
            | "inspect-infra"
            | "serve"
    ) {
        return Ok(false);
    }
    #[cfg(not(feature = "databases"))]
    return Err(format!("{cmd} requires the databases feature"));
    #[cfg(feature = "databases")]
    {
        if let [_, path, subscriber, ms] = args
            && cmd == "watermark"
        {
            let watermark = ms
                .parse::<i64>()
                .map_err(|_| "expected watermark in milliseconds")?;
            let pg = connect(cohesive_host::PostgresDeployment::load(&read_file(path)?)?)?;
            let evicted = pg.advance_watermark(subscriber, watermark).await?;
            println!(
                "{}",
                serde_json::json!({"subscriber":subscriber,"watermarkMs":watermark,"evicted":evicted})
            );
            return Ok(true);
        }
        if cmd == "watermark" {
            return Err("usage: watermark DEPLOYMENT SUBSCRIBER MILLISECONDS".into());
        }
        let advice = cmd == "recommend-indexes";
        let writes = matches!(cmd, "seed" | "import");
        let (path, document) = match args {
            [_, path, file] if advice => (path, Some(file)),
            [_, path, file] if writes => {
                if env::var("COHESIVE_SETUP").as_deref() != Ok("1") {
                    return Err(format!("{cmd} requires COHESIVE_SETUP=1"));
                }
                (path, Some(file))
            }
            [_, path] if !writes => (path, None),
            _ => {
                return Err(
                    "usage: seed DEPLOYMENT FILE | import DEPLOYMENT FILE | recommend-indexes DEPLOYMENT [OBSERVATIONS] | resync DEPLOYMENT | prepare-indexes DEPLOYMENT | inspect-infra DEPLOYMENT | serve DEPLOYMENT"
                        .into(),
                );
            }
        };
        let deployment = cohesive_host::PostgresDeployment::load(&read_file(path)?)?;
        if advice {
            let observations = document.map(|path| read_file(path)).transpose()?;
            let report = deployment.recommend_indexes(observations.as_deref())?;
            println!("{}", serde_json::json!(report));
            return Ok(true);
        }
        let pg = std::sync::Arc::new(connect(deployment)?);
        if let Some(file) = document {
            let data = read_file(file)?;
            if cmd == "seed" {
                pg.initialize_json(&data).await?;
            } else {
                pg.import_json(&data).await?;
            }
        } else if cmd == "resync" {
            if env::var("COHESIVE_SETUP").as_deref() != Ok("1") {
                return Err("resync requires COHESIVE_SETUP=1".into());
            }
            pg.resync().await?;
        } else if cmd == "prepare-indexes" {
            if env::var("COHESIVE_SETUP").as_deref() != Ok("1") {
                return Err("prepare-indexes requires COHESIVE_SETUP=1".into());
            }
            pg.prepare_indexes().await?;
        } else if cmd == "inspect-infra" {
            let report = pg.inspect_infra().await?;
            println!("{}", serde_json::json!(report));
            report.verify()?;
        } else {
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
        Ok(true)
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
