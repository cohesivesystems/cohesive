//! Exercise the declared HTTP operation using the existing Freight continuation.
use cohesive_host::{HttpInteraction, Turn};
use serde_json::json;
use std::io::Read;

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let mut bytes = Vec::new();
    std::io::stdin().take(8388609).read_to_end(&mut bytes)?;
    let port = std::env::var("COHESIVE_ROUTING_PORT")?.parse()?;
    let mut binding = HttpInteraction::load(&bytes, "routing", port, 1)?;
    let Turn::Waiting { request, .. } = binding.start(json!({"stop":"OLM","routeRevision":1}))?
    else {
        return Err("expected a routing request".into());
    };
    let outcome = binding.dispatch(&request).await;
    println!("{}", binding.snapshot());
    outcome?;
    Ok(())
}
