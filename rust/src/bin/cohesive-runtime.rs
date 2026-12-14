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
        && (cmd == "explain" && rest.len() <= 1 || cmd == "simulate" && rest.len() == 3)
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
        return Err("usage: cohesive-runtime run|stdio FILE, query FILE PARTITION, explain FILE [DEPLOYMENT], simulate FILE DEPLOYMENT PIN PARTITION or resume FILE DIR INSTANCE".into());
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
