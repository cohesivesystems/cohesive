//! Trusted offline binding evidence. A source reader can answer a batch
//! without being able to compile a statement. Keep those contracts distinct.
use super::{
    access::{Input, Lookup},
    placement::{Admission, Stage, reject},
    sql::{Dialect, Table},
    *,
};
use serde::Serialize;

#[derive(Deserialize, Serialize, PartialEq, Eq, PartialOrd, Ord, Clone, Copy)]
#[serde(rename_all = "camelCase")]
enum Guarantee {
    PartitionScope,
    Complete,
    OrderedBag,
    BinaryText,
    ExactI64,
    StatementSnapshot,
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub(super) struct Reader {
    pub max_batch_keys: usize,
    pub max_key_bytes: usize,
}

/// Select a versioned compiler or reader together with its own evidence.
/// Adding a document reader need not introduce table or column concepts.
#[derive(Deserialize, Serialize)]
#[serde(tag = "profile", rename_all = "camelCase")]
pub(super) enum Adapter {
    Postgres16OrderedV2(Table),
    SqliteOrderedV1(Table),
    PartitionBatchV2(Reader),
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub(super) struct Binding {
    pub id: String,
    schema: String,
    pub domain: String,
    pub relation: String,
    pub adapter: Adapter,
    indexes: BTreeSet<Vec<String>>,
    guarantees: BTreeSet<Guarantee>,
    #[serde(default)]
    pub transfer: BTreeSet<String>,
}

impl Adapter {
    pub(super) fn native(&self) -> Option<(Dialect, &Table)> {
        match self {
            Self::Postgres16OrderedV2(t) => Some((Dialect::Postgres, t)),
            Self::SqliteOrderedV1(t) => Some((Dialect::Sqlite, t)),
            Self::PartitionBatchV2(_) => None,
        }
    }

    pub(super) fn methods(&self) -> &'static [&'static str] {
        if self.native().is_some() {
            &[
                "scopedLookup",
                "orderedLeftJoin",
                "scopedAggregate",
                "aggregateJoin",
                "correlatedAggregate",
            ]
        } else {
            &["partitionBatch"]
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
    ) -> Admission<Stage> {
        let (dialect, table) = self.native().ok_or_else(|| {
            reject(
                "nativeUnavailable",
                &plan.left.node,
                "a batch reader cannot compile a statement",
            )
        })?;
        dialect.compile(table, plan, transfer)
    }
}

impl Input<'_> {
    pub(super) fn indexed(&self) -> bool {
        self.binding.indexes.iter().any(|cols| {
            cols.first().is_some_and(|s| s == self.name(self.partition))
                && (self.partition == self.key
                    || cols.get(1).is_some_and(|s| s == self.name(self.key)))
        })
    }

    /// Validate source affinity, the ordered lookup prefix and only guarantees
    /// needed by the demanded slots. SQL-specific evidence lives in the dialect.
    pub(super) fn validate(&self, q: &QueryPlan, slots: &BTreeSet<usize>) -> Admission<()> {
        use Guarantee::*;
        let b = self.binding;
        let fail = |code, reason: String| reject(code, &self.node, format!("{}: {reason}", b.id));
        if b.schema != q.schema(self.index) {
            return Err(fail("schemaMismatch", "stale source schema".into()));
        }
        if b.domain.trim().is_empty() || b.relation.trim().is_empty() {
            return Err(fail(
                "binding",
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
                "partitionDriver",
                "partition-only access needs allowPartitionDriver".into(),
            ));
        }
        if !self.indexed() {
            return Err(fail(
                "scopedIndex",
                format!(
                    "missing scoped index ({}, {})",
                    self.name(self.partition),
                    self.name(self.key)
                ),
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
                return Err(fail("guarantee", format!("missing guarantee {}", json!(g))));
            }
        }
        if let Some((dialect, table)) = b.adapter.native() {
            dialect.validate(table, self, slots)?;
        }
        Ok(())
    }
}
