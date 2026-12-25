//! Window arithmetic and a standalone reference driver. The durable adapter
//! uses these same boundaries with indexed cells and retained receipts.
use super::*;
use crate::plan::codec::{Tumbling, WindowResult, WindowUpdate};
use std::collections::BTreeMap;

pub(super) struct Clock {
    pub(super) policy: Tumbling,
    field: usize,
}

/// The start identifies a bucket within one immutable definition. Expiry
/// includes the grace interval and is never used to order deliveries.
#[derive(Clone, Copy)]
pub(crate) struct Window {
    pub(crate) start: i64,
    pub(crate) expiry: i64,
}

impl Clock {
    pub(super) fn bind(policy: Tumbling, input: &Shape) -> Check<Self> {
        let (field, kind) = input.resolve(&policy.event_time)?;
        crate::plan::expect(kind, Kind::Integer)?;
        if policy.width_ms == 0
            || policy
                .width_ms
                .checked_add(policy.allowed_lateness_ms)
                .is_none_or(|sum| sum > i64::MAX as u64)
        {
            return Err("invalid event-time window width or lateness".into());
        }
        Ok(Self { policy, field })
    }

    fn lifetime(&self) -> i64 {
        (self.policy.width_ms + self.policy.allowed_lateness_ms) as i64
    }

    fn assign(&self, input: &Row) -> Check<Window> {
        let crate::plan::Value::Integer(time) = input[self.field] else {
            return Err("expected integer event time".into());
        };
        if time < 0 {
            return Err("negative event time".into());
        }
        let width = self.policy.width_ms as i64;
        let start = time - time % width;
        let expiry = start
            .checked_add(self.lifetime())
            .ok_or("event-time window expiry overflow")?;
        Ok(Window { start, expiry })
    }
}

impl Window {
    pub(crate) fn closed(self, watermark: i64) -> bool {
        self.expiry <= watermark
    }
}

pub(crate) fn check_watermark(previous: i64, next: i64) -> Check<()> {
    if previous < 0 || next < previous {
        return Err("invalid or regressing watermark".into());
    }
    Ok(())
}

impl ComputationPlan {
    pub(super) fn clock(&self) -> Option<&Clock> {
        self.scan.as_ref()?.clock.as_ref()
    }

    pub(in crate::plan) fn window(&self, input: &Row) -> Check<Option<Window>> {
        self.clock().map(|c| c.assign(input)).transpose()
    }

    /// Last start eligible for retirement. A negative cutoff closes nothing.
    #[cfg(feature = "databases")]
    pub(in crate::plan) fn closed_through(&self, watermark: i64) -> Check<i64> {
        let clock = self.clock().ok_or("flow has no event-time windows")?;
        Ok(watermark - clock.lifetime())
    }

