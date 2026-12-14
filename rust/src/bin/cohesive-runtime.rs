//! Standalone service entry point for `cohesive-runtime run FILE`.
//! Admit the packaged artifact before opening the listener. A fresh process
//! starts from the artifact's seeds and never watches or recompiles Lean source.
use cohesive_host::Runtime;
use std::{env, fs, time::Instant};

#[tokio::main]
async fn main() -> Result<(), String> {
    let start = Instant::now();
    let args: Vec<_> = env::args().skip(1).collect();
    let [command, path] = args.as_slice() else {
        return Err("usage: cohesive-runtime run|stdio FILE".into());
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
