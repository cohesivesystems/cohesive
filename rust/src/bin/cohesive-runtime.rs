//! Standalone host and one-activation journal driver.
//! Admit the packaged artifact before opening the listener. A fresh process
//! starts from the artifact's seeds or replays a revision-pinned local journal.
use cohesive_host::{QueryPlan, Runtime};
use std::io::BufRead;
use std::{env, fs, time::Instant};

#[tokio::main]
async fn main() -> Result<(), String> {
    let start = Instant::now();
    let args: Vec<_> = env::args().skip(1).collect();
    if let [cmd, path, rest @ ..] = args.as_slice()
        && (cmd == "explain" && rest.len() <= 1
            || matches!(cmd.as_str(), "simulate" | "live") && rest.len() == 3)
    {
        let read = |file: &String| fs::read(file).map_err(|e| format!("{file}: {e}"));
        let query = QueryPlan::load(&read(path)?)?;
        let configuration = rest.first().map(read).transpose()?;
        let plan = query.place(configuration.as_deref())?;
        if cmd == "explain" {
            println!("{}", plan.explain());
            if !plan.available() {
                return Err("query placement unavailable".into());
            }
        } else if cmd == "live" {
            #[cfg(feature = "databases")]
            return live(&plan, &rest[1], &rest[2]).await;
            #[cfg(not(feature = "databases"))]
            return Err("live execution requires the databases Cargo feature".into());
        } else {
            let simulate = plan.simulator(&rest[1])?;
            for line in std::io::stdin().lock().lines() {
                let line = line.map_err(|e| e.to_string())?;
                println!("{}", simulate(&rest[2], line.as_bytes())?);
            }
        }
        return Ok(());
    }
    if let [cmd, path, partition] = args.as_slice()
        && cmd == "query"
    {
        let plan = QueryPlan::load(&fs::read(path).map_err(|e| e.to_string())?)?;
        for line in std::io::stdin().lock().lines() {
            let line = line.map_err(|e| e.to_string())?;
            println!("{}", plan.execute(partition, line.as_bytes())?);
        }
        return Ok(());
    }
    #[cfg(unix)]
    if let [cmd, path, dir, instance] = args.as_slice()
        && cmd == "resume"
    {
        let schedule = cohesive_host::Schedule::load(&fs::read(path).map_err(|e| e.to_string())?)?;
        let input = std::io::read_to_string(std::io::stdin()).map_err(|e| e.to_string())?;
        println!(
            "{}",
            schedule.resume(std::path::Path::new(dir), instance, input.as_bytes())?
        );
        return Ok(());
    }
    let [command, path] = args.as_slice() else {
        return Err("usage: cohesive-runtime run|stdio FILE, query FILE PARTITION, explain FILE [DEPLOYMENT], simulate|live FILE DEPLOYMENT PIN PARTITION or resume FILE DIR INSTANCE".into());
    };
    if command != "run" && command != "stdio" {
        return Err(format!("unknown command '{command}'"));
    }
    let bytes = fs::read(path).map_err(|e| format!("{path}: {e}"))?;
    eprintln!("file_read={:?}", start.elapsed());
    let runtime = Runtime::load(&bytes)?;
    if command == "stdio" {
        runtime.stdio()
    } else {
        runtime.serve(start).await
    }
}

// Credentials and the domain-to-database registration belong to the host,
// independently of the model, deployment file and incoming JSON lines.
#[cfg(feature = "databases")]
async fn live(
    plan: &cohesive_host::PhysicalPlan<'_>,
    pin: &str,
    partition: &str,
) -> Result<(), String> {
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
        (Some(path), None) => SqlxDriver::sqlite(&domain, Path::new(&path), 1)?,
        (None, Some(url)) => {
            SqlxDriver::postgres(&domain, url.to_str().ok_or("invalid PostgreSQL URL")?, 1)?
        }
        _ => return Err("set exactly one of COHESIVE_SQLITE_PATH or COHESIVE_POSTGRES_URL".into()),
    };
    let reader = plan.live(pin, &driver, limits)?;
    for line in std::io::stdin().lock().lines() {
        let line = line.map_err(|e| e.to_string())?;
        println!("{}", reader.execute(partition, line.as_bytes()).await?);
    }
    driver.close().await;
    Ok(())
}
