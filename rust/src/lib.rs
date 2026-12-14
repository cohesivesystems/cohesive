//! Shared portable transition interpreter. Only the native target owns a repository.
mod plan;
pub use plan::{Plan, package};

#[cfg(not(target_arch = "wasm32"))]
mod host;
#[cfg(not(target_arch = "wasm32"))]
pub use host::Host;

#[cfg(target_arch = "wasm32")]
mod wasm;