    /// Replay a bounded JSON array of distinct inputs and explicit watermark
    /// advances from empty state. Returns one progress observation per update.
    /// Inputs are folded in supplied order, including out-of-order event times.
    /// # Errors
    /// Reject malformed input, unsupported profiles, regressing watermarks,
    /// and arithmetic outside the signed 64-bit millisecond or state domains.
    pub fn timeline(&self, bytes: &[u8]) -> Check<Json> {
        if self.clock().is_none() {
            return Err("timeline requires a windowed computation".into());
        }
        if bytes.len() > FRAME_LIMIT {
            return Err("oversize timeline".into());
        }
        let strict::Exact(value) = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
        let updates: Vec<WindowUpdate> =
            serde_json::from_value(value).map_err(|e| e.to_string())?;
        let mut cells = BTreeMap::<(i64, String), ScanCheckpoint>::new();
        let mut watermark = 0;
        let mut results = Vec::with_capacity(updates.len());
        for update in updates {
            let mut result = WindowResult {
                watermark_ms: watermark as u64,
                start_ms: None,
                active: 0,
                evicted: 0,
                late: false,
                output: None,
            };
            match update {
                WindowUpdate::WatermarkMs(ms) => {
                    let next = i64::try_from(ms).map_err(|_| "watermark outside i64")?;
                    check_watermark(watermark, next)?;
                    watermark = next;
                    result.watermark_ms = ms;
                    while cells
                        .first_key_value()
                        .is_some_and(|((expiry, _), _)| *expiry <= watermark)
                    {
                        cells.pop_first();
                        result.evicted += 1;
                    }
                }
                WindowUpdate::Input(fields) => {
                    let row = self.input.read(fields, &self.enums)?;
                    let window = self.window(&row)?.ok_or("missing scan window")?;
                    result.start_ms = Some(window.start as u64);
                    result.late = window.closed(watermark);
                    if !result.late {
                        let key = self.cell(&row)?.ok_or("missing scan key")?.to_owned();
                        let slot = (window.expiry, key);
                        let (saved, output) =
                            self.advance(&row, cells.remove(&slot), Some(window))?;
                        cells.insert(slot, saved);
                        result.output = output.map(|r| object(&self.output, &r));
                    }
                }
            }
            result.active = cells.len() as u64;
            results.push(result);
        }
        Ok(json!(results))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn cases() -> impl Iterator<Item = Json> {
        include_str!("../window_vectors.jsonl")
            .lines()
            .map(|s| serde_json::from_str(s).unwrap())
    }

    fn load(definition: &Json) -> Check<ComputationPlan> {
        ComputationPlan::load(crate::package(&definition.to_string())?.as_bytes())
    }

    #[test]
    fn timeline_matches_lean_at_each_boundary() {
        for case in cases() {
            let plan = load(&case["definition"]).unwrap();
            assert_eq!(
                plan.explain()["scan"]["window"],
                case["definition"]["scan"]["window"]
            );
            assert_eq!(
                plan.timeline(case["timeline"].to_string().as_bytes())
                    .unwrap(),
                case["expected"]
            );
            assert!(
                plan.step(br#"{"input":{"sku":"A","quantity":1,"occurredMs":0}}"#)
                    .is_err()
            );
        }
    }

    #[test]
    fn invalid_clocks_and_cross_window_restore_fail_closed() {
        let model = cases().next().unwrap()["definition"].take();
        for (path, value) in [
            ("/profile", json!(KEYED_PROFILE)),
            ("/scan/window/eventTime", json!("sku")),
            ("/scan/window/widthMs", json!(0)),
            ("/scan/window/allowedLatenessMs", json!(i64::MAX)),
            ("/scan/window", Json::Null),
        ] {
            let mut bad = model.clone();
            *bad.pointer_mut(path).unwrap() = value;
            assert!(load(&bad).is_err(), "{path}");
        }
        let plan = load(&model).unwrap();
        for invalid in [
            json!([{"watermarkMs":2},{"watermarkMs":1}]),
            json!([{"watermarkMs":u64::MAX}]),
            json!([{"watermarkMs":-1}]),
            json!([{"input":{"sku":"A","quantity":1,"occurredMs":-1}}]),
            json!([{"input":{"sku":"A","quantity":1,"occurredMs":i64::MAX}}]),
            json!([{"watermarkMs":1,"input":{"sku":"A","quantity":1,"occurredMs":0}}]),
        ] {
            assert!(
                plan.timeline(invalid.to_string().as_bytes()).is_err(),
                "{invalid}"
            );
        }
        let mut input = vec![
            crate::plan::Value::Text("A".into()),
            crate::plan::Value::Integer(1),
            crate::plan::Value::Integer(0),
        ];
        let (saved, _) = plan
            .advance(&input, None, plan.window(&input).unwrap())
            .unwrap();
        input[2] = crate::plan::Value::Integer(60000);
        assert!(
            plan.advance(&input, Some(saved), plan.window(&input).unwrap())
                .is_err()
        );
    }
}
