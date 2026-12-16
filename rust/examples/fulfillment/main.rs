//! Start a declared deployment. Only offline fixture import is domain-specific.
mod seed;
use cohesive_host::PostgresDeployment;
use serde_json::json;
use std::{env, sync::Arc};

#[tokio::main]
async fn main() -> Result<(), String> {
    let args = env::args().skip(1).collect::<Vec<_>>();
    let (artifact, seed, inspect) =
        match args.as_slice() {
            [artifact] => (artifact, None, false),
            [artifact, flag] if flag == "--inspect-infra" => (artifact, None, true),
            [artifact, flag, file]
                if flag == "--seed" && env::var("FULFILLMENT_SETUP").as_deref() == Ok("1") =>
            {
                (artifact, Some(file), false)
            }
            _ => return Err(
                "usage: fulfillment ARTIFACT [--seed FILE | --inspect-infra] (setup requires FULFILLMENT_SETUP=1)"
                    .into(),
            ),
        };
    let bytes = std::fs::read(artifact).map_err(|e| e.to_string())?;
    let url = env::var("COHESIVE_POSTGRES_URL").map_err(|_| "missing COHESIVE_POSTGRES_URL")?;
    let deployment = PostgresDeployment::load(&bytes)?;
    let pg = Arc::new(match env::var("COHESIVE_INVENTORY_PORT") {
        Ok(port) => deployment.connect_resources(
            ("primary", &url),
            &[(
                "inventory",
                port.parse().map_err(|_| "invalid inventory port")?,
            )],
        )?,
        Err(_) => deployment.connect(&url)?,
    });
    if let Some(file) = seed {
        return seed::initialize(&pg, file).await;
    }
    if inspect {
        let report = pg.inspect_infra().await?;
        println!("{}", json!(report));
        return report.verify();
    }
    pg.verify().await?;
    let router = pg.http_router::<()>().await?;
    let addr = env::var("COHESIVE_ADDR").unwrap_or_else(|_| "127.0.0.1:8080".into());
    let listener = tokio::net::TcpListener::bind(addr)
        .await
        .map_err(|e| e.to_string())?;
    println!(
        "listening http://{}",
        listener.local_addr().map_err(|e| e.to_string())?
    );
    axum::serve(listener, router)
        .await
        .map_err(|e| e.to_string())
}
