//! Standalone host and one-activation journal driver.
//! Admit the packaged artifact before opening the listener. A fresh process
//! starts from the artifact's seeds or replays a revision-pinned local journal.
#[path = "runtime/args.rs"]
mod args;
#[path = "shared/database.rs"]
mod database;
#[cfg(feature = "databases")]
#[path = "runtime/protocol.rs"]
mod protocol;
#[cfg(feature = "databases")]
use args::Subscription;
use args::{Backfill, Cli, Computation, Migration};
use cohesive_host::{QueryPlan, Runtime};
use database::read_file;
#[cfg(feature = "databases")]
use std::env;
use std::io::BufRead;
use std::time::Instant;

fn read_delivery(limit: usize) -> Result<Vec<u8>, String> {
    use std::io::Read;
    let mut input = Vec::new();
    std::io::stdin()
        .take(limit as u64 + 1)
        .read_to_end(&mut input)
        .map_err(|e| e.to_string())?;
    if input.len() > limit {
        return Err("oversize delivery".into());
    }
    Ok(input)
}

fn delivery() -> Result<Vec<u8>, String> {
    read_delivery(2 * 1024 * 1024)
}

#[cfg(feature = "databases")]
async fn subscription(
    worker: cohesive_host::SubscriptionWorker,
    action: Subscription,
) -> Result<(), String> {
    let resource = |name: &str| {
        env::var(format!("COHESIVE_RESOURCE_{name}"))
            .map_err(|_| format!("missing subscription resource {name}"))
    };
    let (names, publication) = worker.resources();
    let retained = || {
        resource(
            worker
                .retained_source()
                .ok_or("independent feeds own capture")?,
        )
    };
    let sources = || {
        names
            .iter()
            .map(|name| Ok(((*name).to_owned(), resource(name)?)))
            .collect::<Result<std::collections::BTreeMap<_, _>, String>>()
    };
    let value = match &action {
        Subscription::Streams => worker.streams(),
        Subscription::Retain => worker.retain(&retained()?, &delivery()?).await?,
        Subscription::Append { epoch } => worker.append(&retained()?, epoch, &delivery()?).await?,
        Subscription::Provision => {
            worker
                .provision(&sources()?, &resource(publication)?)
                .await?
        }
        Subscription::Poll => worker.poll(&sources()?, &resource(publication)?).await?,
        Subscription::Status => worker.status(&resource(publication)?).await?,
    };
    println!("{value}");
    Ok(())
}

// These adapter commands consume one complete UTF-8 line per operation.
// Reuse the input allocation and flush each response before reading again.
async fn json_lines<T: std::fmt::Display>(
    mut execute: impl AsyncFnMut(&[u8]) -> Result<T, String>,
) -> Result<(), String> {
    use std::io::Write;
    let mut input = std::io::stdin().lock();
    let mut output = std::io::BufWriter::new(std::io::stdout().lock());
    let mut line = String::new();
    loop {
        line.clear();
        if input.read_line(&mut line).map_err(|e| e.to_string())? == 0 {
            return Ok(());
        }
        if line.ends_with('\n') {
            line.pop();
            if line.ends_with('\r') {
                line.pop();
            }
        }
        let result = execute(line.as_bytes()).await?;
        writeln!(output, "{result}")
            .and_then(|_| output.flush())
            .map_err(|e| e.to_string())?;
    }
}

fn main() -> Result<(), String> {
    use clap::Parser;
    let start = Instant::now();
    drive(Cli::parse(), start)
}

