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

fn watch(compiler: Compiler, host: Runtime, mut previous: Vec<u8>, files: database::QueryFiles) {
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
                    host.publish(database::bind(Runtime::bind(plan)?, &files.paths)?)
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

const DEFAULT_ENTRY: &str = "Examples/Fleet.lean";

#[derive(clap::Args)]
struct Export {
    /// Lean entry module.
    entry: String,
    /// Output .cohesive artifact.
    file: String,
}

impl Export {
    /// Check the exact exported bytes with the runtime loader before replacing the output.
    fn publish<T>(
        self,
        selection: &[&str],
        load: impl FnOnce(&[u8]) -> Result<T, String>,
    ) -> Result<(), String> {
        let artifact = Compiler::new(self.entry)?.export(selection)?;
        load(artifact.as_bytes())?;
        publish(Path::new(&self.file), &artifact)
    }
}

/// Compile, inspect and run Lean-authored Cohesive applications.
#[derive(clap::Parser)]
#[command(name = "cohesive", version)]
enum Cli {
    /// Verify and serve an entry, reloading after each successful edit.
    Dev {
        #[arg(default_value = DEFAULT_ENTRY)]
        entry: String,
        #[command(flatten)]
        files: database::QueryFiles,
    },
    /// Check Lean elaboration and invariant preservation.
    Verify {
        #[arg(default_value = DEFAULT_ENTRY)]
        entry: String,
    },
    /// Verify and package an application.
    Build {
        /// Also check the generated TypeScript binding.
        #[arg(long)]
        browser: bool,
        /// Export a versioned application frame.
        #[arg(long)]
        framed: bool,
        #[arg(default_value = DEFAULT_ENTRY)]
        entry: String,
        #[arg(default_value = "fleet.cohesive")]
        file: String,
    },
    /// Print application metadata as JSON.
    Inspect { file: String },
    /// Print the browser preview data as JSON.
    PreviewData { file: String },
    /// Generate TypeScript application bindings.
    Types { file: String },
    /// Generate typed effect adapter contracts.
    EffectTypes {
        #[arg(value_parser = ["rust", "typescript"])]
        language: String,
        file: String,
    },
    /// Export a portable computation.
    Computation(Export),
    /// Export a workflow schedule.
    Schedule(Export),
    /// Export a relational query.
    Query(Export),
    /// Export a cross-store migration.
    Migration(Export),
    /// Export a rooted mapping.
    Mapping(Export),
    /// Export a relational write.
    MappingUpdate(Export),
    /// Export a mapping backfill.
    MappingBackfill(Export),
    /// Export a deployment with infrastructure bindings.
    #[cfg(feature = "databases")]
    Deployment(Export),
    /// Export a standalone keyed materialization for snapshot adapters.
    #[cfg(feature = "databases")]
    Keyed(Export),
    /// Export a subscription, optionally choosing its declared placement.
    #[cfg(feature = "databases")]
    Subscription {
        #[command(flatten)]
        output: Export,
        #[arg(long, value_parser = clap::builder::NonEmptyStringValueParser::new())]
        placement: Option<String>,
    },
    /// Export a protocol authority.
    #[cfg(feature = "databases")]
    Protocol {
        #[command(flatten)]
        output: Export,
        profile: Option<String>,
    },
    /// Export the selected participant role.
    #[cfg(feature = "databases")]
    Participant {
        #[command(flatten)]
        output: Export,
        role: String,
    },
    /// Generate workflow client bindings.
    #[cfg(feature = "databases")]
    WorkflowTypes { deployment: String },
    /// Generate view client bindings.
    #[cfg(feature = "databases")]
    ViewTypes { deployment: String },
    #[cfg(feature = "databases")]
    #[command(flatten)]
    Database(database::Deployment),
}

fn main() -> std::process::ExitCode {
    use clap::Parser;
    match drive(Cli::parse()) {
        Ok(()) => std::process::ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("{message}");
            std::process::ExitCode::FAILURE
        }
    }
}

