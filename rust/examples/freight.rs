//! Run the verified freight interaction read from stdin. Only the routing
//! service is simulated. The payload and rate calculation come from Lean.
use cohesive_host::{InteractionPlan, Receiver, Resolution, Turn, package};
use serde_json::json;
use std::{
    io::{self, Read},
    time::Duration,
};

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let mut raw = String::new();
    io::stdin().read_to_string(&mut raw)?;
    let plan = InteractionPlan::load(package(raw.trim())?.as_bytes())?;
    // This demo provisions a fake for the selected model. Real deployments
    // must compare an independently advertised adapter pin to the demand.
    let routing = Receiver {
        name: "simulated-routing".into(),
        contract: plan.requirement().clone(),
    };
    let mut service = plan.bind(&[routing], 1)?;
    let Turn::Waiting { request, committed } =
        service.start(json!({"stop":"OLM","routeRevision":1}))?
    else {
        return Err("expected an admitted insertion".into());
    };
    println!("Before reply {}", service.snapshot());
    println!("Published decision {}", json!(committed));
    println!("Request to {} {}", request.receiver(), request.payload());
    if let Some(ms) = std::env::args().nth(1) {
        tokio::time::sleep(Duration::from_millis(ms.parse()?)).await;
    }
    let result = if std::env::args().nth(2).as_deref() == Some("fail") {
        Err(json!({"reason":"road closed"}))
    } else {
        Ok(json!({"meters":270000}))
    };
    match service.settle(&request, result)? {
        Resolution::Decision(decision) => println!("Settlement {decision}"),
        Resolution::Superseded => println!("A newer version won"),
    }
    println!("After reply {}", service.snapshot());
    Ok(())
}