#[tokio::main]
async fn drive(command: Cli, start: Instant) -> Result<(), String> {
    match command {
        Cli::Run(app) => load(app, start)?.serve(start).await?,
        Cli::Stdio(app) => load(app, start)?.stdio().await?,
        #[cfg(feature = "databases")]
        Cli::LookupSchema { file } => {
            let deployment = cohesive_host::PostgresDeployment::load(&read_file(&file)?)?;
            print!("{}", deployment.lookup_schema_sql());
        }
        Cli::ExplainQueries { file, deployment } => {
            let runtime = Runtime::load(&read_file(&file)?)?;
            println!("{}", runtime.explain_queries(&read_file(&deployment)?)?);
        }
        Cli::Query { file, partition } => {
            let plan = QueryPlan::load(&read_file(&file)?)?;
            json_lines(async |line| plan.execute(&partition, line)).await?;
        }
        Cli::Explain { file, deployment } => {
            let query = QueryPlan::load(&read_file(&file)?)?;
            let config = deployment.as_deref().map(read_file).transpose()?;
            let plan = query.place(config.as_deref())?;
            println!("{}", plan.explain());
            if !plan.available() {
                return Err("query placement unavailable".into());
            }
        }
        Cli::Simulate(p) => {
            let query = QueryPlan::load(&read_file(&p.file)?)?;
            let plan = query.place(Some(&read_file(&p.deployment)?))?;
            let simulate = plan.simulator(&p.pin)?;
            json_lines(async |line| simulate(&p.partition, line)).await?;
        }
        #[cfg(feature = "databases")]
        Cli::Live(p) => {
            let query = QueryPlan::load(&read_file(&p.file)?)?;
            let plan = query.place(Some(&read_file(&p.deployment)?))?;
            live(&plan, &p.pin, &p.partition).await?;
        }
        #[cfg(unix)]
        Cli::Resume {
            file,
            dir,
            instance,
            files,
        } => {
            let bytes = read_file(&file)?;
            let value = if files.paths.is_empty() {
                let schedule = cohesive_host::Schedule::load(&bytes)?;
                let input = std::io::read_to_string(std::io::stdin()).map_err(|e| e.to_string())?;
                schedule.resume(&dir, &instance, input.as_bytes())?
            } else {
                let runtime = database::bind(Runtime::load(&bytes)?, &files.paths)?;
                runtime.resume(&dir, &instance, &delivery()?).await?
            };
            println!("{value}");
        }
        #[cfg(all(unix, feature = "databases"))]
        Cli::ResumePg {
            file,
            repo,
            instance,
            deployment,
            pins,
        } => {
            let runtime = database::bind(Runtime::load(&read_file(&file)?)?, &[deployment, pins])?;
            let url =
                env::var("COHESIVE_JOURNAL_URL").map_err(|_| "missing COHESIVE_JOURNAL_URL")?;
            let pool = sqlx::PgPool::connect(&url)
                .await
                .map_err(|e| e.to_string())?;
            let input = delivery()?;
            if input.trim_ascii() == br#""install""# {
                Runtime::install_keyed(&pool).await?;
                println!("null");
            } else {
                println!(
                    "{}",
                    runtime
                        .resume_postgres(&pool, &repo, &instance, &input)
                        .await?
                );
            }
        }
        Cli::Computation { file, action } => {
            let plan = cohesive_host::ComputationPlan::load(&read_file(&file)?)?;
            let value = match action {
                Computation::Explain => plan.explain(),
                Computation::Timeline => plan.timeline(&delivery()?)?,
                Computation::Step => plan.step(&delivery()?)?,
                Computation::Eval => plan
                    .evaluate(&delivery()?)?
                    .unwrap_or(serde_json::Value::Null),
            };
            println!("{value}");
        }
        Cli::Migration { file, action } => migration(&file, action).await?,
        Cli::MappingBackfill { file, action } => backfill(&file, action).await?,
        Cli::Mapping { file } => {
            let plan = cohesive_host::RootedPlan::load(&read_file(&file)?)?;
            json_lines(async |line| plan.execute(line)).await?;
        }
        Cli::MappingExplain { file } => println!(
            "{}",
            cohesive_host::RootedPlan::load(&read_file(&file)?)?.explain()
        ),
        Cli::MappingUpdateExplain { file } => println!(
            "{}",
            cohesive_host::UpdatePlan::load(&read_file(&file)?)?.explain()
        ),
        #[cfg(feature = "databases")]
        Cli::MappingLive { ref file } | Cli::MappingServe { ref file } => {
            let plan = cohesive_host::RootedPlan::load(&read_file(file)?)?;
            let limits = database::query_limits()?;
            let drivers = plan
                .domains()
                .map(|name| {
                    let file = env::var_os(format!("COHESIVE_RESOURCE_{name}"))
                        .ok_or_else(|| format!("missing SQLite resource {name}"))?;
                    cohesive_host::SqlxDriver::sqlite(name, std::path::Path::new(&file), 1)
                })
                .collect::<Result<Vec<_>, String>>()?;
            if drivers.is_empty() {
                return Err("mapping requires a SQLite placement".into());
            }
            if matches!(command, Cli::MappingServe { .. }) {
                return plan.serve_pages(drivers, limits).await;
            }
            json_lines(async |line| plan.execute_live(&drivers, limits, line).await).await?;
        }
        #[cfg(feature = "databases")]
        Cli::MappingUpdate { file } => {
            let plan = cohesive_host::UpdatePlan::load(&read_file(&file)?)?;
            let db = env::var_os(format!("COHESIVE_RESOURCE_{}", plan.domain()))
                .ok_or("missing SQLite update resource")?;
            let mut writer = plan.open(std::path::Path::new(&db)).await?;
            json_lines(async |line| writer.execute(line).await).await?;
        }
        #[cfg(feature = "databases")]
        Cli::Participant { file, action } => {
            let participant = cohesive_host::ProtocolParticipant::load(&read_file(&file)?)?;
            println!("{}", protocol::participant(participant, action).await?);
        }
        #[cfg(feature = "databases")]
        Cli::Protocol { file, action } => {
            let runtime = cohesive_host::ProtocolRuntime::load(&read_file(&file)?)?;
            if let Some(value) = protocol::run(runtime, action).await? {
                println!("{value}");
            }
        }
        #[cfg(feature = "databases")]
        Cli::Receive { file, id } => {
            let pg = database::open(&file)?;
            let input = read_delivery(cohesive_host::ProtocolRuntime::REPLY_LIMIT)?;
            println!("{}", pg.confirm_participant(&id, &input).await?);
        }
        #[cfg(all(unix, feature = "databases"))]
        Cli::InstallEffects { file } => {
            database::open(&file)?
                .install_effects(&read_delivery(
                    cohesive_host::ProtocolRuntime::REQUEST_LIMIT,
                )?)
                .await?;
        }
        #[cfg(feature = "databases")]
        Cli::DispatchPending { file } => {
            let pg = database::open(&file)?;
            pg.verify().await?;
            println!("{}", pg.dispatch_pending().await?);
        }
        #[cfg(feature = "databases")]
        Cli::Subscription { file, action } => {
            subscription(
                cohesive_host::SubscriptionWorker::load(&read_file(&file)?)?,
                action,
            )
            .await?
        }
        #[cfg(feature = "databases")]
        Cli::Database(op) => op.execute().await?,
    }
    Ok(())
}

