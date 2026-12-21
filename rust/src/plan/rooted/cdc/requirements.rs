//! Recheck subscription demand against one trusted delivery profile. Wire
//! requirements can strengthen the minimum generated from Lean, never erase it.
use super::Check;
use crate::plan::runtime::{
    FeedDelivery, FeedRequirements, RETAINED_DELIVERY, ROOTED_FEED_MINIMUM, SYNC_LIMIT,
};
use std::sync::LazyLock;

// Generated once per SDK revision. Independent readers are validated on
// registration and selected only by exact profile equality.
static RETAINED: LazyLock<Check<FeedDelivery>> = LazyLock::new(|| {
    let delivery: FeedDelivery = serde_json::from_str(RETAINED_DELIVERY)
        .map_err(|_| "invalid generated retained delivery")?;
    delivery.validate()?;
    Ok(delivery)
});

// Lean specializes the channel matcher for ordered pull readers with a
// shared publication checkpoint. Recheck that rule against the registered
// profile here. A compiler report is never trusted as runtime evidence.
static MINIMUM: LazyLock<Check<FeedRequirements>> = LazyLock::new(|| {
    serde_json::from_str(ROOTED_FEED_MINIMUM)
        .map_err(|_| "invalid generated change feed minimum".into())
});

impl FeedDelivery {
    pub(super) fn validate(&self) -> Check<()> {
        if !self.guarantees.is_sorted_by(|a, b| a < b) {
            return Err("feed.invalidEvidence guarantees".into());
        }
        if !(1..=SYNC_LIMIT as u64).contains(&self.max_changes) {
            return Err("feed.invalidEvidence maxChanges".into());
        }
        if self.retention_ms == Some(0) {
            return Err("feed.invalidEvidence retentionMs".into());
        }
        Ok(())
    }
}

impl FeedRequirements {
    pub(crate) fn effective(requested: Option<Self>) -> Check<Self> {
        let mut r = MINIMUM.clone()?;
        if let Some(mut extra) = requested {
            if !(1..=SYNC_LIMIT as u64).contains(&extra.min_page_capacity) {
                return Err(format!(
                    "feed.invalidLimit minPageCapacity expected 1..{SYNC_LIMIT}"
                ));
            }
            if !extra.guarantees.is_sorted_by(|a, b| a < b) {
                // Distinguish duplicate authored facts (even when separated)
                // from distinct facts serialized in the wrong order.
                extra.guarantees.sort_unstable();
                if extra.guarantees.windows(2).any(|pair| pair[0] == pair[1]) {
                    return Err("feed.duplicateGuarantee".into());
                }
                return Err("expected feed guarantees in canonical order".into());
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
        self.check(
            RETAINED.as_ref().map_err(Clone::clone)?,
            &format!("retained catalog {source}"),
        )
    }

    pub(super) fn check(&self, delivery: &FeedDelivery, context: &str) -> Check<()> {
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
