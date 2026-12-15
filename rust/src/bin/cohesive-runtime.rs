//! Standalone host and one-activation journal driver.
//! Admit the packaged artifact before opening the listener. A fresh process
//! starts from the artifact's seeds or replays a revision-pinned local journal.
use cohesive_host::Runtime;
use std::{env, fs, time::Instant};

#[tokio::main]
async fn main() -> Result<(), String> {
    let start = Instant::now();
    let args: Vec<_> = env::args().skip(1).collect();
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
        return Err("usage: cohesive-runtime run|stdio FILE or resume FILE DIR INSTANCE".into());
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
