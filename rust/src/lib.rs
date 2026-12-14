//! Execute a portable application authored in Lean.
//!
//! [`Plan::load`] checks an artifact and resolves field names, enum cases and
//! routes once. The resulting plan owns its data. [`Plan::typescript`] checks
//! browser compatibility and generates a client pinned to those exact bytes.
//!
//! With the default `host` feature, `Host::new` creates an in-memory repository
//! from a plan. The Wasm build disables that feature and evaluates caller-supplied
//! snapshots. Only the native host commits changes. Neither target runs Lean or Z3.
//!
//! # Inspect a compiled artifact
//!
//! ```no_run
//! use cohesive_host::Plan;
//!
//! # fn main() -> Result<(), String> {
//! let bytes = std::fs::read("inventory.cohesive").map_err(|e| e.to_string())?;
//! let plan = Plan::load(&bytes)?;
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
pub use plan::{
    Plan, package,
    query::{PhysicalPlan, QueryPlan},
};

#[cfg(feature = "host")]
mod host;
#[cfg(feature = "host")]
pub use host::{Host, Runtime};
#[cfg(feature = "databases")]
pub use plan::query::live::SqlxDriver;
#[cfg(feature = "host")]
pub use plan::query::live::{
    LiveQuery, QueryCommand, QueryDialect, QueryDriver, QueryLimits, QueryParameter,
};
#[cfg(feature = "host")]
pub use plan::schedule::Schedule;

#[cfg(any(test, not(feature = "host")))]
mod wasm;
