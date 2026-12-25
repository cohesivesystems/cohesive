//! Trusted offline binding evidence. A source reader can answer a batch
//! without being able to compile a statement. Keep those contracts distinct.
use super::{
    access::{Input, Lookup},
    placement::{Admission, RejectionCode, Stage, reject},
    sql::Dialect,
    *,
};
pub(super) use crate::plan::codec::placement::Binding;
use crate::plan::codec::placement::{Adapter, Guarantee, Method, Reader, Table};

impl Adapter {
    /// Binding order cannot change a pin. Keep duplicate fields so the
    /// dialect can still diagnose ambiguous mappings at the exact scan.
    pub(super) fn normalize(&mut self) {
        match self {
            Self::Postgres16OrderedV2(t) | Self::SqliteOrderedV1(t) => {
                t.columns.sort_by(|a, b| a.field.cmp(&b.field));
            }
            Self::PartitionBatchV2(_) => {}
        }
    }

    pub(super) fn native(&self) -> Option<(Dialect, &Table)> {
        match self {
            Self::Postgres16OrderedV2(t) => Some((Dialect::Postgres, t)),
            Self::SqliteOrderedV1(t) => Some((Dialect::Sqlite, t)),
            Self::PartitionBatchV2(_) => None,
        }
    }

    pub(super) fn methods(&self) -> Vec<Method> {
        if let Some((_, table)) = self.native() {
            let mut methods = vec![
                Method::ScopedLookup,
                Method::OrderedLeftJoin,
                Method::ScopedAggregate,
                Method::AggregateJoin,
                Method::CorrelatedAggregate,
            ];
            if table.page_access.is_some() {
                methods.push(Method::OrderedPage);
            }
            methods
        } else {
            vec![Method::PartitionBatch]
        }
    }

    pub(super) fn reader(&self) -> Option<&Reader> {
        if let Self::PartitionBatchV2(reader) = self {
            Some(reader)
        } else {
            None
        }
    }

    /// Only instances of the same versioned compiler can share one statement.
    pub(super) fn can_join(&self, other: &Self) -> bool {
        self.native().is_some() && std::mem::discriminant(self) == std::mem::discriminant(other)
    }

    pub(super) fn compile(
        &self,
        plan: &Lookup<'_>,
        transfer: Option<(&BTreeSet<usize>, usize)>,
    ) -> Admission<(Dialect, Stage)> {
        let (dialect, table) = self.native().ok_or_else(|| {
            reject(
                RejectionCode::NativeUnavailable,
                &plan.left.node,
                "a batch reader cannot compile a statement",
            )
        })?;
        Ok((dialect, dialect.compile(table, plan, transfer)?))
    }
}

impl Input<'_> {
    pub(super) fn indexed(&self) -> bool {
        let prefix = |first: Option<&str>, second: Option<&str>| {
            first == Some(self.name(self.partition))
                && (self.partition == self.key || second == Some(self.name(self.key)))
        };
        self.binding.indexes.iter().any(|cols| {
            prefix(
                cols.first().map(String::as_str),
                cols.get(1).map(String::as_str),
            )
        }) || self
            .binding
            .adapter
            .native()
            .and_then(|(_, t)| t.page_access.as_ref())
            .is_some_and(|access| {
                access.ordered_indexes.iter().any(|cols| {
                    prefix(
                        cols.first().map(|k| k.0.as_str()),
                        cols.get(1).map(|k| k.0.as_str()),
                    )
                })
            })
    }

    /// Validate source affinity, the ordered lookup prefix and only guarantees
    /// needed by the demanded slots. SQL-specific evidence lives in the dialect.
    pub(super) fn validate(&self, q: &QueryPlan, slots: &BTreeSet<usize>) -> Admission<()> {
        self.validate_mapping(q, slots)?;
        self.require_index()
    }

    pub(super) fn require_index(&self) -> Admission<()> {
        let b = self.binding;
        let fail = |code, reason: String| reject(code, &self.node, format!("{}: {reason}", b.id));
        if !self.indexed() {
            return Err(fail(
                RejectionCode::ScopedIndex,
                format!(
                    "missing scoped index ({}, {})",
                    self.name(self.partition),
                    self.name(self.key)
                ),
            ));
        }
        Ok(())
    }

    // Page planning can suggest a missing index once mapping is known safe.
    pub(super) fn validate_mapping(&self, q: &QueryPlan, slots: &BTreeSet<usize>) -> Admission<()> {
        use Guarantee::*;
        let b = self.binding;
        let fail = |code, reason: String| reject(code, &self.node, format!("{}: {reason}", b.id));
        if b.schema != q.schema(self.index) {
            return Err(fail(
                RejectionCode::SchemaMismatch,
                "stale source schema".into(),
            ));
        }
        if b.domain.trim().is_empty() || b.relation.trim().is_empty() {
            return Err(fail(
                RejectionCode::Binding,
                "missing execution domain or relation".into(),
            ));
        }
        // A lookup on the scope field alone would also enumerate the
        // partition. It requires the same grant as a bare parent scan.
        if self.partition == self.key
            && !b
                .adapter
                .native()
                .is_some_and(|(_, table)| table.allow_partition_driver)
        {
            return Err(fail(
                RejectionCode::PartitionDriver,
                "partition-only access needs allowPartitionDriver".into(),
            ));
        }
        let numeric = slots
            .iter()
            .any(|i| matches!(self.shape.0[*i].1, Kind::Integer));
        let required = [PartitionScope, Complete, OrderedBag, BinaryText]
            .into_iter()
            .chain(numeric.then_some(ExactI64))
            .chain(b.adapter.native().map(|_| StatementSnapshot));
        for g in required {
            if !b.guarantees.contains(&g) {
                return Err(fail(
                    RejectionCode::Guarantee,
                    format!("missing guarantee {}", json!(g)),
                ));
            }
        }
        if let Some((dialect, table)) = b.adapter.native() {
            dialect.validate(table, self, slots)?;
        }
        Ok(())
    }
}
