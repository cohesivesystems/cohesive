//! Check the provider's single JSON column against the admitted result.
//! An ordinary statement yields one record per row. A group statement
//! returns exactly one complete result, including named semantic failures.
use super::*;
use crate::plan::validation::scalar;

const INVALID: &str = "database result does not match the query contract";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
enum Envelope {
    Rows(Vec<Json>),
    Error(Failure),
}

#[derive(Deserialize)]
#[serde(untagged, deny_unknown_fields)]
enum Failure {
    Semantic(eval::Failure),
    Limit {
        #[serde(rename = "workLimit")]
        limit: usize,
    },
}

pub(super) struct Results<'a> {
    shape: &'a Shape,
    enums: &'a Catalog,
    aggregate_limit: Option<usize>,
    bytes: usize,
    rows: usize,
    output: Vec<Json>,
    envelope: Option<Json>,
}

impl<'a> Results<'a> {
    pub fn new(
        shape: &'a Shape,
        enums: &'a Catalog,
        limit: Option<usize>,
        policy: &QueryLimits,
    ) -> Self {
        Self {
            shape,
            enums,
            aggregate_limit: limit,
            bytes: policy.max_bytes,
            rows: policy.max_rows,
            output: vec![],
            envelope: None,
        }
    }

    pub fn accept(&mut self, raw: &[u8]) -> Check<()> {
        self.bytes = self
            .bytes
            .checked_sub(raw.len())
            .ok_or("database result byte limit exceeded")?;
        if let Some(limit) = self.aggregate_limit {
            if self.envelope.is_some() {
                return Err(INVALID.into());
            }
            let data: Envelope = serde_json::from_slice(raw).map_err(|_| INVALID)?;
            self.envelope = Some(match data {
                Envelope::Rows(rows) => {
                    for row in &rows {
                        self.check_row(row, self.shape)?;
                    }
                    Json::Object(Object::from_iter([("rows".into(), Json::Array(rows))]))
                }
                Envelope::Error(Failure::Semantic(e)) => json!({"error":e}),
                Envelope::Error(Failure::Limit { limit: value }) if value == limit => {
                    json!({"error":{"workLimit":limit}})
                }
                _ => return Err(INVALID.into()),
            });
        } else {
            let row: Json = serde_json::from_slice(raw).map_err(|_| INVALID)?;
            self.check_row(&row, self.shape)?;
            self.output.push(row);
        }
        Ok(())
    }

    // Charge both top-level rows and collected rows. A matched optional
    // record is a field in its owner, already covered by the byte budget.
    fn check_row(&mut self, value: &Json, shape: &Shape) -> Check<()> {
        self.rows = self
            .rows
            .checked_sub(1)
            .ok_or("database result row limit exceeded")?;
        self.check_fields(value, shape)
    }

    fn check_fields(&mut self, value: &Json, shape: &Shape) -> Check<()> {
        let obj = value
            .as_object()
            .filter(|o| o.len() == shape.0.len())
            .ok_or(INVALID)?;
        for (name, k) in &shape.0 {
            let v = obj.get(name).ok_or(INVALID)?;
            match k {
                Kind::Optional(_) if v.is_null() => (),
                Kind::Optional(s) | Kind::Object(s) => self.check_fields(v, s)?,
                Kind::Collection(s) => {
                    for item in v.as_array().ok_or(INVALID)? {
                        self.check_row(item, s)?
                    }
                }
                _ => {
                    scalar(v.clone(), k, self.enums).map_err(|_| INVALID)?;
                }
            }
        }
        Ok(())
    }

    pub fn finish(self) -> Check<Json> {
        if self.aggregate_limit.is_some() {
            self.envelope.ok_or_else(|| INVALID.into())
        } else {
            Ok(Json::Object(Object::from_iter([(
                "rows".into(),
                Json::Array(self.output),
            )])))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_nested_rows_and_envelope_cardinality() {
        let stock = Shape(vec![("available".into(), Kind::Integer)]);
        let line = Shape(vec![("stock".into(), Kind::Optional(Box::new(stock)))]);
        let result = Shape(vec![("lines".into(), Kind::Collection(Box::new(line)))]);
        let enums = Catalog::new();
        let policy = QueryLimits {
            max_rows: 3,
            ..Default::default()
        };
        let new = || Results::new(&result, &enums, Some(9), &policy);
        let valid = br#"{"rows":[{"lines":[{"stock":null},{"stock":{"available":0}}]}]}"#;
        assert!(new().finish().is_err());
        let mut result = new();
        result.accept(valid).unwrap();
        assert_eq!(
            result.finish().unwrap(),
            serde_json::from_slice::<Json>(valid).unwrap()
        );
        let mut duplicate = new();
        duplicate.accept(valid).unwrap();
        assert!(duplicate.accept(valid).is_err());
        for invalid in [
            r#"{"rows":[],"error":{"empty":"x"}}"#,
            r#"{"rows":[{"lines":[{"stock":{"available":false}}]}]}"#,
            r#"{"rows":[{"lines":[{"stock":null,"extra":1}]}]}"#,
            r#"{"rows":[{"lines":[{}]}]}"#,
            r#"{"rows":[{"lines":[{"stock":null},{"stock":null},{"stock":null}]}]}"#,
            r#"{"error":{"workLimit":10}}"#,
            r#"{"error":{"workLimit":9,"extra":1}}"#,
            r#"{"error":{"runtime":"external"}}"#,
        ] {
            assert!(new().accept(invalid.as_bytes()).is_err(), "{invalid}");
        }
    }

    #[test]
    fn row_stream_charges_every_byte_before_publishing() {
        let shape = Shape(vec![]);
        let enums = Catalog::new();
        let policy = QueryLimits {
            max_bytes: 4,
            ..Default::default()
        };
        let mut result = Results::new(&shape, &enums, None, &policy);
        result.accept(b"{}").unwrap();
        result.accept(b"{}").unwrap();
        assert!(result.accept(b"{}").unwrap_err().contains("byte limit"));
    }
}
