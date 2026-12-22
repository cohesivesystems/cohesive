//! One HTTP/1 exchange with a trusted local listener or TLS sidecar.
//! No DNS, redirects, proxies or ambient credentials. The driver's timeout
//! covers connect, headers and bounded body collection together.
use super::*;
use axum::{
    body::{Body, to_bytes},
    http::{Request, StatusCode, header},
};
use hyper::client::conn::http1;
use hyper_util::rt::TokioIo;
use std::net::SocketAddr;
use tokio::net::TcpStream;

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
        .filter(|a| a.ip().is_loopback() && a.port() != 0)
        .ok_or("protocol.expectedLoopback")?;
    if credential.is_empty() || !credential.bytes().all(|c| c.is_ascii_graphic()) {
        return Err("protocol.invalidCredential".into());
    }
    let request = Request::post("/exchange")
        .header(header::HOST, addr.to_string())
        .header(header::AUTHORIZATION, format!("Bearer {credential}"))
        .header(header::CONTENT_TYPE, "application/json")
        .body(Body::from(bytes))
        .map_err(|_| "protocol.invalidRequest")?;
    let socket = TcpStream::connect(addr)
        .await
        .map_err(|_| "protocol.unavailable")?;
    let (mut sender, connection) = http1::handshake(TokioIo::new(socket))
        .await
        .map_err(|_| "protocol.unavailable")?;
    let response = async {
        let reply = sender
            .send_request(request)
            .await
            .map_err(|_| "protocol.exchangeInterrupted")?;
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
        let body = to_bytes(Body::new(reply.into_body()), conversation::REPLY_LIMIT)
            .await
            .map_err(|_| "protocol.invalidResponseBody")?;
        Ok(body.to_vec())
    };
    // Drive both halves in this task. On cancellation drop the connection
    // as well. EOF may race a complete body already queued by Hyper.
    tokio::pin!(response);
    tokio::select! {
        value = &mut response => value,
        _ = connection => response.await,
    }
}