fn load(app: args::Application, start: Instant) -> Result<Runtime, String> {
    let bytes = read_file(&app.file)?;
    eprintln!("file_read={:?}", start.elapsed());
    database::bind(Runtime::load(&bytes)?, &app.files.paths)
}

async fn migration(file: &str, action: Migration) -> Result<(), String> {
    let plan = cohesive_host::MigrationPlan::load(&read_file(file)?)?;
    #[cfg(feature = "mongodb")]
    let resources = || {
        let resource = |name: &str| {
            env::var(format!("COHESIVE_RESOURCE_{name}"))
                .map_err(|_| format!("missing migration resource {name}"))
        };
        let (from, to) = plan.resources();
        Ok::<_, String>((resource(from)?, resource(to)?))
    };
    match action {
        Migration::Explain => println!("{}", plan.explain()),
        Migration::Preview => println!("{}", plan.preview(&delivery()?)?),
        Migration::Replay => println!("{}", plan.replay(&delivery()?)?),
        #[cfg(feature = "mongodb")]
        Migration::Start => {
            let (pg, mongo) = resources()?;
            println!("{}", plan.transfer(&pg, &mongo, None, Some(1)).await?);
        }
        #[cfg(feature = "mongodb")]
        Migration::Resume { id } => {
            let (pg, mongo) = resources()?;
            println!("{}", plan.transfer(&pg, &mongo, Some(&id), None).await?);
        }
        #[cfg(feature = "mongodb")]
        Migration::Verify { id } => {
            let (pg, mongo) = resources()?;
            println!("{}", plan.verify(&pg, &mongo, &id).await?);
        }
    }
    Ok(())
}

async fn backfill(file: &str, action: Backfill) -> Result<(), String> {
    let plan = cohesive_host::BackfillPlan::load(&read_file(file)?)?;
    #[cfg(feature = "databases")]
    let url = || {
        env::var(format!("COHESIVE_RESOURCE_{}", plan.domain()))
            .map_err(|_| "missing PostgreSQL resource")
    };
    match &action {
        Backfill::Replay => println!("{}", plan.replay(&delivery()?)?),
        Backfill::Impact => println!("{}", plan.explain_change(&delivery()?)?),
        Backfill::Affected => println!("{}", serde_json::json!(plan.affected(&delivery()?)?)),
        Backfill::Explain => println!("{}", plan.explain()),
        #[cfg(feature = "databases")]
        Backfill::Init => plan.initialize(&url()?).await?,
        #[cfg(feature = "databases")]
        Backfill::Status { name } => println!("{}", plan.status(&url()?, name).await?),
        #[cfg(feature = "databases")]
        Backfill::Build { name, size } | Backfill::Apply { name, size } => {
            let url = url()?;
            let resources = plan
                .lookup_domains()
                .map(|domain| {
                    let url = env::var(format!("COHESIVE_RESOURCE_{domain}"))
                        .map_err(|_| format!("missing lookup resource {domain}"))?;
                    Ok::<_, String>((domain.to_owned(), url))
                })
                .collect::<Result<_, _>>()?;
            if matches!(action, Backfill::Apply { .. }) {
                plan.apply_change(&resources, &url, name, *size, &delivery()?)
                    .await?
            } else {
                plan.rebuild(&resources, &url, name, *size).await?
            }
        }
        #[cfg(feature = "databases")]
        Backfill::Get { name, key } => println!(
            "{}",
            plan.get(&url()?, name, key)
                .await?
                .unwrap_or(serde_json::Value::Null)
        ),
    }
    Ok(())
}
#[cfg(feature = "databases")]
async fn live(
    plan: &cohesive_host::PhysicalPlan<'_>,
    pin: &str,
    partition: &str,
) -> Result<(), String> {
    let (driver, limits) = database::database(1)?;
    let reader = plan.live(pin, &driver, limits)?;
    let result = json_lines(async |line| reader.execute(partition, line).await).await;
    driver.close().await;
    result
}
