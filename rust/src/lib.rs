//! Shared portable transition interpreter. Only the native target owns a repository.
mod plan;
pub use plan::{Plan, package};

mod host;
pub use host::Host;
