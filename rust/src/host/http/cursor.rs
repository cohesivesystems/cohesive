//! Stateless authenticated positions. The fixed-length payload exposes its
//! ordinal. No secret, query text or argument value travels in the cursor.
use crate::plan::Object;
use cursor_sha2::Sha256;
use hmac::{Hmac, KeyInit, Mac};
use std::fmt::Write;

type Signer = Hmac<Sha256>;

pub(super) struct Cursors(Signer);

fn hex<const N: usize>(value: &str) -> Option<[u8; N]> {
    if value.len() != 2 * N
        || !value
            .bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
    {
        return None;
    }
    let mut bytes = [0; N];
    for (i, byte) in bytes.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&value[2 * i..2 * i + 2], 16).ok()?;
    }
    Some(bytes)
}

impl Cursors {
    pub(super) fn load(revision: &str) -> Result<Self, String> {
        let key = std::env::var("COHESIVE_CURSOR_KEY")
            .ok()
            .and_then(|s| hex::<32>(&s))
            .ok_or("cursor pages require COHESIVE_CURSOR_KEY (32 random bytes in lowercase hex)")?;
        let mut mac = Signer::new_from_slice(&key).map_err(|_| "invalid cursor key")?;
        mac.update(b"cohesive/rooted-page/v1\0");
        mac.update(revision.as_bytes());
        Ok(Self(mac))
    }

    fn sign(&self, args: &Object, position: i64) -> Signer {
        let mut mac = self.0.clone();
        mac.update(&position.to_be_bytes());
        // Bound argument names are canonical. Absence and empty text differ.
        mac.update(&serde_json::to_vec(args).expect("text parameters"));
        mac
    }

    pub(super) fn encode(&self, args: &Object, position: i64) -> String {
        let tag = self.sign(args, position).finalize().into_bytes();
        let mut token = format!("1.{position:016x}.");
        for byte in tag {
            write!(&mut token, "{byte:02x}").expect("write to string");
        }
        token
    }

    pub(super) fn decode(&self, args: &Object, token: &str) -> Option<i64> {
        let (pos, tag) = token.strip_prefix("1.")?.split_once('.')?;
        let position = i64::from_be_bytes(hex(pos)?);
        self.sign(args, position)
            .verify_slice(&hex::<32>(tag)?)
            .ok()?;
        Some(position)
    }
}
