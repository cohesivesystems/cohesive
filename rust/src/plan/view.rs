//! Bind public labels to slots once. A sorted display and any independent
//! collection maps observe the same unmodified query result.
pub(crate) mod grouped;
use super::{
    Check, Kind, Row, Shape, Value,
    codec::{Selector, ViewPolicy},
    expressions::{Field, Read},
    navigation::{Bound, Path, ReadError},
};
use serde_json::{Map, Value as Json};
use std::collections::BTreeSet;

#[derive(PartialEq)]
pub(crate) struct View {
    collection: Path,
    order: Path,
    descending: Option<Path>,
    take: Option<u64>,
    pub(super) items: Columns,
    pub(super) parent: Option<(String, Columns)>,
    max_rows: u64,
    pub(crate) max_bytes: u64,
}

pub(super) type Columns = Vec<(String, Bound)>;

pub(crate) enum Projected {
    Missing,
    TooLarge,
    Body(Json),
}

fn columns(
    shape: &Shape,
    fields: Vec<(String, Selector)>,
    reserved: Option<&str>,
) -> Check<Columns> {
    let mut labels = BTreeSet::new();
    fields
        .into_iter()
        .map(|(label, source)| {
            if label.is_empty() || Some(label.as_str()) == reserved || !labels.insert(label.clone())
            {
                return Err(format!("invalid or duplicate view field '{label}'"));
            }
            let bound = source.bind(shape).map_err(|e| format!("{label}: {e}"))?;
            Ok((label, bound))
        })
        .collect()
}

// The signed integer range belongs to the HTTP profile, including mapped values.
fn scalar(value: &Value) -> Check<Json> {
    if let Value::Integer(n) = value {
        i32::try_from(*n).map_err(|_| "outside view integer range")?;
    }
    serde_json::to_value(value).map_err(|e| e.to_string())
}

fn object(
    fields: &Columns,
    row: &Row,
    remaining: &mut u64,
) -> Result<Map<String, Json>, ReadError> {
    fields
        .iter()
        .map(|(label, source)| {
            let value = source
                .project(row, remaining, scalar)
                .map_err(|e| match e {
                    ReadError::Invalid(msg) => ReadError::Invalid(format!("{label}: {msg}")),
                    ReadError::TooLarge => ReadError::TooLarge,
                })?;
            Ok((label.clone(), value))
        })
        .collect()
}

impl View {
    pub(super) fn prepare(params: &Shape, root: &Shape, policy: ViewPolicy) -> Check<Self> {
        if !matches!(params.0.as_slice(), [(_, Kind::Text)]) {
            return Err("view requires exactly one text parameter".into());
        }
        Self::projector(root, policy)
    }

    pub(super) fn projector(root: &Shape, policy: ViewPolicy) -> Check<Self> {
        if policy.max_rows == 0 || policy.max_bytes == 0 || policy.columns.is_empty() {
            return Err("view requires columns and positive limits".into());
        }
        let (collection, Kind::Collection(items)) = policy.collection.resolve(root)? else {
            return Err("expected view collection".into());
        };
        let (order, Kind::Text) = policy.order_by.resolve(&items)? else {
            return Err("expected text order key".into());
        };
        let descending = policy
            .descending
            .map(|path| {
                let (path, Kind::Integer) = path.resolve(&items)? else {
                    return Err("expected integer priority".to_string());
                };
                Ok(path)
            })
            .transpose()?;
        if policy.take.is_some_and(|n| n == 0 || n > policy.max_rows) {
            return Err("page size must be positive and fit the view limit".into());
        }
        let parent = match policy.parent {
            None => None,
            Some((name, fields)) => {
                if name.is_empty() {
                    return Err("empty view collection label".into());
                }
                let columns = columns(root, fields, Some(&name))?;
                Some((name, columns))
            }
        };
        Ok(Self {
            collection,
            order,
            descending,
            take: policy.take,
            items: columns(&items, policy.columns, None)?,
            parent,
            max_rows: policy.max_rows,
            max_bytes: policy.max_bytes,
        })
    }

