//! Execute a portable application authored in Lean.
//!
//! [`Application::load`] checks an artifact and resolves field names, references
//! and routes once. [`Application::typescript`] generates a revision-pinned client.
//! The native Runtime owns mutable repositories. Wasm selects a decision from
//! the same catalog for previews on caller-supplied snapshots.
//!
//! # Inspect a compiled artifact
//!
//! ```no_run
//! use cohesive_host::Application;
//!
//! # fn main() -> Result<(), String> {
//! let bytes = std::fs::read("inventory.cohesive").map_err(|e| e.to_string())?;
//! let plan = Application::load(&bytes)?;
//! let client = plan.typescript()?;
//! std::fs::write("application.ts", client).map_err(|e| e.to_string())?;
//! # Ok(())
//! # }
//! ```
//!
//! Distribute the generated module alongside the matching `runtime.ts`.
//! A local preview also requires the Wasm binary and the entire artifact,
//! including seeds and rules. Only send artifacts safe for client inspection.
mod plan;
pub mod sql;
use plan::Plan;
#[cfg(feature = "databases")]
pub use plan::rooted::MappingWriter;
pub use plan::{
    application::Application,
    computation::ComputationPlan,
    package,
    query::{PhysicalPlan, QueryPlan},
    rooted::{BackfillPlan, MigrationPlan, RootedPlan, UpdatePlan},
};

#[cfg(feature = "host")]
pub use plan::{
    QueryPins,
    effects::effect_types,
    frame::{APPLICATION_PROFILE, package_application},
};
#[cfg(feature = "host")]
mod host;
/// Compatibility name for the original route-based snapshot evaluator.
#[cfg(feature = "databases")]
pub use KeyedEvaluator as PageEvaluator;
/// Compatibility name for applications using the original PostgreSQL worker.
#[cfg(feature = "databases")]
pub use SubscriptionWorker as PostgresSubscription;
#[cfg(feature = "databases")]
pub use host::pages::PageSourceGuarantee;
#[cfg(feature = "databases")]
pub use host::pages::coordinator::{
    PageCommit, PageProgress, PageSchedule, PageSnapshot, PageSource, PageWriter,
};
#[cfg(feature = "databases")]
pub use host::pages::external::{PageBatch, PageDestination};
#[cfg(feature = "databases")]
pub use host::postgres::{
    Admission, BackfillSession, PostgresApplication, PostgresDeployment, StorageQualification,
    WorkflowStatus,
};
#[cfg(feature = "host")]
pub use host::{Runtime, storage::MemoryCommands};
#[cfg(feature = "databases")]
pub use host::{
    conversation::{ProtocolChannel, ProtocolChannels, ProtocolParticipant, ProtocolRuntime},
    publication::{
        PublicationAccess, PublicationCatalog, PublicationRecord, PublicationStore,
        PublicationTurn, PublicationWriter,
    },
    subscription::SubscriptionWorker,
};
#[cfg(feature = "host")]
pub use plan::adapters::AdapterCatalog;
#[cfg(feature = "host")]
pub use plan::interaction::{
    InteractionPlan, InteractionRuntime, Receiver, RequestPin, RequestTicket, Resolution, Turn,
};
#[cfg(feature = "databases")]
pub use plan::keyed::KeyedEvaluator;
#[cfg(feature = "databases")]
pub use plan::query::live::SqlxDriver;
#[cfg(feature = "host")]
pub use plan::query::live::{
    LiveQuery, QueryCommand, QueryDialect, QueryDriver, QueryLimits, QueryParameter,
};
#[cfg(feature = "host")]
pub use plan::realization::HttpInteraction;
#[cfg(feature = "host")]
pub use plan::schedule::Schedule;

#[cfg(any(test, not(feature = "host")))]
mod wasm;

#[cfg(all(unix, feature = "databases"))]
pub use host::postgres::{SignalRegistration, WorkflowDestination, WorkflowReplyAddress};
#[cfg(all(feature = "databases", unix))]
pub use host::scheduled::{Effect, EffectLease, EffectResult, EffectState, PostgresSchedule};
#[cfg(feature = "databases")]
pub use plan::{
    rooted::cdc::{ChangeFeedCatalog, ChangeFeedReader, FeedMapping, FeedSource},
    runtime::{ChangeFeedCursor, RootedChange},
};
