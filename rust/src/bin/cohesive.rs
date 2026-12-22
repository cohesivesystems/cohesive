//! Compiler driver only. The standalone host links no Lean tooling.
#[path = "shared/database.rs"]
mod database;
use cohesive_host::{APPLICATION_PROFILE, Application, Runtime, package, package_application};
use std::{
    env, fs,
    path::Path,
    process::Command,
    time::{Duration, Instant},
};

fn run(command: &mut Command) -> Result<String, String> {
    let output = command.output().map_err(|e| format!("{command:?}: {e}"))?;
    let stdout = String::from_utf8(output.stdout).map_err(|e| e.to_string())?;
    let stderr = String::from_utf8_lossy(&output.stderr);
    if !output.status.success() {
        return Err(format!("{stdout}{stderr}"));
    }
    eprint!("{stderr}");
    Ok(stdout)
}

/// Entry module and the Lean search path resolved once at startup. A change
/// to imported modules requires restarting the watcher to rebuild dependencies.
struct Compiler {
    entry: String,
    lean_path: String,
    framed: bool,
}

impl Compiler {
    fn new(entry: String) -> Result<Self, String> {
        // Lake can resolve shared modules for entries in the Examples library.
        // Standalone files outside that library need only the SDK.
        let relative = Path::new(&entry)
            .canonicalize()
            .map_err(|e| e.to_string())?;
        let cwd = env::current_dir().map_err(|e| e.to_string())?;
        let target = match relative.strip_prefix(cwd) {
            Ok(path) if path.starts_with("Examples") => format!("{}:deps", path.display()),
            _ => "Cohesive".into(),
        };
        run(Command::new("lake").args(["build", &target]))?;
        let lean_path = run(Command::new("lake").args(["env", "printenv", "LEAN_PATH"]))?;
        Ok(Self {
            entry,
            lean_path: lean_path.trim_end().into(),
            framed: false,
        })
    }
    /// The profile selects only the projection. Never inherit one from the shell.
    fn artifact(&self) -> Result<String, String> {
        self.export(&[])
    }

    fn export(&self, args: &[&str]) -> Result<String, String> {
        let started = Instant::now();
        let mut lean = Command::new("lean");
        lean.env_remove("COHESIVE_EXPORT_PROFILE");
        if self.framed {
            lean.env("COHESIVE_EXPORT_PROFILE", APPLICATION_PROFILE);
        }
        let output = run(lean
            .env("LEAN_PATH", &self.lean_path)
            .args(["-DwarningAsError=true", "--run", &self.entry])
            .args(args))?;
        eprintln!("lean_verify_export={:?}", started.elapsed());
        let start = Instant::now();
        let artifact = if self.framed {
            package_application(output.trim())?
        } else {
            package(output.trim())?
        };
        eprintln!("package={:?}", start.elapsed());
        Ok(artifact)
    }

    fn compile(&self) -> Result<(String, Application), String> {
        let artifact = self.artifact()?;
        let plan =
            Application::load(artifact.as_bytes()).map_err(|e| format!("{}: {e}", self.entry))?;
        Ok((artifact, plan))
    }
}

// An editor can truncate and rewrite the entry in place. Require two equal
// samples before invoking Lean. Recheck after both success and failure so an
// obsolete diagnostic cannot be mistaken for the result of the latest save.
fn compile_edit<T>(
    previous: &mut Vec<u8>,
    mut read: impl FnMut() -> Option<Vec<u8>>,
    compile: impl FnOnce() -> T,
) -> Option<T> {
    let candidate = read()?;
    if candidate == *previous {
        return None;
    }
    std::thread::sleep(Duration::from_millis(25));
    if read()? != candidate {
        return None;
    }
    let result = compile();
    if read()? != candidate {
        return None;
    }
    *previous = candidate;
    Some(result)
}

fn watch(compiler: Compiler, host: Runtime, mut previous: Vec<u8>, files: Vec<String>) {
    // Poll only the application entry. Compile off the request executor.
    let executor = tokio::runtime::Handle::current();
    std::thread::spawn(move || {
        loop {
            std::thread::sleep(Duration::from_millis(75));
            let started = Instant::now();
            let Some(compiled) = compile_edit(
                &mut previous,
                || fs::read(&compiler.entry).ok(),
                || compiler.compile(),
            ) else {
                continue;
            };
            let result = compiled.and_then(|(_, plan)| {
                executor.block_on(async {
                    host.publish(database::bind(Runtime::bind(plan)?, &files)?)
                        .await
                })
            });
            match result {
                Ok(()) => eprintln!("published reload={:?}", started.elapsed()),
                Err(e) => eprintln!("retained previous revision: {e}"),
            }
        }
    });
}

