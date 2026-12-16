//! Bind public labels to slots once. The query owns collection membership
//! and multiplicity. A view only orders and projects its materialized result.
use super::{
    Check, Kind, Row, Shape, Value,
    codec::{ViewPolicy, ViewSource},
};
use serde_json::{Map, Value as Json};
use std::collections::BTreeSet;

pub(crate) struct View {
    collection: String,
    slot: usize,
    order: usize,
    items: Vec<Column>,
    parent: Option<Vec<Column>>,
    max_rows: u64,
    pub(crate) max_bytes: u64,
}

struct Column {
    label: String,
    slot: usize,
    required: Option<usize>,
    kind: Kind,
}

pub(crate) enum Projected {
    Missing,
    TooLarge,
    Body(Json),
}

fn columns(
    shape: &Shape,
    fields: Vec<(String, ViewSource)>,
    reserved: Option<&str>,
) -> Check<Vec<Column>> {
    let mut labels = BTreeSet::new();
    fields
        .into_iter()
        .map(|(label, path)| {
            if label.is_empty() || Some(label.as_str()) == reserved || !labels.insert(label.clone())
            {
                return Err(format!("invalid or duplicate view field '{label}'"));
            }
            let (slot, required, kind) = match &path {
                ViewSource::Field(name) => {
                    let (i, k) = shape.resolve(name)?;
                    (i, None, k)
                }
                ViewSource::Require(join, name) => {
                    let (i, Kind::Optional(child)) = shape.resolve(join)? else {
                        return Err(format!("{label}: expected optional record '{join}'"));
                    };
                    let (j, k) = child.resolve(name)?;
                    (i, Some(j), k)
                }
            };
            kind.scalar()?;
            Ok(Column {
                label,
                slot,
                required,
                kind,
            })
        })
        .collect()
}

// A required join is a read-time assertion, not a filter. Never return a
// partial collection, invent a default or expose a non-i32 JSON number.
fn object(fields: &[Column], row: &Row) -> Check<Map<String, Json>> {
    fields
        .iter()
        .map(|c| {
            let value = match (c.required, &row[c.slot]) {
                (None, v) => v,
                (Some(i), Value::Object(child)) => &child[i],
                _ => return Err(format!("{}: missing required record", c.label)),
            };
            if let Value::Integer(n) = value {
                i32::try_from(*n)
                    .map_err(|_| format!("{}: outside view integer range", c.label))?;
            }
            Ok((
                c.label.clone(),
                serde_json::to_value(value).map_err(|e| e.to_string())?,
            ))
        })
        .collect()
}

impl View {
    pub(super) fn prepare(params: &Shape, root: &Shape, policy: ViewPolicy) -> Check<Self> {
        if !matches!(params.0.as_slice(), [(_, Kind::Text)]) {
            return Err("view requires exactly one text parameter".into());
        }
        if policy.max_rows == 0 || policy.max_bytes == 0 || policy.columns.is_empty() {
            return Err("view requires columns and positive limits".into());
        }
        let (slot, Kind::Collection(items)) = root.resolve(&policy.collection)? else {
            return Err(format!("{}: expected collection", policy.collection));
        };
        let (order, Kind::Text) = items.resolve(&policy.order_by)? else {
            return Err(format!("{}: expected text order key", policy.order_by));
        };
        Ok(Self {
            slot,
            order,
            items: columns(&items, policy.columns, None)?,
            parent: policy
                .parent
                .map(|p| columns(root, p, Some(&policy.collection)))
                .transpose()?,
            collection: policy.collection,
            max_rows: policy.max_rows,
            max_bytes: policy.max_bytes,
        })
    }

    /// Derive the client shape from the same checked slots used for execution.
    pub(super) fn output(&self) -> Kind {
        let shape = |fields: &[Column]| {
            Shape(
                fields
                    .iter()
                    .map(|c| (c.label.clone(), c.kind.clone()))
                    .collect(),
            )
        };
        let list = Kind::Collection(Box::new(shape(&self.items)));
        match &self.parent {
            None => list,
            Some(fields) => {
                let mut parent = shape(fields);
                parent.0.push((self.collection.clone(), list));
                Kind::Object(Box::new(parent))
            }
        }
    }

