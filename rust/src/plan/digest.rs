//! Canonical lowercase hex for the existing artifact and replay formats.
use sha2::{Digest, Sha256};
use std::io::{self, Write};

pub(crate) fn append_hex(out: &mut String, bytes: &[u8]) {
    const HEX: &[u8] = b"0123456789abcdef";
    out.reserve(bytes.len() * 2);
    for &byte in bytes {
        out.push(HEX[usize::from(byte >> 4)] as char);
        out.push(HEX[usize::from(byte & 15)] as char);
    }
}

pub(crate) fn fingerprint(model: &str) -> String {
    Fingerprint::new(model.as_bytes()).finish()
}

/// Stream compact JSON directly into SHA-256. Callers own domain separation,
/// ordering and record boundaries, including any persisted legacy framing.
#[derive(Default)]
pub(crate) struct Fingerprint(Sha256);

impl Fingerprint {
    pub(crate) fn new(prefix: &[u8]) -> Self {
        Self(Sha256::new_with_prefix(prefix))
    }

    pub(crate) fn json(&mut self, value: &impl serde::Serialize) -> Result<(), String> {
        serde_json::to_writer(self, value).map_err(|e| e.to_string())
    }

    pub(crate) fn finish(self) -> String {
        let mut result = String::new();
        append_hex(&mut result, &self.0.finalize());
        result
    }
}

impl Write for Fingerprint {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        self.0.update(buf);
        Ok(buf.len())
    }

    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

#[test]
fn streamed_records_preserve_exact_utf8_and_json_escapes() {
    let mut hash = Fingerprint::new(b"projection:");
    hash.json(&(1, "café")).unwrap();
    hash.json(&(2, "\n")).unwrap();
    let expected = "61c4799ac7cae45e3d725e5616789c862e38ce14009248acaa16ff2260000937";
    assert_eq!(hash.finish(), expected);
    assert_eq!(fingerprint(r#"projection:[1,"café"][2,"\n"]"#), expected);
}