fn drive(command: Cli) -> Result<(), String> {
    use cohesive_host::{
        BackfillPlan, ComputationPlan, MigrationPlan, QueryPlan, RootedPlan, Schedule, UpdatePlan,
    };
    #[cfg(feature = "databases")]
    use cohesive_host::{
        PostgresDeployment, ProtocolParticipant, ProtocolRuntime, SubscriptionWorker,
    };

    match command {
        Cli::Dev { entry, files } => dev(entry, files)?,
        Cli::Verify { entry } => {
            verified(entry, false)?;
            println!("Lean elaboration passed, invariant preservation checked by Z3 (unsat)");
        }
        Cli::Build {
            entry,
            file,
            framed,
            browser,
        } => {
            let (_, artifact, plan) = verified(entry, framed)?;
            if browser {
                plan.typescript()?;
            }
            publish(Path::new(&file), &artifact)?;
        }
        Cli::Inspect { file } => {
            println!("{}", Application::inspect(&database::read_file(&file)?)?)
        }
        Cli::PreviewData { file } => println!(
            "{}",
            Application::preview_data(&database::read_file(&file)?)?
        ),
        Cli::Types { file } => print!(
            "{}",
            Runtime::load(&database::read_file(&file)?)?.typescript()?
        ),
        Cli::EffectTypes { language, file } => print!(
            "{}",
            cohesive_host::effect_types(&database::read_file(&file)?, &language)?
        ),
        Cli::Computation(out) => out.publish(&[], ComputationPlan::load)?,
        Cli::Schedule(out) => out.publish(&[], Schedule::load)?,
        Cli::Query(out) => out.publish(&[], QueryPlan::load)?,
        Cli::Migration(out) => out.publish(&[], MigrationPlan::load)?,
        Cli::Mapping(out) => out.publish(&[], RootedPlan::load)?,
        Cli::MappingUpdate(out) => out.publish(&[], UpdatePlan::load)?,
        Cli::MappingBackfill(out) => out.publish(&[], BackfillPlan::load)?,
        #[cfg(feature = "databases")]
        Cli::Deployment(out) => out.publish(&[], PostgresDeployment::load)?,
        #[cfg(feature = "databases")]
        Cli::Keyed(out) => out.publish(&[], cohesive_host::KeyedEvaluator::validate)?,
        #[cfg(feature = "databases")]
        Cli::Subscription { output, placement } => match placement {
            Some(name) => output.publish(&["subscription", &name], SubscriptionWorker::load)?,
            None => output.publish(&["subscription"], SubscriptionWorker::load)?,
        },
        #[cfg(feature = "databases")]
        Cli::Protocol { output, profile } => match profile {
            Some(name) => output.publish(&[&name], ProtocolRuntime::load)?,
            None => output.publish(&[], ProtocolRuntime::load)?,
        },
        #[cfg(feature = "databases")]
        Cli::Participant { output, role } => {
            output.publish(&["participant", &role], ProtocolParticipant::load)?
        }
        #[cfg(feature = "databases")]
        Cli::WorkflowTypes { deployment } => print!(
            "{}",
            PostgresDeployment::load(&database::read_file(&deployment)?)?.workflow_typescript()?
        ),
        #[cfg(feature = "databases")]
        Cli::ViewTypes { deployment } => print!(
            "{}",
            PostgresDeployment::load(&database::read_file(&deployment)?)?.view_typescript()?
        ),
        #[cfg(feature = "databases")]
        Cli::Database(op) => deploy(op)?,
    }
    Ok(())
}

fn verified(entry: String, framed: bool) -> Result<(Compiler, String, Application), String> {
    run(Command::new("z3").arg("-version"))
        .map_err(|e| format!("Z3 required on PATH for verification: {e}"))?;
    let mut compiler = Compiler::new(entry)?;
    compiler.framed = framed;
    let (artifact, plan) = compiler.compile()?;
    Ok((compiler, artifact, plan))
}

// Synchronous inspection and export commands do not need a Tokio worker pool.
#[cfg(feature = "databases")]
#[tokio::main]
async fn deploy(op: database::Deployment) -> Result<(), String> {
    op.execute().await
}

#[tokio::main]
async fn dev(entry: String, files: database::QueryFiles) -> Result<(), String> {
    let started = Instant::now();
    let initial = database::read_file(&entry)?;
    let (compiler, _, plan) = verified(entry, false)?;
    let host = database::bind(Runtime::bind(plan)?, &files.paths)?;
    watch(compiler, host.clone(), initial, files);
    host.serve(started).await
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
    use super::{Cli, DEFAULT_ENTRY, compile_edit};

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

    #[test]
    fn sdk_commands() {
        use clap::{CommandFactory, Parser};
        Cli::command().debug_assert();
        assert!(matches!(Cli::try_parse_from(["cohesive", "dev"]),
        Ok(Cli::Dev {entry, files}) if entry == DEFAULT_ENTRY && files.paths.is_empty()));
        assert!(
            matches!(Cli::try_parse_from(["cohesive", "build", "--browser", "model", "out", "--framed"]),
        Ok(Cli::Build {entry, file, browser: true, framed: true}) if entry == "model" && file == "out")
        );
        #[cfg(feature = "databases")]
        assert!(
            matches!(Cli::try_parse_from(["cohesive", "subscription", "model", "out", "--placement", "local"]),
        Ok(Cli::Subscription {placement: Some(p), ..}) if p == "local")
        );
    }
}
