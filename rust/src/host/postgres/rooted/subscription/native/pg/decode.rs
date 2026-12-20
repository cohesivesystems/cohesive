//! One complete, non-streamed transaction from the admitted single table.
//! <https://www.postgresql.org/docs/17/protocol-logicalrep-message-formats.html>
use super::{Feed, Json, Result, RootedChange, SYNC_LIMIT};

struct Read<'a>(&'a [u8]);
impl<'a> Read<'a> {
    fn bytes(&mut self, n: usize) -> Result<&'a [u8]> {
        let (value, rest) = self
            .0
            .split_at_checked(n)
            .ok_or("truncated pgoutput message")?;
        self.0 = rest;
        Ok(value)
    }
    fn byte(&mut self) -> Result<u8> {
        Ok(self.bytes(1)?[0])
    }
    fn number<const N: usize>(&mut self) -> Result<[u8; N]> {
        self.bytes(N)?
            .try_into()
            .map_err(|_| "truncated pgoutput number".into())
    }
    fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_be_bytes(self.number()?))
    }
    fn lsn(&mut self) -> Result<u64> {
        Ok(u64::from_be_bytes(self.number()?))
    }
    fn count(&mut self) -> Result<usize> {
        Ok(u16::from_be_bytes(self.number()?) as usize)
    }
    fn name(&mut self) -> Result<&'a [u8]> {
        let n = self
            .0
            .iter()
            .position(|b| *b == 0)
            .ok_or("unterminated pgoutput name")?;
        Ok(&self.bytes(n + 1)?[..n])
    }
    fn row(&mut self, fields: &[(&str, &str, u32)], before: Option<&Json>) -> Result<Json> {
        if self.count()? != fields.len() {
            return Err("pgoutput tuple layout changed".into());
        }
        let mut row = serde_json::Map::new();
        for &(logical, _, oid) in fields {
            let value = match self.byte()? {
                b't' => {
                    let n = self.u32()? as usize;
                    let text = std::str::from_utf8(self.bytes(n)?)
                        .map_err(|_| "invalid pgoutput UTF-8")?;
                    match oid {
                        25 | 1043 => Json::String(text.to_owned()),
                        20 | 23 => text
                            .parse::<i64>()
                            .map_err(|_| "invalid pgoutput integer")?
                            .into(),
                        16 if matches!(text, "t" | "f") => Json::Bool(text == "t"),
                        _ => return Err("unsupported pgoutput scalar".into()),
                    }
                }
                // A toasted value may be omitted only when the original is known.
                b'u' => before
                    .and_then(|v| v.get(logical))
                    .cloned()
                    .ok_or("missing pgoutput TOAST image")?,
                _ => return Err("missing or binary pgoutput image".into()),
            };
            row.insert(logical.to_owned(), value);
        }
        Ok(Json::Object(row))
    }
}

