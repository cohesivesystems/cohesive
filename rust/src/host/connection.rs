//! Pooled HTTP/1 on operator-bound loopback only. No proxies, redirects or retries.
use crate::plan::strict::Exact;
use axum::{
    body::{Body, to_bytes},
    http::{Request, request::Builder},
    response::Response,
};
use http_body_util::Full;
use hyper_util::{
    client::legacy::{Client, connect::HttpConnector},
    rt::{TokioExecutor, TokioTimer},
};
use serde_json::Value;
use std::{net::SocketAddr, sync::LazyLock, time::Duration};

static CLIENT: LazyLock<Client<HttpConnector, Full<axum::body::Bytes>>> = LazyLock::new(|| {
    Client::builder(TokioExecutor::new())
        .pool_timer(TokioTimer::new())
        .pool_idle_timeout(Duration::from_secs(30))
        .pool_max_idle_per_host(4)
        .retry_canceled_requests(false)
        .build_http()
});

// The protocol participant and storage adapters own different status, header
// and timeout rules. Only the loopback authority and connection pool are shared.
pub(super) async fn exchange(
    addr: SocketAddr,
    path: &str,
    builder: Builder,
    body: Vec<u8>,
) -> Result<Response, &'static str> {
    if !addr.ip().is_loopback() || addr.port() == 0 || !path.starts_with('/') {
        return Err("expectedLoopback");
    }
    let request = builder
        .uri(format!("http://{addr}{path}"))
        .body(Full::new(body.into()))
        .map_err(|_| "invalidRequest")?;
    CLIENT
        .request(request)
        .await
        .map(|reply| reply.map(Body::new))
        .map_err(|e| {
            if e.is_connect() {
                "unavailable"
            } else {
                "exchangeInterrupted"
            }
        })
}

pub(crate) async fn post(
    port: u16,
    path: &str,
    body: Value,
    timeout_ms: u64,
    limit: u64,
) -> Result<(u16, Value), String> {
    request(port, "POST", path, Some(body), timeout_ms, limit).await
}

pub(crate) async fn request(
    port: u16,
    method: &'static str,
    path: &str,
    body: Option<Value>,
    timeout_ms: u64,
    limit: u64,
) -> Result<(u16, Value), String> {
    let bytes = body.map(|v| v.to_string().into_bytes()).unwrap_or_default();
    send(
        port,
        method,
        path,
        bytes,
        "application/json",
        timeout_ms,
        limit,
    )
    .await
}

pub(crate) async fn send(
    port: u16,
    method: &'static str,
    path: &str,
    body: Vec<u8>,
    content: &'static str,
    timeout_ms: u64,
    limit: u64,
) -> Result<(u16, Value), String> {
    let failed = "unconfirmed HTTP outcome";
    let mut request = Request::builder().method(method);
    if !body.is_empty() {
        request = request.header(axum::http::header::CONTENT_TYPE, content);
    }
    let addr = SocketAddr::from(([127, 0, 0, 1], port));
    tokio::time::timeout(Duration::from_millis(timeout_ms), async {
        let reply = exchange(addr, path, request, body)
            .await
            .map_err(|_| failed)?;
        let code = reply.status().as_u16();
        let data = to_bytes(
            reply.into_body(),
            usize::try_from(limit).map_err(|_| failed)?,
        )
        .await
        .map_err(|_| failed)?;
        let Exact(reply) = serde_json::from_slice(&data).map_err(|_| "invalid HTTP response")?;
        Ok((code, reply))
    })
    .await
    .map_err(|_| failed)?
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader, Write};

    async fn probe(body: &'static str, limit: u64) -> Result<(u16, Value), String> {
        let listener = std::net::TcpListener::bind(("127.0.0.1", 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        let peer = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut headers = BufReader::new(&stream).lines();
            assert_eq!(headers.next().unwrap().unwrap(), "GET / HTTP/1.1");
            for header in headers {
                let header = header.unwrap();
                if header.is_empty() {
                    break;
                }
                assert!(!header.to_ascii_lowercase().starts_with("content-type:"));
            }
            write!(stream,"HTTP/1.1 302 Found\r\nLocation: /other\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n{:x}\r\n{}\r\n0\r\n\r\n",body.len(),body).unwrap();
        });
        let response = request(port, "GET", "/", None, 1000, limit).await;
        peer.join().unwrap();
        response
    }

    #[tokio::test]
    async fn bounded_exact_json_without_redirects() {
        assert_eq!(probe("{}", 2).await.unwrap().0, 302);
        assert!(probe("{}", 1).await.is_err());
        assert!(probe(r#"{"x":0,"x":1}"#, 64).await.is_err());
    }
}
