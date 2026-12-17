//! Execute the admitted Lean component list without parsing user keys.
//! Scope is trusted deployment data. The physical route never replaces
//! logical identity, receipt identity, or the subject lock.
use super::{PostgresApplication, infra::Component};

pub(super) fn components<'a>(plan: &'a [Component], scope: &'a str, key: &'a str) -> Vec<&'a str> {
    plan.iter()
        .map(|part| match part {
            Component::Scope => scope,
            Component::Identity => key,
            Component::Fixed(value) => value,
        })
        .collect()
}

impl PostgresApplication {
    /// PostgreSQL stores an ordered text array. The implicit coordinator
    /// placement follows the same scope convention as the Lean planner.
    pub(super) fn route<'a>(&'a self, root: &str, key: &'a str) -> Vec<&'a str> {
        let plan = self
            .partitions
            .get(root)
            .map_or(&[Component::Scope][..], Vec::as_slice);
        components(plan, self.partition(), key)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn composite_keys_preserve_order_and_opaque_identity() {
        use Component::*;
        let plan = [Fixed("zone".into()), Scope, Identity];
        assert_eq!(
            components(&plan, "local", "Café 1"),
            ["zone", "local", "Café 1"]
        );
        assert_ne!(components(&plan, "a-b", "c"), components(&plan, "a", "b-c"));
        assert_eq!(components(&[Identity], "local", "sku"), ["sku"]);
    }
}