#[tokio::main]
async fn main() -> std::process::ExitCode {
    match drive().await {
        Ok(()) => std::process::ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("{message}");
            std::process::ExitCode::FAILURE
        }
    }
}

async fn drive() -> Result<(), String> {
    let started = Instant::now();
    let mut args: Vec<_> = env::args().skip(1).collect();
    if database::deployment(&args).await? {
        return Ok(());
    }
    let mut browser = false;
    let mut framed = false;
    if args.first().is_some_and(|s| s == "build") {
        while let Some(arg) = args.get(1).filter(|s| s.starts_with("--")) {
            match arg.as_str() {
                "--browser" if !browser => browser = true,
                "--framed" if !framed => framed = true,
                _ => return Err(format!("unknown or duplicate build option '{arg}'")),
            }
            args.remove(1);
        }
    }
    if let [mode, path] = args.as_slice()
        && matches!(mode.as_str(), "inspect" | "preview-data")
    {
        let bytes = database::read_file(path)?;
        let data = if mode == "inspect" {
            Application::inspect(&bytes)?
        } else {
            Application::preview_data(&bytes)?
        };
        println!("{data}");
        return Ok(());
    }
    #[cfg(feature = "databases")]
    if let [mode, path] = args.as_slice()
        && matches!(mode.as_str(), "workflow-types" | "view-types")
    {
        let deployment = cohesive_host::PostgresDeployment::load(&database::read_file(path)?)?;
        print!(
            "{}",
            if mode == "view-types" {
                deployment.view_typescript()?
            } else {
                deployment.workflow_typescript()?
            }
        );
        return Ok(());
    }
    if let [mode, language, path] = args.as_slice()
        && mode == "effect-types"
    {
        print!(
            "{}",
            cohesive_host::effect_types(&database::read_file(path)?, language)?
        );
        return Ok(());
    }
    if let [mode, path] = args.as_slice()
        && mode == "types"
    {
        let bytes = database::read_file(path)?;
        print!("{}", Runtime::load(&bytes)?.typescript()?);
        return Ok(());
    }
    if let [mode, entry, path, selection @ ..] = args.as_slice()
        && (matches!(mode.as_str(), "subscription" | "protocol" | "participant")
            || selection.is_empty()
                && matches!(
                    mode.as_str(),
                    "computation"
                        | "schedule"
                        | "query"
                        | "deployment"
                        | "migration"
                        | "mapping"
                        | "mapping-update"
                        | "mapping-backfill"
                ))
    {
        let compiler = Compiler::new(entry.clone())?;
        // The Lean entry owns placement names and emits the complete deployment.
        let artifact = match (mode.as_str(), selection) {
            ("participant", [role]) => compiler.export(&["participant", role])?,
            ("participant", _) => return Err("expected participant ENTRY FILE ROLE".into()),
            ("protocol", []) => compiler.artifact()?,
            ("protocol", [provider]) => compiler.export(&[provider])?,
            ("protocol", _) => return Err("expected protocol ENTRY FILE [PROFILE]".into()),
            ("subscription", []) => compiler.export(&["subscription"])?,
            ("subscription", [flag, name]) if flag == "--placement" && !name.is_empty() => {
                compiler.export(&["subscription", name])?
            }
            ("subscription", _) => {
                return Err("expected subscription ENTRY FILE [--placement NAME]".into());
            }
            _ => compiler.artifact()?,
        };
        if mode == "participant" {
            #[cfg(feature = "databases")]
            cohesive_host::ProtocolParticipant::load(artifact.as_bytes())?;
            #[cfg(not(feature = "databases"))]
            return Err("participant requires the databases feature".into());
        } else if mode == "protocol" {
            #[cfg(feature = "databases")]
            cohesive_host::ProtocolRuntime::load(artifact.as_bytes())?;
            #[cfg(not(feature = "databases"))]
            return Err("protocol requires the databases feature".into());
        } else if mode == "subscription" {
            #[cfg(feature = "databases")]
            cohesive_host::SubscriptionWorker::load(artifact.as_bytes())?;
            #[cfg(not(feature = "databases"))]
            return Err("subscription requires the databases feature".into());
        } else if mode == "computation" {
            cohesive_host::ComputationPlan::load(artifact.as_bytes())?;
        } else if mode == "deployment" {
            #[cfg(feature = "databases")]
            cohesive_host::PostgresDeployment::load(artifact.as_bytes())?;
            #[cfg(not(feature = "databases"))]
            return Err("deployment requires the databases feature".into());
        } else if mode == "migration" {
            cohesive_host::MigrationPlan::load(artifact.as_bytes())?;
        } else if mode == "mapping-backfill" {
            cohesive_host::BackfillPlan::load(artifact.as_bytes())?;
        } else if mode == "mapping-update" {
            cohesive_host::UpdatePlan::load(artifact.as_bytes())?;
        } else if mode == "mapping" {
            cohesive_host::RootedPlan::load(artifact.as_bytes())?;
        } else if mode == "query" {
            cohesive_host::QueryPlan::load(artifact.as_bytes())?;
        } else {
            cohesive_host::Schedule::load(artifact.as_bytes())?;
        }
        return publish(Path::new(path), &artifact);
    }
    const DEFAULT_ENTRY: &str = "Examples/Fleet.lean";
    let usage = format!(
        "usage: cohesive dev|verify|build [--browser] [--framed] [{DEFAULT_ENTRY}] [fleet.cohesive (build only)] or cohesive dev ENTRY DEPLOYMENT PINS or cohesive types|inspect|preview-data FILE or cohesive effect-types rust|typescript FILE or cohesive workflow-types|view-types DEPLOYMENT or cohesive computation|schedule|query|deployment|migration|mapping|mapping-update|mapping-backfill ENTRY FILE or cohesive participant ENTRY FILE ROLE or cohesive protocol ENTRY FILE [PROFILE] or cohesive subscription ENTRY FILE [--placement NAME]"
    );
    let Some(mode) = args.first() else {
        return Err(usage);
    };
    if !matches!(mode.as_str(), "dev" | "verify" | "build")
        || (args.len() > 2
            && !(mode == "build" && args.len() == 3 || mode == "dev" && args.len() == 4))
    {
        return Err(usage);
    }
    let entry = args.get(1).cloned().unwrap_or_else(|| DEFAULT_ENTRY.into());
    let initial = database::read_file(&entry)?;
    run(Command::new("z3").arg("-version"))
        .map_err(|e| format!("Z3 required on PATH for verification: {e}"))?;
    let mut compiler = Compiler::new(entry)?;
    compiler.framed = framed;
    let (artifact, plan) = compiler.compile()?;
    match mode.as_str() {
        "verify" => {
            println!("Lean elaboration passed, invariant preservation checked by Z3 (unsat)")
        }
        "build" => {
            if browser {
                plan.typescript()?;
            }
            let path = Path::new(args.get(2).map(String::as_str).unwrap_or("fleet.cohesive"));
            publish(path, &artifact)?;
        }
        _ => {
            let files = args.into_iter().skip(2).collect::<Vec<_>>();
            let host = database::bind(Runtime::bind(plan)?, &files)?;
            watch(compiler, host.clone(), initial, files);
            host.serve(started).await?
        }
    }
    Ok(())
}

