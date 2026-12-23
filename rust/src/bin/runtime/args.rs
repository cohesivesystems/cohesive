//! Command grammar for the packaged runtime. Compile only commands the binary can run.
use super::database;
use clap::{Args, Parser, Subcommand};

/// Run or inspect verified Cohesive artifacts without Lean.
#[derive(Parser)]
#[command(name = "cohesive-runtime", version)]
pub(super) enum Cli {
    /// Serve the application's HTTP endpoints.
    Run(Application),
    /// Serve the application's JSON Lines endpoints on stdin and stdout.
    Stdio(Application),
    /// Print the PostgreSQL migration for optional point GET lookup tables.
    #[cfg(feature = "databases")]
    LookupSchema { file: String },
    /// Inspect the application's database query bindings.
    ExplainQueries { file: String, deployment: String },
    /// Evaluate a query on JSON Lines snapshots.
    Query { file: String, partition: String },
    /// Explain the selected physical query plan.
    Explain {
        file: String,
        deployment: Option<String>,
    },
    /// Simulate a pinned query placement.
    Simulate(Placement),
    /// Execute a pinned placement on the configured database.
    #[cfg(feature = "databases")]
    Live(Placement),
    /// Execute one activation against a local journal.
    #[cfg(unix)]
    Resume {
        file: String,
        dir: std::path::PathBuf,
        instance: String,
        #[command(flatten)]
        files: database::QueryFiles,
    },
    /// Execute one activation against a PostgreSQL journal.
    #[cfg(all(unix, feature = "databases"))]
    ResumePg {
        file: String,
        repo: String,
        instance: String,
        deployment: String,
        pins: String,
    },
    /// Inspect or execute a portable computation.
    Computation {
        file: String,
        #[command(subcommand)]
        action: Computation,
    },
    /// Inspect, preview or apply a cross-store migration.
    Migration {
        file: String,
        #[command(subcommand)]
        action: Migration,
    },
    /// Evaluate a rooted mapping on JSON Lines snapshots.
    Mapping { file: String },
    /// Explain a rooted mapping.
    MappingExplain { file: String },
    /// Evaluate a mapping using live SQLite sources.
    #[cfg(feature = "databases")]
    MappingLive { file: String },
    /// Serve a mapping over live SQLite sources.
    #[cfg(feature = "databases")]
    MappingServe { file: String },
    /// Execute a relational write for each input line.
    #[cfg(feature = "databases")]
    MappingUpdate { file: String },
    /// Explain a relational write.
    MappingUpdateExplain { file: String },
    /// Inspect or maintain a rooted mapping.
    MappingBackfill {
        file: String,
        #[command(subcommand)]
        action: Backfill,
    },
    /// Operate a durable subscription.
    #[cfg(feature = "databases")]
    Subscription {
        file: String,
        #[command(subcommand)]
        action: Subscription,
    },
    /// Operate a protocol authority and its local mailboxes.
    #[cfg(feature = "databases")]
    Protocol {
        file: String,
        #[command(subcommand)]
        action: super::protocol::Authority,
    },
    /// Operate a separately deployed participant.
    #[cfg(feature = "databases")]
    Participant {
        file: String,
        #[command(subcommand)]
        action: super::protocol::Participant,
    },
    /// Confirm an incoming protocol message.
    #[cfg(feature = "databases")]
    Receive { file: String, id: String },
    /// Install the effect policy supplied on stdin.
    #[cfg(all(unix, feature = "databases"))]
    InstallEffects { file: String },
    /// Dispatch pending work on a verified deployment.
    #[cfg(feature = "databases")]
    DispatchPending { file: String },
    #[cfg(feature = "databases")]
    #[command(flatten)]
    Database(super::database::Deployment),
}

#[derive(Args)]
pub(super) struct Application {
    pub file: String,
    /// Bind database queries using both the deployment and its pins.
    #[command(flatten)]
    pub files: database::QueryFiles,
}

#[derive(Args)]
pub(super) struct Placement {
    pub file: String,
    pub deployment: String,
    pub pin: String,
    pub partition: String,
}

#[derive(Subcommand)]
pub(super) enum Computation {
    Explain,
    Eval,
    Step,
    Timeline,
}

#[derive(Subcommand)]
pub(super) enum Migration {
    Explain,
    Preview,
    Replay,
    #[cfg(feature = "mongodb")]
    Start,
    #[cfg(feature = "mongodb")]
    Resume {
        id: String,
    },
    #[cfg(feature = "mongodb")]
    Verify {
        id: String,
    },
}

#[derive(Subcommand)]
pub(super) enum Backfill {
    Explain,
    Impact,
    Affected,
    Replay,
    #[cfg(feature = "databases")]
    Init,
    #[cfg(feature = "databases")]
    Status {
        name: String,
    },
    #[cfg(feature = "databases")]
    Build {
        name: String,
        size: i64,
    },
    #[cfg(feature = "databases")]
    Apply {
        name: String,
        size: i64,
    },
    #[cfg(feature = "databases")]
    Get {
        name: String,
        key: String,
    },
}

#[cfg(feature = "databases")]
#[derive(Subcommand)]
pub(super) enum Subscription {
    Streams,
    Retain,
    Append { epoch: String },
    Provision,
    Poll,
    Status,
}

#[test]
fn runtime_commands() {
    use clap::CommandFactory;
    Cli::command().debug_assert();
    assert!(matches!(Cli::try_parse_from(["runtime", "run", "app"]),
        Ok(Cli::Run(app)) if app.files.paths.is_empty()));
    #[cfg(feature = "databases")]
    assert!(
        matches!(Cli::try_parse_from(["runtime", "stdio", "app", "db", "pins"]),
        Ok(Cli::Stdio(app)) if app.files.paths == ["db", "pins"])
    );
    #[cfg(all(feature = "databases", unix))]
    assert!(
        matches!(Cli::try_parse_from(["runtime", "resume", "app", "dir", "id", "db", "pins"]),
        Ok(Cli::Resume {files, ..}) if files.paths == ["db", "pins"])
    );
}
