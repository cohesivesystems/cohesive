//! Local conformance transport shared by the two prototype adapters. Use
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
    let url = format!("http://127.0.0.1:{port}{path}");
    tokio::task::spawn_blocking(move || {
        let failed = || "unconfirmed HTTP outcome".to_owned();
        let mut child = Command::new("curl")
            .env_clear()
            .args([
                "-q",
                "--silent",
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
                "--data-binary",
                "@-",
                "--write-out",
                "%{http_code}",
                "--url",
                &url,
            ])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|_| failed())?;
        let mut bytes = Vec::new();
        let io = (|| {
            child
                .stdin
                .take()
                .ok_or_else(failed)?
                .write_all(body.to_string().as_bytes())
                .map_err(|_| failed())?;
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
