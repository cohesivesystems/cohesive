//! Shared portable transition interpreter. Only the native target owns a repository.
mod plan;
pub use plan::{Plan, package};

#[cfg(feature = "host")]
mod host;
#[cfg(feature = "host")]
pub use host::Host;

#[cfg(any(test, not(feature = "host")))]
mod wasm;
