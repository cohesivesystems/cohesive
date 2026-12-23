//! Standalone host and one-activation journal driver.
//! Admit the packaged artifact before opening the listener. A fresh process
//! starts from the artifact's seeds or replays a revision-pinned local journal.
#[path = "shared/database.rs"]
mod database;
#[cfg(feature = "databases")]
#[path = "shared/protocol.rs"]
mod protocol;
use cohesive_host::{QueryPlan, Runtime};
use database::read_file;
use std::io::BufRead;
use std::{env, time::Instant};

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
    args: &[String],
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
    let value = match args {
        [op] if op == "streams" => worker.streams(),
        [op] if op == "retain" => worker.retain(&retained()?, &delivery()?).await?,
        [op, epoch] if op == "append" => worker.append(&retained()?, epoch, &delivery()?).await?,
        [op] if op == "provision" => {
            worker
                .provision(&sources()?, &resource(publication)?)
                .await?
        }
        [op] if op == "poll" => worker.poll(&sources()?, &resource(publication)?).await?,
        [op] if op == "status" => worker.status(&resource(publication)?).await?,
        _ => {
            return Err(
                "expected subscription FILE streams|retain|append EPOCH|provision|poll|status"
                    .into(),
            );
        }
    };
    println!("{value}");
    Ok(())
}