fn publish(path: &Path, artifact: &str) -> Result<(), String> {
    if path.extension().and_then(|s| s.to_str()) != Some("cohesive") {
        return Err("expected .cohesive output".into());
    }
    let tmp = path.with_extension(format!("cohesive.{}.tmp", std::process::id()));
    fs::write(&tmp, artifact)
        .and_then(|_| fs::rename(&tmp, path))
        .map_err(|e| e.to_string())?;
    println!("built {}", path.display());
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::compile_edit;

    #[test]
    fn partial_save_never_reaches_lean() {
        let mut previous = b"old".to_vec();
        let mut reads = [vec![], b"complete".to_vec()].into_iter();
        assert_eq!(
            compile_edit(&mut previous, || reads.next(), || panic!("partial edit")),
            None::<()>
        );
        assert_eq!(previous, b"old");
    }

    #[test]
    fn superseded_results_do_not_consume_the_next_edit() {
        for result in [Ok("plan"), Err("unknown declaration 'main'")] {
            let mut previous = b"old".to_vec();
            let mut reads = [vec![], vec![], b"new".to_vec()].into_iter();
            assert_eq!(
                compile_edit(&mut previous, || reads.next(), || result),
                None
            );
            assert_eq!(previous, b"old");
            assert_eq!(
                compile_edit(&mut previous, || Some(b"new".to_vec()), || result),
                Some(result)
            );
            assert_eq!(previous, b"new");
        }
    }
}