    pub(crate) fn arguments(&self, key: String) -> Row {
        vec![Value::Text(key)]
    }

    pub(crate) fn project(&self, mut rows: Vec<Row>) -> Check<Projected> {
        let Some(mut root) = rows.pop() else {
            return Ok(Projected::Missing);
        };
        if !rows.is_empty() {
            return Err("view expected at most one root".into());
        }
        let Value::Records(items) = &mut root[self.slot] else {
            return Err("missing view collection".into());
        };
        if items.len() as u64 > self.max_rows {
            return Ok(Projected::TooLarge);
        }
        // Stable for equal keys, including duplicate rows from a bag.
        items.sort_by(|a, b| {
            let (Value::Text(a), Value::Text(b)) = (&a[self.order], &b[self.order]) else {
                unreachable!("checked text order key")
            };
            a.encode_utf16().cmp(b.encode_utf16())
        });
        let list = Json::Array(
            items
                .iter()
                .map(|row| object(&self.items, row).map(Json::Object))
                .collect::<Check<_>>()?,
        );
        Ok(Projected::Body(match &self.parent {
            None => list,
            Some(fields) => {
                let mut parent = object(fields, &root)?;
                parent.insert(self.collection.clone(), list);
                Json::Object(parent)
            }
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn bind(policy: Json) -> Check<View> {
        let key = Shape(vec![("key".into(), Kind::Text)]);
        let partner = Shape(vec![("count".into(), Kind::Integer)]);
        let item = Shape(vec![
            ("label".into(), Kind::Text),
            ("partner".into(), Kind::Optional(Box::new(partner))),
        ]);
        let root = Shape(vec![("items".into(), Kind::Collection(Box::new(item)))]);
        View::prepare(
            &key,
            &root,
            serde_json::from_value(policy).map_err(|e| e.to_string())?,
        )
    }

    fn policy() -> Json {
        json!({"collection":"items","orderBy":"label","parent":null,
            "columns":[["n",{"require":["partner","count"]}]],"maxRows":3,"maxBytes":100})
    }

    #[test]
    fn reject_untrusted_selectors_and_limits_at_load() {
        for (field, bad) in [
            ("collection", json!("unknown")),
            ("orderBy", json!("partner")),
            ("columns", json!([])),
            ("columns", json!([["n",{"field":"partner"}]])),
            ("columns", json!([["n",{"require":["label","count"]}]])),
            ("columns", json!([["n",{"require":["partner","other"]}]])),
            (
                "columns",
                json!([["n",{"field":"label"}],["n",{"field":"label"}]]),
            ),
            ("parent", json!([["items",{"field":"items"}]])),
            ("maxRows", json!(0)),
            ("maxBytes", json!(0)),
        ] {
            let mut forged = policy();
            forged[field] = bad;
            assert!(bind(forged).is_err(), "{field}");
        }
        let mut missing = policy();
        missing.as_object_mut().unwrap().remove("parent");
        assert!(bind(missing).is_err());
    }

    #[test]
    fn project_a_stable_bag_or_fail_the_whole_read() {
        let view = bind(policy()).unwrap();
        let line = |label: &str, n| {
            vec![
                Value::Text(label.into()),
                Value::Object(vec![Value::Integer(n)]),
            ]
        };
        let root = |rows| vec![Value::Records(rows)];
        assert!(matches!(view.project(vec![]), Ok(Projected::Missing)));
        assert!(view.project(vec![root(vec![]), root(vec![])]).is_err());
        let rows = vec![line("\u{e000}", 1), line("𐀀", 3), line("𐀀", 2)];
        let Projected::Body(body) = view.project(vec![root(rows)]).unwrap() else {
            panic!("expected array")
        };
        assert_eq!(body, json!([{"n":3},{"n":2},{"n":1}]));
        assert!(matches!(
            view.project(vec![root(vec![line("a", 1); 4])]),
            Ok(Projected::TooLarge)
        ));
        for bad in [
            vec![Value::Text("b".into()), Value::Absent],
            line("b", 1 << 32),
        ] {
            assert!(view.project(vec![root(vec![line("a", 1), bad])]).is_err());
        }
    }
}