    /// External documents must obey the same flat scalar layout and page bound.
    pub(crate) fn publishable(&self) -> bool {
        self.parent.is_none()
            && self.take.is_some()
            && self.items.iter().all(|(_, item)| {
                item.steps.is_empty()
                    && matches!(item.kind, Kind::Text | Kind::Flag | Kind::Integer)
            })
    }

    pub(crate) fn validate_page(&self, page: &Json) -> Check<()> {
        let rows = page.as_array().ok_or("expected published collection")?;
        if rows.len() as u64 > self.take.unwrap_or(self.max_rows)
            || !rows.iter().all(|row| {
                row.as_object().is_some_and(|obj| {
                    obj.len() == self.items.len()
                        && self.items.iter().all(|(name, item)| {
                            let v = &row[name];
                            match item.kind {
                                Kind::Text => v.is_string(),
                                Kind::Flag => v.is_boolean(),
                                Kind::Integer => {
                                    v.as_i64().is_some_and(|n| i32::try_from(n).is_ok())
                                }
                                _ => false,
                            }
                        })
                })
            })
        {
            return Err("published document does not match ordered view".into());
        }
        Ok(())
    }

    pub(crate) fn project(&self, rows: Vec<Row>) -> Check<Projected> {
        let root = match rows.as_slice() {
            [] => return Ok(Projected::Missing),
            [root] => root,
            _ => return Err("view expected at most one root".into()),
        };
        match self.body(root) {
            Ok(value) => Ok(Projected::Body(value)),
            Err(ReadError::TooLarge) => Ok(Projected::TooLarge),
            Err(ReadError::Invalid(reason)) => Err(reason),
        }
    }

    // Keep the source bag intact for other projections. Original positions
    // preserve stable ties even when selection splits a group at the limit.
    fn ordered_indices(&self, items: &[Row], count: usize) -> Vec<usize> {
        let compare = |a: &Row, b: &Row| {
            if let Some(key) = &self.descending {
                let (Value::Integer(x), Value::Integer(y)) = (key.read(a), key.read(b)) else {
                    unreachable!("checked numeric priority")
                };
                if x != y {
                    return y.cmp(x);
                }
            }
            let (Value::Text(a), Value::Text(b)) = (self.order.read(a), self.order.read(b)) else {
                unreachable!("checked text order key")
            };
            super::ordinal(a, b)
        };
        if count == items.len() {
            let mut indices: Vec<_> = (0..count).collect();
            indices.sort_by(|&a, &b| compare(&items[a], &items[b]));
            return indices;
        }
        if items.is_sorted_by(|a, b| compare(a, b).is_le()) {
            return (0..count).collect();
        }
        let mut indices: Vec<_> = (0..items.len()).collect();
        let rank = |&a: &usize, &b: &usize| compare(&items[a], &items[b]).then_with(|| a.cmp(&b));
        indices.select_nth_unstable_by(count, rank);
        indices.truncate(count);
        indices.sort_unstable_by(rank);
        indices
    }

