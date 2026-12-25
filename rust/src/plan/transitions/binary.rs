//! Revision-local codec for resident previews. Slot numbers never escape the
//! instance. All lengths and ordinals are unsigned little endian.
use super::{Candidate, Check, Decision, Event, Kind, Plan, Row, Value};
use crate::plan::runtime::{PREVIEW_VERSION, PreviewLayout, SlotKind};
use crate::plan::{Shape, typescript::MAX_SAFE};

impl Plan {
    /// Compile the admitted shapes to a positional codec description. Null
    /// selects the original JSON transport for unsupported command shapes.
    pub(crate) fn preview_layout(&self) -> Option<PreviewLayout> {
        let fields = |shape: &Shape| -> Option<Vec<(String, SlotKind)>> {
            shape
                .0
                .iter()
                .map(|(name, kind)| {
                    let format = match kind {
                        Kind::Flag => SlotKind::Flag,
                        Kind::Integer => SlotKind::Integer,
                        Kind::Text => SlotKind::Text,
                        Kind::Enum(id) => {
                            let cases = &self.enums[id].cases;
                            u16::try_from(cases.len()).ok()?;
                            SlotKind::Cases(cases.iter().map(|(_, wire)| wire.clone()).collect())
                        }
                        _ => return None,
                    };
                    Some((name.clone(), format))
                })
                .collect()
        };
        u16::try_from(self.state.0.len()).ok()?;
        u16::try_from(self.outcomes.len()).ok()?;
        let mut outcomes = vec![String::new(); self.outcomes.len()];
        for o in self.outcomes.values() {
            outcomes[o.index] = o.wire.clone();
        }
        let event = match &self.outputs {
            // Version 1 has a single positional event shape. Preserve the
            // discriminator and revision of named events via resident JSON.
            Some(spec) => Some(fields(spec.event.as_ref()?)?),
            None => None,
        };
        Some(PreviewLayout {
            version: PREVIEW_VERSION,
            command: fields(&self.command)?,
            state: fields(&self.state)?,
            event,
            outcomes,
            references: self
                .domain
                .as_ref()
                .map(|d| !d.domain.references.is_empty()),
        })
    }

    pub(crate) fn binary_delta(
        &self,
        layout: &PreviewLayout,
        row: &mut Row,
        mut bytes: &[u8],
    ) -> Check<Vec<u8>> {
        let mut values = Vec::with_capacity(layout.command.len());
        for (_, kind) in &layout.command {
            values.push(match kind {
                SlotKind::Integer => {
                    let n = f64::from_le_bytes(take(&mut bytes)?);
                    if n.fract() != 0.0 || n.abs() > MAX_SAFE as f64 {
                        return Err("invalid binary integer".into());
                    }
                    Value::Integer(n as i64)
                }
                SlotKind::Flag => Value::Flag(match take(&mut bytes)? {
                    [0] => false,
                    [1] => true,
                    _ => return Err("invalid binary flag".into()),
                }),
                SlotKind::Cases(tokens) => {
                    let tag = u16::from_le_bytes(take(&mut bytes)?);
                    let wire = tokens.get(tag as usize).ok_or("invalid binary enum")?;
                    Value::Text(wire.clone())
                }
                SlotKind::Text => {
                    let n = u32::from_le_bytes(take(&mut bytes)?) as usize;
                    let (token, tail) = bytes.split_at_checked(n).ok_or("truncated binary text")?;
                    bytes = tail;
                    Value::Text(
                        std::str::from_utf8(token)
                            .map_err(|e| e.to_string())?
                            .to_owned(),
                    )
                }
            });
        }
        if !bytes.is_empty() {
            return Err("trailing binary input".into());
        }
        let cmd =
            match self
                .command
                .validate_row(values, self.validation.as_ref(), Default::default())
            {
                Ok(cmd) => cmd,
                Err(issues) => {
                    let mut out = vec![2];
                    serde_json::to_writer(&mut out, &issues).map_err(|e| e.to_string())?;
                    return Ok(out);
                }
            };
        self.sparse(row, &cmd)?.encode(self, layout)
    }

    fn put(out: &mut Vec<u8>, kind: &SlotKind, value: &Value) -> Check<()> {
        match (kind, value) {
            (SlotKind::Flag, Value::Flag(v)) => out.push(u8::from(*v)),
            (SlotKind::Integer, Value::Integer(v)) if v.unsigned_abs() <= MAX_SAFE => {
                out.extend((*v as f64).to_le_bytes())
            }
            (SlotKind::Text, Value::Text(v)) => text(out, v)?,
            (SlotKind::Cases(tokens), Value::Text(v)) => {
                let tag = tokens
                    .iter()
                    .position(|wire| wire == v)
                    .ok_or("unknown result enum")?;
                short(out, tag)?;
            }
            _ => return Err("incompatible binary value".into()),
        }
        Ok(())
    }
}

fn take<const N: usize>(bytes: &mut &[u8]) -> Check<[u8; N]> {
    let (part, tail) = bytes
        .split_first_chunk::<N>()
        .ok_or("truncated binary command")?;
    *bytes = tail;
    Ok(*part)
}

fn short(out: &mut Vec<u8>, n: usize) -> Check<()> {
    out.extend(
        u16::try_from(n)
            .map_err(|_| "binary count overflow")?
            .to_le_bytes(),
    );
    Ok(())
}

fn text(out: &mut Vec<u8>, s: &str) -> Check<()> {
    out.extend(
        u32::try_from(s.len())
            .map_err(|_| "binary text too large")?
            .to_le_bytes(),
    );
    out.extend_from_slice(s.as_bytes());
    Ok(())
}

impl Decision<'_, Candidate<'_>> {
    fn encode(&self, plan: &Plan, layout: &PreviewLayout) -> Check<Vec<u8>> {
        let mut out = Vec::with_capacity(64);
        out.push(u8::from(self.applied));
        short(&mut out, self.outcome.index)?;
        let changes = self.changes(|slot| slot);
        short(&mut out, changes.len())?;
        for (slot, value) in changes {
            short(&mut out, slot)?;
            Plan::put(&mut out, &layout.state[slot].1, value)?;
        }
        out.extend(
            u32::try_from(self.emissions.len())
                .map_err(|_| "too many emissions")?
                .to_le_bytes(),
        );
        for event in &self.emissions {
            match (event, &layout.event) {
                (Event::Text(Value::Text(s)), None) => text(&mut out, s)?,
                (Event::Record(record), Some(spec)) => {
                    // Bound the decoded event count by the payload even for empty records.
                    if spec.is_empty() {
                        out.push(0);
                    }
                    for (key, kind) in spec {
                        Plan::put(&mut out, kind, &record[key.as_str()])?;
                    }
                }
                _ => return Err("invalid event layout".into()),
            }
        }
        if let Some(domain) = &plan.domain
            && !domain.domain.references.is_empty()
        {
            serde_json::to_writer(&mut out, &domain.addresses(self.after.row))
                .map_err(|e| e.to_string())?;
        }
        Ok(out)
    }
}