pub(super) fn transaction(
    records: &[Option<Vec<u8>>],
    feed: &Feed,
    oid: u32,
    fields: &[(&str, &str, u32)],
) -> Result<(Vec<RootedChange>, String)> {
    let mut changes = vec![];
    let mut begin = None;
    let mut relation = false;
    for (i, record) in records.iter().enumerate() {
        let mut r = Read(record.as_deref().ok_or("pgoutput message too large")?);
        match r.byte()? {
            b'B' if i == 0 => {
                begin = Some(r.lsn()?);
                r.bytes(12)?;
            }
            b'R' if begin.is_some() => {
                if r.u32()? != oid
                    || r.name()? != b"public"
                    || r.name()? != feed.table.as_bytes()
                    || r.byte()? != b'f'
                    || r.count()? != fields.len()
                {
                    return Err("pgoutput relation changed".into());
                }
                for &(_, name, ty) in fields {
                    r.byte()?;
                    if r.name()? != name.as_bytes() || r.u32()? != ty {
                        return Err("pgoutput column changed".into());
                    }
                    r.bytes(4)?;
                }
                relation = true;
            }
            tag @ (b'I' | b'D' | b'U') if relation => {
                if changes.len() >= SYNC_LIMIT {
                    return Err("pgoutput transaction too large".into());
                }
                if r.u32()? != oid {
                    return Err("unexpected pgoutput relation".into());
                }
                let before = if tag != b'I' {
                    if r.byte()? != b'O' {
                        return Err("required pgoutput before image missing".into());
                    }
                    Some(r.row(fields, None)?)
                } else {
                    None
                };
                let after = if tag != b'D' {
                    if r.byte()? != b'N' {
                        return Err("required pgoutput after image missing".into());
                    }
                    Some(r.row(fields, before.as_ref())?)
                } else {
                    None
                };
                changes.push(RootedChange {
                    input: feed.input.clone(),
                    before,
                    after,
                });
            }
            b'C' if i + 1 == records.len() && !changes.is_empty() => {
                if r.byte()? != 0 || Some(r.lsn()?) != begin {
                    return Err("pgoutput commit mismatch".into());
                }
                let end = r.lsn()?;
                r.bytes(8)?;
                if r.0.is_empty() && Some(end) > begin {
                    return Ok((changes, format!("{:X}/{:X}", end >> 32, end as u32)));
                }
                return Err("invalid pgoutput commit".into());
            }
            b'T' => return Err("pgoutput truncate requires rebuild".into()),
            _ => return Err("unsupported or out-of-order pgoutput message".into()),
        }
        if !r.0.is_empty() {
            return Err("trailing pgoutput bytes".into());
        }
    }
    Err("incomplete pgoutput transaction".into())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::rooted::cdc::Adapter;

    #[test]
    fn tuple_requires_complete_images_and_known_toast_values() {
        let fields = &[("id", "id", 25)];
        for bytes in [
            &b"\0\x01t\0\0\0\x02x"[..],
            b"\0\x01n",
            b"\0\x01u",
            b"\0\x01t\0\0\0\x01\xff",
            b"\0\0",
        ] {
            assert!(Read(bytes).row(fields, None).is_err());
        }
        let before = serde_json::json!({"id":"original"});
        assert_eq!(Read(b"\0\x01u").row(fields, Some(&before)).unwrap(), before);
    }

    #[test]
    fn transaction_requires_matching_commit_and_exhaustive_decode() {
        let feed = Feed {
            id: "load-events".into(),
            input: "loads".into(),
            domain: "ops".into(),
            table: "loads".into(),
            adapter: Adapter::Pgoutput {
                publication: "loads_pub".into(),
                slot: "loads_search".into(),
                scan: String::new(),
                fields: vec![],
            },
        };
        let decode =
            |messages: &[Option<Vec<u8>>]| transaction(messages, &feed, 1, &[("id", "id", 25)]);
        let mut begin = vec![0; 21];
        begin[0] = b'B';
        begin[8] = 10;
        let mut commit = vec![0; 26];
        commit[0] = b'C';
        commit[9] = 10;
        commit[17] = 42;
        let mut messages = [
            Some(begin),
            Some(b"R\0\0\0\x01public\0loads\0f\0\x01\x01id\0\0\0\0\x19\xff\xff\xff\xff".to_vec()),
            Some(b"I\0\0\0\x01N\0\x01t\0\0\0\x01x".to_vec()),
            Some(commit),
        ];
        let (changes, token) = decode(&messages).unwrap();
        assert_eq!(token, "0/2A");
        assert_eq!(changes[0].after, Some(serde_json::json!({"id":"x"})));
        for len in 0..messages.len() {
            assert!(decode(&messages[..len]).is_err());
        }
        messages[3].as_mut().unwrap()[9] = 9;
        assert!(decode(&messages).is_err());
        messages[3].as_mut().unwrap()[9] = 10;
        messages[2].as_mut().unwrap().push(0);
        assert!(decode(&messages).is_err());
        messages[2] = Some(vec![b'T']);
        assert!(decode(&messages).unwrap_err().contains("truncate"));
    }
}