    fn body(&self, root: &Row) -> Result<Json, ReadError> {
        let Value::Records(items) = self.collection.read(root) else {
            return Err(ReadError::Invalid("missing view collection".into()));
        };
        let count = self.take.unwrap_or(u64::MAX).min(items.len() as u64);
        let mut remaining = self
            .max_rows
            .checked_sub(count)
            .ok_or(ReadError::TooLarge)?;
        let ordered = self.ordered_indices(items, count as usize);
        let list = Json::Array(
            ordered
                .into_iter()
                .map(|i| object(&self.items, &items[i], &mut remaining).map(Json::Object))
                .collect::<Result<_, _>>()?,
        );
        Ok(match &self.parent {
            None => list,
            Some((name, fields)) => {
                let mut parent = object(fields, root, &mut remaining)?;
                parent.insert(name.clone(), list);
                Json::Object(parent)
            }
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn bind(policy: Json) -> Check<View> {
        bind_item(policy, false)
    }

    fn bind_item(policy: Json, ranked: bool) -> Check<View> {
        let key = Shape(vec![("key".into(), Kind::Text)]);
        let partner = Shape(vec![("count".into(), Kind::Integer)]);
        let mut item = Shape(vec![
            ("label".into(), Kind::Text),
            ("partner".into(), Kind::Optional(Box::new(partner))),
        ]);
        if ranked {
            item.0.push(("score".into(), Kind::Integer));
        }
        let root = Shape(vec![("items".into(), Kind::Collection(Box::new(item)))]);
        View::prepare(
            &key,
            &root,
            serde_json::from_value(policy).map_err(|e| e.to_string())?,
        )
    }

    fn policy() -> Json {
        json!({"collection":["items"],"orderBy":["label"],"parent":null,
            "columns":[["n",{"steps":[["require",["partner"]]],"leaf":["count"]}]],"maxRows":3,"maxBytes":100})
    }

    #[test]
    fn reject_untrusted_selectors_and_limits_at_load() {
        for (field, bad) in [
            ("collection", json!(["unknown"])),
            ("orderBy", json!(["partner"])),
            ("take", json!(0)),
            ("take", json!(4)),
            ("descending", json!(["label"])),
            ("columns", json!([])),
            ("columns", json!([["n",{"steps":[],"leaf":[]}]])),
            (
                "columns",
                json!([["n",{"steps":[],"leaf":["partner","count"]}]]),
            ),
            (
                "columns",
                json!([["n",{"steps":[["each",["partner"]]],"leaf":["count"]}]]),
            ),
            (
                "columns",
                json!([["n",{"steps":[[{"require":null},["partner"]]],"leaf":["count"]}]]),
            ),
            ("columns", json!([["n",{"steps":[],"leaf":["partner"]}]])),
            (
                "columns",
                json!([["n",{"steps":[["require",["label"]]],"leaf":["count"]}]]),
            ),
            (
                "columns",
                json!([["n",{"steps":[["require",["partner"]]],"leaf":["other"]}]]),
            ),
            (
                "columns",
                json!([["n",{"steps":[],"leaf":["label"]}],["n",{"steps":[],"leaf":["label"]}]]),
            ),
            (
                "parent",
                json!(["items",[["items",{"steps":[],"leaf":["items"]}]]]),
            ),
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
    fn mapping_preserves_input_when_another_projection_sorts_it() {
        let mut spec = policy();
        spec["columns"] = json!([["name",{"steps":[],"leaf":["label"]}]]);
        spec["parent"] = json!(["sorted", [["counts", {
            "steps":[["each",["items"]],["optional",["partner"]]], "leaf":["count"]
        }]]]);
        let input = vec![vec![Value::Records(vec![
            vec![
                Value::Text("z".into()),
                Value::Object(vec![Value::Integer(2)]),
            ],
            vec![Value::Text("a".into()), Value::Absent],
            vec![
                Value::Text("z".into()),
                Value::Object(vec![Value::Integer(2)]),
            ],
        ])]];
        spec["maxRows"] = json!(6);
        let Projected::Body(body) = bind(spec.clone()).unwrap().project(input.clone()).unwrap()
        else {
            panic!("expected a nested object")
        };
        assert_eq!(
            body,
            json!({"counts":[2,null,2], "sorted":[{"name":"a"},{"name":"z"},{"name":"z"}]})
        );
        spec["maxRows"] = json!(5);
        assert!(matches!(
            bind(spec.clone()).unwrap().project(input.clone()),
            Ok(Projected::TooLarge)
        ));
        spec["maxRows"] = json!(6);
        spec["parent"][1][0][1]["steps"][1][0] = json!("require");
        assert!(bind(spec).unwrap().project(input).is_err());
    }

    #[test]
    fn published_pages_validate_external_rows_without_resorting_them() {
        let mut spec = policy();
        spec["columns"] = json!([["name",{"steps":[],"leaf":["label"]}],["priority",{"steps":[],"leaf":["score"]}]]);
        assert!(!bind_item(spec.clone(), true).unwrap().publishable());
        spec["take"] = json!(1);
        let view = bind_item(spec, true).unwrap();
        assert!(view.publishable());
        let row = json!({"name":"x","priority":73});
        for ok in [json!([]), json!([row])] {
            view.validate_page(&ok).unwrap();
        }
        for bad in [
            json!(null),
            json!([row, row]),
            json!([{"name":"x","priority":2147483648_i64}]),
            json!([{"name":"x","priority":false}]),
            json!([{"extra":"x","priority":1}]),
        ] {
            assert!(view.validate_page(&bad).is_err());
        }
    }

    #[test]
    fn numeric_rank_then_ordinal_tie_before_page_limit() {
        let mut spec = policy();
        spec["columns"] = json!([["name",{"steps":[],"leaf":["label"]}]]);
        spec["descending"] = json!(["score"]);
        spec["take"] = json!(2);
        let line =
            |label: &str, n| vec![Value::Text(label.into()), Value::Absent, Value::Integer(n)];
        let items = vec![
            line("a", i64::MIN),
            line("\u{e000}", 4),
            line("𐀀", 4),
            line("z", i64::MAX),
        ];
        let rows = vec![vec![Value::Records(items)]];
        let Projected::Body(body) = bind_item(spec, true).unwrap().project(rows).unwrap() else {
            panic!("expected array")
        };
        assert_eq!(body, json!([{"name":"z"},{"name":"𐀀"}]));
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

    #[test]
    fn bounded_order_matches_stable_sort_for_every_prefix() {
        let labels = ["x", "𐀀", "\u{e000}", "x", "a"];
        let mut spec = policy();
        spec["columns"] = json!([["name",{"steps":[],"leaf":["label"]}]]);
        for scored in [false, true] {
            if scored {
                spec["descending"] = json!(["score"]);
            }
            let view = bind_item(spec.clone(), scored).unwrap();
            let labels_at = |i: usize| labels[(i * 17) % labels.len()];
            let score = |i: usize| {
                if scored {
                    [i64::MAX, 0, i64::MIN][i % 3]
                } else {
                    0
                }
            };
            let mut rows = Vec::new();
            for n in 0..=96 {
                let mut expected: Vec<usize> = (0..n).collect();
                expected.sort_by_key(|&i| {
                    (
                        std::cmp::Reverse(score(i)),
                        labels_at(i).encode_utf16().collect::<Vec<_>>(),
                    )
                });
                for take in 0..=n {
                    assert_eq!(view.ordered_indices(&rows, take), expected[..take]);
                }
                rows.push(vec![
                    Value::Text(labels_at(n).into()),
                    Value::Absent,
                    Value::Integer(score(n)),
                ]);
            }
        }
    }

    #[test]
    #[ignore = "local release benchmark for ordered view projection"]
    fn measure_ordered_projection() {
        use std::{hint::black_box, time::Instant};
        for count in [50, 500, 10_000] {
            let mut spec = policy();
            spec["columns"] = json!([["name",{"steps":[],"leaf":["label"]}]]);
            spec["descending"] = json!(["score"]);
            spec["take"] = json!(50);
            spec["maxRows"] = json!(50);
            let view = bind_item(spec, true).unwrap();
            for sorted in [false, true] {
                let rows = (0..count)
                    .map(|i| {
                        let rank = if sorted { i } else { i * 7919 % count };
                        vec![
                            Value::Text(format!("order-{rank:05}")),
                            Value::Absent,
                            Value::Integer(10000 - rank / 20),
                        ]
                    })
                    .collect();
                let root = vec![Value::Records(rows)];
                let mut samples = [0.; 7];
                let iterations = 100_000 / count;
                for sample in &mut samples {
                    let start = Instant::now();
                    for _ in 0..iterations {
                        black_box(view.body(black_box(&root)).ok().unwrap());
                    }
                    *sample = start.elapsed().as_secs_f64() * 1e6 / iterations as f64;
                }
                samples.sort_by(f64::total_cmp);
                println!("{count} rows, sorted={sorted}: {:.2} us", samples[3]);
            }
        }
    }
}