#[tokio::main]
async fn main() -> Result<(), String> {
    let start = Instant::now();
    let args: Vec<_> = env::args().skip(1).collect();
    #[cfg(feature = "databases")]
    match args.as_slice() {
        [cmd, path, rest @ ..] if cmd == "participant" => {
            let participant = cohesive_host::ProtocolParticipant::load(&read_file(path)?)?;
            println!("{}", protocol::participant(participant, rest).await?);
            return Ok(());
        }
        [cmd, path, id] if cmd == "receive" => {
            let pg =
                database::connect(cohesive_host::PostgresDeployment::load(&read_file(path)?)?)?;
            let input = read_delivery(cohesive_host::ProtocolRuntime::REPLY_LIMIT)?;
            println!("{}", pg.confirm_participant(id, &input).await?);
            return Ok(());
        }
        #[cfg(unix)]
        [cmd, path] if cmd == "install-effects" => {
            let pg =
                database::connect(cohesive_host::PostgresDeployment::load(&read_file(path)?)?)?;
            pg.install_effects(&read_delivery(
                cohesive_host::ProtocolRuntime::REQUEST_LIMIT,
            )?)
            .await?;
            return Ok(());
        }
        [cmd, path] if cmd == "dispatch-pending" => {
            let pg =
                database::connect(cohesive_host::PostgresDeployment::load(&read_file(path)?)?)?;
            pg.verify().await?;
            println!("{}", pg.dispatch_pending().await?);
            return Ok(());
        }
        _ => {}
    }
    #[cfg(feature = "databases")]
    if let [cmd, path, rest @ ..] = args.as_slice()
        && cmd == "protocol"
    {
        let runtime = cohesive_host::ProtocolRuntime::load(&read_file(path)?)?;
        let Some(value) = protocol::run(runtime, rest).await? else {
            return Ok(());
        };
        println!("{value}");
        return Ok(());
    }
    if let [cmd, path, rest @ ..] = args.as_slice()
        && cmd == "computation"
    {
        let plan = cohesive_host::ComputationPlan::load(&read_file(path)?)?;
        let value = match rest {
            [op] if op == "explain" => plan.explain(),
            [op] if op == "timeline" => plan.timeline(&delivery()?)?,
            [op] if op == "step" => plan.step(&delivery()?)?,
            [op] if op == "eval" => plan
                .evaluate(&delivery()?)?
                .unwrap_or(serde_json::Value::Null),
            _ => return Err("expected computation FILE explain|eval|step|timeline".into()),
        };
        println!("{value}");
        return Ok(());
    }
    #[cfg(feature = "databases")]
    if let [cmd, path, rest @ ..] = args.as_slice()
        && cmd == "subscription"
    {
        return subscription(
            cohesive_host::SubscriptionWorker::load(&read_file(path)?)?,
            rest,
        )
        .await;
    }
    if let [cmd, path, rest @ ..] = args.as_slice()
        && cmd == "migration"
    {
        let plan = cohesive_host::MigrationPlan::load(&read_file(path)?)?;
        match rest {
            [op] if op == "explain" => println!("{}", plan.explain()),
            [op] if op == "preview" => println!("{}", plan.preview(&delivery()?)?),
            [op] if op == "replay" => println!("{}", plan.replay(&delivery()?)?),
            #[cfg(not(feature = "mongodb"))]
            _ => return Err("live migrations require the mongodb feature".into()),
            #[cfg(feature = "mongodb")]
            _ => {
                let resource = |name: &str| {
                    env::var(format!("COHESIVE_RESOURCE_{name}"))
                        .map_err(|_| format!("missing migration resource {name}"))
                };
                let (from, to) = plan.resources();
                let (pg, mongo) = (resource(from)?, resource(to)?);
                let result = match rest {
                    [op] if op == "start" => plan.transfer(&pg, &mongo, None, Some(1)).await?,
                    [op, id] if op == "resume" => {
                        plan.transfer(&pg, &mongo, Some(id), None).await?
                    }
                    [op, id] if op == "verify" => plan.verify(&pg, &mongo, id).await?,
                    _ => {
                        return Err(
                            "expected migration FILE explain|preview|replay|start|resume ID|verify ID"
                                .into(),
                        );
                    }
                };
                println!("{result}");
            }
        }
        return Ok(());
    }
    if let [cmd, path, rest @ ..] = args.as_slice()
        && cmd == "mapping-backfill"
    {
        let plan = cohesive_host::BackfillPlan::load(&read_file(path)?)?;
        if rest == ["replay"] {
            println!("{}", plan.replay(&delivery()?)?);
            return Ok(());
        }
        if rest == ["impact"] {
            println!("{}", plan.explain_change(&delivery()?)?);
            return Ok(());
        }
        if rest == ["affected"] {
            println!("{}", serde_json::json!(plan.affected(&delivery()?)?));
            return Ok(());
        }
        if rest == ["explain"] {
            println!("{}", plan.explain());
            return Ok(());
        }
        #[cfg(not(feature = "databases"))]
        return Err("mapping-backfill requires the databases feature".into());
        #[cfg(feature = "databases")]
        {
            let url = env::var(format!("COHESIVE_RESOURCE_{}", plan.domain()))
                .map_err(|_| "missing PostgreSQL resource")?;
            match rest {
                [op] if op == "init" => plan.initialize(&url).await?,
                [op, name] if op == "status" => println!("{}", plan.status(&url, name).await?),
                [op, name, size] if op == "build" || op == "apply" => {
                    let resources = plan
                        .lookup_domains()
                        .map(|domain| {
                            let url = env::var(format!("COHESIVE_RESOURCE_{domain}"))
                                .map_err(|_| format!("missing lookup resource {domain}"))?;
                            Ok::<_, String>((domain.to_owned(), url))
                        })
                        .collect::<Result<_, _>>()?;
                    let size = size.parse().map_err(|_| "expected integer page size")?;
                    if op == "apply" {
                        plan.apply_change(&resources, &url, name, size, &delivery()?).await?
                    } else {
                        plan.rebuild(&resources, &url, name, size).await?
                    }
                }
                [op, name, key] if op == "get" => println!(
                    "{}",
                    plan.get(&url, name, key)
                        .await?
                        .unwrap_or(serde_json::Value::Null)
                ),
                _ => return Err("expected init, status NAME, build NAME SIZE, apply NAME SIZE, impact, affected, get NAME KEY or explain".into()),
            }
            return Ok(());
        }
    }
    if let [cmd, path] = args.as_slice()
        && matches!(cmd.as_str(), "mapping-update" | "mapping-update-explain")
    {
        let plan = cohesive_host::UpdatePlan::load(&read_file(path)?)?;
        if cmd == "mapping-update-explain" {
            println!("{}", plan.explain());
            return Ok(());
        }
        #[cfg(not(feature = "databases"))]
        return Err("mapping-update requires the databases feature".into());
        #[cfg(feature = "databases")]
        {
            let file = env::var_os(format!("COHESIVE_RESOURCE_{}", plan.domain()))
                .ok_or("missing SQLite update resource")?;
            let mut writer = plan.open(std::path::Path::new(&file)).await?;
            for line in std::io::stdin().lock().lines() {
                println!(
                    "{}",
                    writer
                        .execute(line.map_err(|e| e.to_string())?.as_bytes())
                        .await?
                );
            }
            return Ok(());
        }
    }
    if let [cmd, path] = args.as_slice()
        && matches!(
            cmd.as_str(),
            "mapping" | "mapping-explain" | "mapping-live" | "mapping-serve"
        )
    {
        let plan = cohesive_host::RootedPlan::load(&read_file(path)?)?;
        if cmd == "mapping-explain" {
            println!("{}", plan.explain());
            return Ok(());
        }
        if matches!(cmd.as_str(), "mapping-live" | "mapping-serve") {
            #[cfg(not(feature = "databases"))]
            return Err(format!("{cmd} requires the databases feature"));
            #[cfg(feature = "databases")]
            {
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
                    return Err(format!("{cmd} requires a SQLite placement"));
                }
                if cmd == "mapping-serve" {
                    return plan.serve_pages(drivers, limits).await;
                }
                for line in std::io::stdin().lock().lines() {
                    let line = line.map_err(|e| e.to_string())?;
                    println!(
                        "{}",
                        plan.execute_live(&drivers, limits, line.as_bytes()).await?
                    );
                }
                return Ok(());
            }
        }
        for line in std::io::stdin().lock().lines() {
            let line = line.map_err(|e| e.to_string())?;
            println!("{}", plan.execute(line.as_bytes())?);
        }
        return Ok(());
    }
    if database::deployment(&args).await? {
        return Ok(());
    }
    if let [cmd, path, rest @ ..] = args.as_slice()
        && (cmd == "explain" && rest.len() <= 1
            || matches!(cmd.as_str(), "simulate" | "live") && rest.len() == 3)
    {
        let query = QueryPlan::load(&read_file(path)?)?;
        let configuration = rest.first().map(|p| read_file(p)).transpose()?;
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
        let plan = QueryPlan::load(&read_file(path)?)?;
        for line in std::io::stdin().lock().lines() {
            let line = line.map_err(|e| e.to_string())?;
            println!("{}", plan.execute(partition, line.as_bytes())?);
        }
        return Ok(());
    }
    #[cfg(all(unix, feature = "databases"))]
    if let [cmd, path, repo, instance, files @ ..] = args.as_slice()
        && cmd == "resume-pg"
        && files.len() == 2
    {
        let runtime = database::bind(Runtime::load(&read_file(path)?)?, files)?;
        let url = env::var("COHESIVE_JOURNAL_URL").map_err(|_| "missing COHESIVE_JOURNAL_URL")?;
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
                    .resume_postgres(&pool, repo, instance, &input)
                    .await?
            );
        }
        return Ok(());
    }
    #[cfg(unix)]
    if let [cmd, path, dir, instance, files @ ..] = args.as_slice()
        && cmd == "resume"
        && files.len() == 2
    {
        let runtime = database::bind(Runtime::load(&read_file(path)?)?, files)?;
        let input = delivery()?;
        println!(
            "{}",
            runtime
                .resume(std::path::Path::new(dir), instance, &input)
                .await?
        );
        return Ok(());
    }
    #[cfg(unix)]
    if let [cmd, path, dir, instance] = args.as_slice()
        && cmd == "resume"
    {
        let schedule = cohesive_host::Schedule::load(&read_file(path)?)?;
        let input = std::io::read_to_string(std::io::stdin()).map_err(|e| e.to_string())?;
        println!(
            "{}",
            schedule.resume(std::path::Path::new(dir), instance, input.as_bytes())?
        );
        return Ok(());
    }
    if let [cmd, path, deployment] = args.as_slice()
        && cmd == "explain-queries"
    {
        let runtime = Runtime::load(&read_file(path)?)?;
        println!("{}", runtime.explain_queries(&read_file(deployment)?)?);
        return Ok(());
    }
    let [command, path, rest @ ..] = args.as_slice() else {
        return Err("usage: cohesive-runtime run|stdio FILE [DEPLOYMENT PINS], explain-queries FILE DEPLOYMENT, query FILE PARTITION, explain FILE [DEPLOYMENT], simulate|live FILE DEPLOYMENT PIN PARTITION resume FILE DIR INSTANCE [DEPLOYMENT PINS] or resume-pg FILE REPO INSTANCE DEPLOYMENT PINS".into());
    };
    if command != "run" && command != "stdio" {
        return Err(format!("unknown command '{command}'"));
    }
    let bytes = read_file(path)?;
    eprintln!("file_read={:?}", start.elapsed());
    let runtime = Runtime::load(&bytes)?;
    let runtime = database::bind(runtime, rest)?;
    if command == "stdio" {
        runtime.stdio().await
    } else {
        runtime.serve(start).await
    }
}

#[cfg(feature = "databases")]
async fn live(
    plan: &cohesive_host::PhysicalPlan<'_>,
    pin: &str,
    partition: &str,
) -> Result<(), String> {
    let (driver, limits) = database::database(1)?;
    let reader = plan.live(pin, &driver, limits)?;
    for line in std::io::stdin().lock().lines() {
        let line = line.map_err(|e| e.to_string())?;
        println!("{}", reader.execute(partition, line.as_bytes()).await?);
    }
    driver.close().await;
    Ok(())
}
