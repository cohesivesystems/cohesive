//! Recheck subscription demand against one trusted delivery profile. Wire
//! requirements can strengthen the minimum generated from Lean, never erase it.
use super::Check;
use crate::plan::runtime::{
    FeedDelivery, FeedRequirements, RETAINED_DELIVERY, ROOTED_FEED_MINIMUM, SYNC_LIMIT,
};

impl FeedRequirements {
    pub(crate) fn effective(requested: Option<Self>) -> Check<Self> {
        let mut r: Self = serde_json::from_str(ROOTED_FEED_MINIMUM)
            .map_err(|_| "invalid generated change feed minimum")?;
        if let Some(extra) = requested {
            if !(1..=SYNC_LIMIT as u64).contains(&extra.min_page_capacity) {
                return Err(format!(
                    "feed.invalidLimit minPageCapacity expected 1..{SYNC_LIMIT}"
                ));
            }
            if !extra.guarantees.is_sorted_by(|a, b| a < b) {
                return Err("expected distinct feed guarantees in canonical order".into());
            }
            if extra.guarantees.is_empty()
                && extra.min_page_capacity == 1
                && extra.min_retention_ms == 0
            {
                return Err("omit default feed requirements".into());
            }
            r.guarantees.extend(extra.guarantees);
            r.guarantees.sort_unstable();
            r.guarantees.dedup();
            r.min_retention_ms = r.min_retention_ms.max(extra.min_retention_ms);
            r.min_page_capacity = r.min_page_capacity.max(extra.min_page_capacity);
        }
        Ok(r)
    }

    pub(crate) fn check_retained(&self, source: &str) -> Check<()> {
        let delivery = serde_json::from_str(RETAINED_DELIVERY)
            .map_err(|_| "invalid generated retained delivery")?;
        self.check(&delivery, &format!("retained catalog {source}"))
    }

    pub(super) fn check(&self, delivery: &FeedDelivery, context: &str) -> Check<()> {
        if !delivery.guarantees.is_sorted_by(|a, b| a < b) {
            return Err(format!("{context}: feed.invalidEvidence guarantees"));
        }
        if !(1..=SYNC_LIMIT as u64).contains(&delivery.max_changes) {
            return Err(format!("{context}: feed.invalidEvidence maxChanges"));
        }
        if delivery.retention_ms == Some(0) {
            return Err(format!("{context}: feed.invalidEvidence retentionMs"));
        }
        let mut gaps = Vec::new();
        for fact in &self.guarantees {
            if !delivery.guarantees.contains(fact) {
                gaps.push(format!(
                    "feed.guaranteeUnavailable {}",
                    serde_json::json!(fact)
                ));
            }
        }
        for (name, required, available) in [
            (
                "pageCapacity",
                self.min_page_capacity,
                Some(delivery.max_changes),
            ),
            ("retentionMs", self.min_retention_ms, delivery.retention_ms),
        ] {
            if available.unwrap_or_default() < required {
                gaps.push(match available {
                    Some(m) => {
                        format!("feed.limitExceeded {name} required {required}, available {m}")
                    }
                    None => format!("feed.limitUnavailable {name} required {required}"),
                });
            }
        }
        if !gaps.is_empty() {
            return Err(format!("{context}: {}", gaps.join(", ")));
        }
        Ok(())
    }
}
