//! Local conformance transport shared by the prototype adapters. Use
//! the system HTTP client without a shell, user config, redirects or proxies.
//! Only a host-supplied loopback port is addressable. No credentials pass here.
use crate::plan::strict::Exact;
use serde_json::Value;
use std::{
    io::{Read, Write},
    process::{Command, Stdio},
};

pub(crate) async fn post(
    port: u16,
    path: &str,
    body: Value,
    timeout_ms: u64,
    limit: u64,
) -> Result<(u16, Value), String> {
    request(port, "POST", path, Some(body), timeout_ms, limit).await
}

/// Issue a bounded request on the same operator-bound loopback transport.
/// Never interpret request paths as curl ranges or expand them in a shell.
pub(crate) async fn request(
    port: u16,
    method: &'static str,
    path: &str,
    body: Option<Value>,
    timeout_ms: u64,
    limit: u64,
) -> Result<(u16, Value), String> {
    let url = format!("http://127.0.0.1:{port}{path}");
    tokio::task::spawn_blocking(move || {
        let failed = || "unconfirmed HTTP outcome".to_owned();
        let mut command = Command::new("curl");
        command
            .env_clear()
            .args([
                "-q",
                "--silent",
                "--globoff",
                "--request",
                method,
                "--noproxy",
                "*",
                "--proto",
                "=http",
                "--max-time",
            ])
            .arg(format!("{}.{:03}", timeout_ms / 1000, timeout_ms % 1000))
            .args([
                "--max-filesize",
                &limit.to_string(),
                "--header",
                "Content-Type: application/json",
                "--write-out",
                "%{http_code}",
                "--url",
                &url,
            ])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null());
        if body.is_some() {
            command.args(["--data-binary", "@-"]);
        }
        let mut child = command.spawn().map_err(|_| failed())?;
        let mut bytes = Vec::new();
        let io = (|| {
            if let Some(body) = body {
                child
                    .stdin
                    .take()
                    .ok_or_else(failed)?
                    .write_all(body.to_string().as_bytes())
                    .map_err(|_| failed())?;
            }
            child
                .stdout
                .take()
                .ok_or_else(failed)?
                .take(limit + 4)
                .read_to_end(&mut bytes)
                .map_err(|_| failed())
        })();
        let status = child.wait().map_err(|_| failed())?;
        let n = io?;
        if !status.success() || n < 3 || n as u64 > limit + 3 {
            return Err(failed());
        }
        let (data, code) = bytes.split_at(n - 3);
        let code = std::str::from_utf8(code)
            .map_err(|_| failed())?
            .parse::<u16>()
            .map_err(|_| failed())?;
        let Exact(reply) = serde_json::from_slice(data).map_err(|_| "invalid HTTP response")?;
        Ok((code, reply))
    })
    .await
    .map_err(|_| "local HTTP client unavailable")?
}
