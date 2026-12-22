//! Pooled loopback HTTP/1. Never redirect or replay a possibly sent request.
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
        // Hyper can return the intact, unwritten request when a reused
        // socket closes at checkout. Let the pool reconnect only then.
        // Never retry an interrupted response, including a lost POST reply.
        .retry_canceled_requests(true)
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
    use std::io::{BufRead, BufReader, Read, Write};
    use std::net::{Shutdown, TcpStream};

    fn read_post(socket: &mut BufReader<TcpStream>) -> bool {
        let mut line = String::new();
        if socket.read_line(&mut line).unwrap() == 0 {
            return false;
        }
        assert_eq!(line, "POST / HTTP/1.1\r\n");
        loop {
            line.clear();
            assert!(socket.read_line(&mut line).unwrap() > 0);
            if line == "\r\n" {
                break;
            }
        }
        let mut body = [0; 2];
        socket.read_exact(&mut body).unwrap();
        assert_eq!(&body, b"{}");
        true
    }

    #[tokio::test]
    async fn reuse_racing_eof_never_replays_a_written_post() {
        let listener = tokio::net::TcpListener::bind(("127.0.0.1", 0))
            .await
            .unwrap();
        let port = listener.local_addr().unwrap().port();
        let send = || post(port, "/", serde_json::json!({}), 3000, 64);
        let accept = || async {
            let socket = listener.accept().await.unwrap().0.into_std().unwrap();
            socket.set_nonblocking(false).unwrap();
            socket
                .set_read_timeout(Some(Duration::from_secs(4)))
                .unwrap();
            BufReader::new(socket)
        };
        let reply = |peer: &mut BufReader<TcpStream>| {
            peer.get_mut()
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}")
                .unwrap();
        };
        // Two successful POSTs on one socket prove actual keep-alive reuse.
        let (mut peer, ()) = tokio::join!(
            async {
                let mut peer = accept().await;
                tokio::task::spawn_blocking(move || {
                    for _ in 0..2 {
                        assert!(read_post(&mut peer));
                        reply(&mut peer);
                    }
                    peer
                })
                .await
                .unwrap()
            },
            async {
                assert_eq!(send().await.unwrap().0, 200);
                assert_eq!(send().await.unwrap().0, 200);
            }
        );

        // Keep the read half open to tell which side won the race. A POST
        // written to the old socket has an ambiguous outcome. Otherwise
        // the intact request must reach a fresh socket exactly once.
        peer.get_mut().shutdown(Shutdown::Write).unwrap();
        let old = tokio::task::spawn_blocking(move || read_post(&mut peer));
        let attempt = send();
        tokio::pin!(attempt);
        tokio::select! {
            result = &mut attempt => {
                assert!(result.is_err());
                assert!(old.await.unwrap(), "unwritten request was dropped");
            }
            mut fresh = accept() => {
                let server = tokio::task::spawn_blocking(move || {
                    assert!(read_post(&mut fresh));
                    reply(&mut fresh);
                });
                assert_eq!(attempt.await.unwrap().0, 200);
                server.await.unwrap();
                assert!(!old.await.unwrap(), "request sent on both sockets");
            }
        }
    }

    #[tokio::test]
    async fn lost_post_reply_is_unconfirmed() {
        let listener = std::net::TcpListener::bind(("127.0.0.1", 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        let peer = std::thread::spawn(move || {
            // Read the whole write, then disconnect before acknowledging it.
            let mut socket = BufReader::new(listener.accept().unwrap().0);
            assert!(read_post(&mut socket));
            drop(socket);
            listener
        });
        let result = post(port, "/", serde_json::json!({}), 1000, 64).await;
        assert_eq!(result.unwrap_err(), "unconfirmed HTTP outcome");
        let listener = peer.join().unwrap();
        listener.set_nonblocking(true).unwrap();
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            std::io::ErrorKind::WouldBlock
        );
    }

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
