//! The accepted edge owns a public reply. Its opaque settlement receipt
//! stays outside the expression layout. The journal retains the full value.
use super::*;
use crate::plan::codec::process::{Outcome, REPLY_DEPTH};
#[cfg(feature = "databases")]
use crate::plan::codec::process::{REPLY_BYTES, REPLY_ROWS};

impl Shape {
    // Keep the original layout and order so selectors and replay agree.
    pub(super) fn validate_reply(&self, depth: usize) -> Check<()> {
        if depth > REPLY_DEPTH || self.0.is_empty() {
            return Err("empty or excessively nested reply shape".into());
        }
        let mut names = BTreeSet::new();
        for (name, kind) in &self.0 {
            if !valid_id(name) || !names.insert(name) {
                return Err("invalid or duplicate reply field".into());
            }
            match kind {
                Kind::Flag | Kind::Integer | Kind::Text => (),
                Kind::Object(s) | Kind::Collection(s) => s.validate_reply(depth + 1)?,
                _ => return Err("unsupported reply field".into()),
            }
        }
        Ok(())
    }

    #[cfg(feature = "databases")]
    fn reply_row(&self, raw: &Json, left: &mut usize) -> Check<Row> {
        let fields = raw
            .as_object()
            .filter(|v| v.len() == self.0.len())
            .ok_or("invalid reply record")?;
        self.0
            .iter()
            .map(|(name, kind)| {
                let value = fields
                    .get(name)
                    .ok_or_else(|| format!("missing reply field {name}"))?;
                match kind {
                    Kind::Object(s) => Ok(Value::Object(s.reply_row(value, left)?)),
                    Kind::Collection(s) => {
                        let rows = value.as_array().ok_or("expected reply collection")?;
                        *left = left
                            .checked_sub(rows.len())
                            .ok_or("reply row budget exceeded")?;
                        rows.iter()
                            .map(|row| s.reply_row(row, left))
                            .collect::<Check<Vec<_>>>()
                            .map(Value::Records)
                    }
                    Kind::Flag | Kind::Text | Kind::Integer
                        if !value.is_array()
                            && !value.is_object()
                            && !value
                                .as_str()
                                .is_some_and(|s| s.len() > REPLY_BYTES || s.contains('\0')) =>
                    {
                        validation::scalar(value.clone(), kind, &Catalog::new())
                            .map_err(|(_, msg)| format!("{name}: {msg}"))
                    }
                    _ => Err("unsupported reply field".into()),
                }
            })
            .collect()
    }

    #[cfg(feature = "databases")]
    pub(crate) fn decode_reply(&self, raw: &Json) -> Check<Value> {
        // Bound traversal by the declared shape before serializing any
        // untrusted container. Reject values PostgreSQL jsonb cannot store.
        let mut left = REPLY_ROWS;
        let row = self.reply_row(raw, &mut left)?;
        let bytes = serde_json::to_vec(raw).map_err(|e| e.to_string())?;
        if bytes.len() > REPLY_BYTES {
            return Err("reply byte budget exceeded".into());
        }
        Ok(Value::Object(row))
    }
}

impl Outcome {
    pub(super) fn reply_slot(&self) -> Check<Option<(&str, Kind)>> {
        match (&self.reply, &self.next.output) {
            (None, None) => Ok(None),
            (Some(shape), Some(binding)) => {
                shape.validate_reply(1)?;
                Ok(Some((&binding.name, Kind::Object(Box::new(shape.clone())))))
            }
            _ => Err("reply requires a typed acceptance binding".into()),
        }
    }
}

impl Environment {
    pub(super) fn accept(&mut self, yes: &Outcome, settled: &str, schema: &Target) -> Check<()> {
        self.bind(settled, &Kind::Text, Some(schema), ())?;
        if let Some((name, kind)) = yes.reply_slot()? {
            self.bind(name, &kind, None, ())?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reply_depth_counts_required_records_and_collection_elements() {
        let mut shape = Shape(vec![("n".into(), Kind::Integer)]);
        for _ in 1..REPLY_DEPTH {
            shape = Shape(vec![("item".into(), Kind::Object(Box::new(shape)))]);
        }
        shape.validate_reply(1).unwrap();
        let too_deep = Shape(vec![("items".into(), Kind::Collection(Box::new(shape)))]);
        assert!(too_deep.validate_reply(1).is_err());
    }

    #[cfg(feature = "databases")]
    #[test]
    fn reply_limits_cover_the_whole_record() {
        use serde_json::json;
        let rows = Kind::Collection(Box::new(Shape(vec![("n".into(), Kind::Integer)])));
        let s = Shape(vec![("a".into(), rows.clone()), ("b".into(), rows)]);
        let mut data = json!({"a":vec![json!({"n":1});REPLY_ROWS],"b":[]});
        s.decode_reply(&data).unwrap();
        data["b"] = json!([{"n":2}]);
        assert!(s.decode_reply(&data).is_err());
        let s = Shape(vec![("a".into(), Kind::Text)]);
        let size = REPLY_BYTES - json!({"a":""}).to_string().len();
        s.decode_reply(&json!({"a":"x".repeat(size)})).unwrap();
        assert!(s.decode_reply(&json!({"a":"x".repeat(size+1)})).is_err());
        assert!(s.decode_reply(&json!({"a":"\0"})).is_err());
    }
}
