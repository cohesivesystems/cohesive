//! One HTTP/1 exchange with a trusted local listener or TLS sidecar.
//! No DNS, redirects, proxies or ambient credentials. The driver's timeout
//! covers connect, headers and bounded body collection together.
use super::*;
use axum::{
    body::to_bytes,
    http::{Request, StatusCode, header},
};
use std::net::SocketAddr;

pub(super) struct Http;

impl ProtocolChannel for Http {
    fn exchange<'a>(
        &'a self,
        endpoint: &'a str,
        credential: &'a str,
        request: Vec<u8>,
    ) -> BoxFuture<'a, Result<Vec<u8>>> {
        Box::pin(send(endpoint, credential, request))
    }
}

async fn send(endpoint: &str, credential: &str, bytes: Vec<u8>) -> Result<Vec<u8>> {
    let addr = endpoint
        .parse::<SocketAddr>()
        .ok()
        .ok_or("protocol.expectedLoopback")?;
    if credential.is_empty() || !credential.bytes().all(|c| c.is_ascii_graphic()) {
        return Err("protocol.invalidCredential".into());
    }
    let mut authorization = header::HeaderValue::from_str(&format!("Bearer {credential}"))
        .map_err(|_| "protocol.invalidCredential")?;
    authorization.set_sensitive(true);
    let request = Request::builder()
        .method("POST")
        .header(header::AUTHORIZATION, authorization)
        .header(header::CONTENT_TYPE, "application/json");
    let reply = crate::host::connection::exchange(addr, "/exchange", request, bytes)
        .await
        .map_err(|reason| format!("protocol.{reason}"))?;
    if reply.status() != StatusCode::OK {
        return Err(format!(
            "protocol.exchangeStatus {}",
            reply.status().as_u16()
        ));
    }
    if !reply
        .headers()
        .get(header::CONTENT_TYPE)
        .is_some_and(|v| v == "application/json")
    {
        return Err("protocol.invalidContentType".into());
    }
    let body = to_bytes(reply.into_body(), conversation::REPLY_LIMIT)
        .await
        .map_err(|_| "protocol.invalidResponseBody")?;
    Ok(body.to_vec())
}
