//! In-process qualification of a mixed placement. The supplied snapshot
//! stands in for two adapters. Only projected cells reach the local join.
//! Transport counters describe this fixture protocol, never a live provider.
use super::{
    eval::{Failure, charge},
    placement::{Limits, Strategy},
    *,
};
use serde::Serialize;
use std::collections::HashMap;

pub(super) struct Batch {
    pub limits: Limits,
    pub max_key_bytes: usize,
    pub left: BTreeSet<usize>,
    pub right: BTreeSet<usize>,
    pub left_key: usize,
    pub right_key: usize,
    pub source: usize,
}

#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
struct Observed {
    rows: usize,
    bytes: usize,
    distinct_keys: usize,
    round_trips: usize,
    fan_out: usize,
    output_rows: usize,
    work: usize,
}

impl Observed {
    // Charge compact positional JSON for each row and outbound key batch.
    // Refuse the whole request before adding a value to the receiving buffer.
    fn account(&mut self, payload: &[&Value], limits: &Limits) -> Result<(), Failure> {
        let n = serde_json::to_vec(payload)
            .expect("admitted scalar cells")
            .len();
        if n > limits.bytes - self.bytes {
            return Err("transfer byte limit exceeded".to_owned().into());
        }
        self.bytes += n;
        Ok(())
    }

    fn transfer(
        &mut self,
        row: &Row,
        slots: &BTreeSet<usize>,
        limits: &Limits,
    ) -> Result<Row, Failure> {
        if self.rows >= limits.rows {
            return Err("transfer row limit exceeded".to_owned().into());
        }
        self.account(&slots.iter().map(|&i| &row[i]).collect::<Vec<_>>(), limits)?;
        self.rows += 1;
        // Preserve prepared slot numbers without carrying unauthorized values.
        let mut projected = vec![Value::Invalid; row.len()];
        for &i in slots {
            projected[i] = row[i].clone()
        }
        Ok(projected)
    }
}

impl Batch {
    fn run(
        &self,
        plan: &Prepared,
        tables: &[Vec<Row>],
        args: &Row,
        seen: &mut Observed,
    ) -> Result<Vec<Row>, Failure> {
        let Node::LeftJoin(_, left, ..) = plan else {
            unreachable!("batch lowering")
        };
        let mut remaining = QueryPlan::WORK_LIMIT;
        let limits = &self.limits;
        seen.round_trips = 1;
        let mut rows = Vec::new();
        for row in left.evaluate(tables, args, &mut remaining)? {
            rows.push(seen.transfer(&row, &self.left, limits)?);
        }

        // First-occurrence order makes both transport and failure deterministic.
        let mut matches = HashMap::new();
        let mut keys = Vec::new();
        for row in &rows {
            let key = &row[self.left_key];
            let Value::Text(text) = key else {
                unreachable!("admitted text key")
            };
            if text.len() > self.max_key_bytes {
                return Err("lookup key byte limit exceeded".to_owned().into());
            }
            if matches.insert(key, Vec::new()).is_none() {
                keys.push(key)
            }
        }
        seen.distinct_keys = keys.len();
        if keys.len().div_ceil(limits.batch_size) >= limits.round_trips {
            return Err("round trip limit exceeded".to_owned().into());
        }
        // Build a fixture index once. Only requested keys can produce rows.
        let mut index: HashMap<&Value, Vec<&Row>> = HashMap::new();
        if !keys.is_empty() {
            charge(&mut remaining, tables[self.source].len())?;
            for y in &tables[self.source] {
                let key = &y[self.right_key];
                if matches.contains_key(key) {
                    index.entry(key).or_default().push(y)
                }
            }
        }
        for batch in keys.chunks(limits.batch_size) {
            seen.account(batch, limits)?;
            seen.round_trips += 1;
            for &key in batch {
                if let Some(values) = index.remove(key) {
                    if values.len() > limits.fan_out {
                        return Err("fan out limit exceeded".to_owned().into());
                    }
                    seen.fan_out = seen.fan_out.max(values.len());
                    let bucket = matches.get_mut(key).expect("requested key");
                    for y in values {
                        bucket.push(seen.transfer(y, &self.right, limits)?)
                    }
                }
            }
        }
        let mut output = Vec::new();
        for x in &rows {
            let bucket = &matches[&x[self.left_key]];
            charge(&mut remaining, bucket.len())?;
            if bucket.len().max(1) > limits.output_rows - output.len() {
                return Err("output row limit exceeded".to_owned().into());
            }
            plan.join_row(x, bucket, &mut output)?;
        }
        seen.output_rows = output.len();
        seen.work = QueryPlan::WORK_LIMIT - remaining;
        Ok(output)
    }
}

impl PhysicalPlan<'_> {
    /// Simulate the projected split on a caller-owned snapshot. Check the
    /// expected physical fingerprint before decoding rows. Live database
    /// statements are deliberately never redirected to this fixture executor.
    pub fn simulator(&self, pin: &str) -> Check<impl Fn(&str, &[u8]) -> Check<Json> + '_> {
        if pin != self.fingerprint() {
            return Err("stale physical plan".into());
        }
        let Strategy::Split(batch) = &self.strategy else {
            return Err("simulation requires an admitted mixed plan".into());
        };
        Ok(move |partition: &str, request: &[u8]| {
            let (args, tables) = self.query.snapshot(partition, request)?;
            let mut observed = Observed::default();
            let result =
                self.query
                    .output(batch.run(&self.query.plan, &tables, &args, &mut observed))?;
            Ok(json!({"physical":self.fingerprint(),"fixture":observed,"result":result}))
        })
    }
}
