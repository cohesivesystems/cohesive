//! Read-only execution of catalog queries. Application and query loaders share
//! the artifact envelope, source selectors, enum catalog and expression engine.
mod access;
#[cfg(feature = "databases")]
pub(crate) mod impact;
#[cfg(feature = "databases")]
mod lookup;
#[cfg(feature = "databases")]
pub(crate) mod tables;
#[cfg(feature = "databases")]
pub(crate) use lookup::{LedgerRead, TextLookup};
mod adapter;
mod aggregate;
mod batch;
mod eval;
#[cfg(feature = "host")]
pub(crate) mod live;
mod page;
mod placement;
mod requirements;
pub(crate) mod sql;
pub use placement::PhysicalPlan;
mod wire;

use super::{
    Artifact, Bindings, Catalog, Check, Expr, Kind, Object, Row, Shape, Value,
    codec::{Capability, QuerySpec},
    entities::Entity,
    model::{Target, check_target, enum_catalog},
};
use super::{
    runtime::{QueryFailure, QueryResult, ROWS, Snapshot},
    strict,
};
use serde_json::{Value as Json, json};
use std::collections::{BTreeMap, BTreeSet};
use wire::{Node, Prepared};

// The runtime opts into a capability profile independently of the wire
// grammar. A newly generated operator alone cannot expand this guarantee.
pub(super) const REQUIREMENTS: [Capability; 3] = [
    Capability::CatalogQuery,
    Capability::OrderedBags,
    Capability::CheckedI64,
];

pub(super) fn profile<F, S>(plan: &Node<F, S>) -> Vec<Capability> {
    let mut capabilities = REQUIREMENTS.to_vec();
    if plan.any_operator(|n| matches!(n, Node::Page(..))) {
        capabilities.push(Capability::Pagination);
    }
    if plan.any_operator(|n| matches!(n, Node::Join(..))) {
        capabilities.push(Capability::ProjectedJoins);
    }
    if plan.any_operator(|n| matches!(n, Node::SumOver(..))) {
        capabilities.push(Capability::RelationalWindows);
    }
    capabilities
}

struct Source {
    entity: Entity,
    partition: usize,
}

// The legacy JSON API owns the whole result. Transfer a completed bag
// directly so a large nested query never copies its cells on publication.
impl From<QueryResult<Json>> for Json {
    fn from(result: QueryResult<Json>) -> Self {
        match result {
            QueryResult::Rows(rows) => {
                Json::Object(Object::from_iter([(ROWS.into(), Json::Array(rows))]))
            }
            failure @ QueryResult::Error(_) => json!(failure),
        }
    }
}

/// Immutable, revision-pinned query over caller-owned snapshots. No storage
/// access, transition execution or remote reads occur during evaluation.
pub struct QueryPlan {
    revision: String,
    pub(super) target: Target,
    source: String,
    pub(super) enums: Catalog,
    sources: Vec<Source>,
    pub(super) params: Shape,
    pub(super) result: Shape,
    plan: Prepared,
}

impl QueryPlan {
    /// Maximum scan and index-build rows, probes, candidates and outer bindings per invocation.
    /// This limits repeated work, independently of input decoding or memory usage.
    pub const WORK_LIMIT: usize = 1_000_000;

    /// Verify the package digest, capability profile, exact source references,
    /// both sides of every join and the inferred result schema before reading rows.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let artifact = Artifact::decode(bytes)?;
        Self::decode(artifact.model.get(), artifact.sha256)
    }

    // Hash the exact embedded Lean document so an independent export of the
    // same declaration retains the same placement and physical fingerprint.
    #[cfg(feature = "host")]
    pub(super) fn embedded(model: &str) -> Check<Self> {
        Self::decode(model, super::fingerprint(model))
    }

    fn decode(model: &str, digest: String) -> Check<Self> {
        let spec: QuerySpec =
            serde_json::from_str(model).map_err(|e| format!("query artifact: {e}"))?;
        let source = format!("{}: {}@{}", spec.source, spec.query.id, spec.query.revision);
        Self::prepare(spec, digest).map_err(|e| format!("{source}: {e}"))
    }

    fn prepare(spec: QuerySpec, revision: String) -> Check<Self> {
        check_target(&spec.query)?;
        if spec.source.is_empty() || spec.requires != profile(&spec.plan) {
            return Err("missing query source or unsupported capability profile".into());
        }
        let enums = enum_catalog(spec.enums)?;
        spec.params.validate(&enums, false)?;
        let mut sources = Vec::new();
        let mut seen = BTreeSet::new();
        for entity in spec.entities {
            if entity.id.is_empty()
                || !(1..(1 << 53)).contains(&entity.revision)
                || !seen.insert(entity.id.clone())
            {
                return Err(format!("invalid or duplicate source '{}'", entity.id));
            }
            let (_, partition) = entity.selectors(&enums)?;
            sources.push(Source { entity, partition });
        }
        let (plan, result) = spec.plan.prepare(&sources, &enums, &spec.params)?;
        if serde_json::to_value(&result).map_err(|e| e.to_string())? != spec.result {
            return Err("declared query result differs from inferred shape".into());
        }
        Ok(Self {
            revision,
            target: spec.query,
            source: spec.source,
            enums,
            sources,
            params: spec.params,
            result,
            plan,
        })
    }

    #[cfg(feature = "host")]
    pub(crate) fn id(&self) -> &str {
        &self.target.id
    }

    /// SHA-256 of the exact Lean model, independent of invocation data.
    pub fn revision(&self) -> &str {
        &self.revision
    }

    /// Run one JSON request containing named `args` and an entity-ID to rows
    /// map. The embedding host supplies the trusted partition separately.
    /// A complete result has `rows`. A semantic failure has `error` instead.
    /// Malformed snapshots and unsupported runtime ranges return a diagnostic.
    pub fn execute(&self, partition: &str, request: &[u8]) -> Check<Json> {
        self.evaluate(partition, request)
            .map_err(|e| format!("{}: {e}", self.source))
    }

    fn evaluate(&self, partition: &str, request: &[u8]) -> Check<Json> {
        let (args, tables) = self.snapshot(partition, request)?;
        self.output(self.plan.run(&tables, &args)).map(Into::into)
    }

    pub(crate) fn arguments(&self, partition: &str, args: Object) -> Check<Row> {
        if partition.is_empty() {
            return Err("empty query partition".into());
        }
        if args.len() != self.params.0.len() {
            return Err("query argument count mismatch".into());
        }
        self.params.read(args, &self.enums)
    }

    fn snapshot(&self, partition: &str, request: &[u8]) -> Check<(Row, Vec<Vec<Row>>)> {
        let input: Snapshot<Object, BTreeMap<String, Vec<Object>>> =
            strict::request_object(request).map_err(|e| format!("query input: {e}"))?;
        let args = self.arguments(partition, input.args)?;
        Ok((args, self.snapshot_tables(partition, input.rows)?))
    }

    pub(crate) fn snapshot_tables(
        &self,
        partition: &str,
        mut rows_by_source: BTreeMap<String, Vec<Object>>,
    ) -> Check<Vec<Vec<Row>>> {
        let mut tables = Vec::with_capacity(self.sources.len());
        for source in &self.sources {
            let entity = &source.entity;
            let rows = rows_by_source
                .remove(&entity.id)
                .ok_or_else(|| format!("missing source '{}'", entity.id))?;
            let mut table = Vec::new();
            for (i, raw) in rows.into_iter().enumerate() {
                let row = entity
                    .fields
                    .read(raw, &self.enums)
                    .map_err(|e| format!("{}[{i}]: {e}", entity.id))?;
                if matches!(&row[source.partition], Value::Text(scope) if scope == partition) {
                    table.push(row);
                }
            }
            tables.push(table);
        }
        if let Some(id) = rows_by_source.keys().next() {
            return Err(format!("unknown source '{id}'"));
        }
        Ok(tables)
    }

    // A repository snapshot uses the same typed evaluator as a JSON fixture.
    // Match the full entity contract before reusing positional row slots.
    #[cfg(feature = "databases")]
    pub(crate) fn source_ids(&self) -> impl ExactSizeIterator<Item = &str> {
        self.sources.iter().map(|s| s.entity.id.as_str())
    }

    /// Test the exact input contract independently of the fallback impact map.
    #[cfg(feature = "databases")]
    pub(crate) fn has_source(&self, subject: &crate::plan::Target) -> bool {
        self.source_slots()
            .any(|s| s.id == subject.id && s.revision == subject.revision)
    }

    #[cfg(feature = "databases")]
    fn source_slots(&self) -> impl Iterator<Item = &Entity> {
        self.sources.iter().map(|s| &s.entity)
    }

    #[cfg(feature = "databases")]
    pub(crate) fn read_table_row(
        &self,
        slot: usize,
        mut raw: Object,
        key: String,
        scope: &str,
    ) -> Check<Row> {
        let entity = &self.sources[slot].entity;
        raw.insert(entity.identity.clone(), Json::String(key));
        raw.insert(entity.partition.clone(), Json::String(scope.into()));
        entity.fields.read(raw, &self.enums)
    }

    #[cfg(feature = "databases")]
    pub(crate) fn storage_sources(
        &self,
        app: &super::application::Application,
        tables: &[super::infra::ReadTable],
    ) -> Check<Vec<usize>> {
        self.sources
            .iter()
            .filter(|s| !tables.iter().any(|t| t.subject.id == s.entity.id))
            .map(|source| {
                (0..app.roots.len())
                    .find(|&i| {
                        let plan = app.root(i);
                        plan.entity == source.entity.id
                            && plan
                                .domain
                                .as_ref()
                                .is_some_and(|d| d.domain.entities.contains(&source.entity))
                    })
                    .ok_or_else(|| format!("unbound query source '{}'", source.entity.id))
            })
            .collect()
    }

    #[cfg(feature = "databases")]
    pub(crate) fn evaluate_rows(&self, args: &Row, tables: &[Vec<Row>]) -> Check<Vec<Row>> {
        self.plan.run(tables, args).map_err(|failure| {
            let reason = match failure {
                eval::Failure::Runtime(reason) => reason,
                eval::Failure::Semantic(domain) => json!(domain).to_string(),
            };
            format!("{}: {reason}", self.source)
        })
    }

    pub(crate) fn normalized_rows(&self, rows: Vec<Row>) -> Vec<Json> {
        rows.into_iter()
            .map(|row| Json::Object(self.result.normalized(row)))
            .collect()
    }

    fn output(&self, result: Result<Vec<Row>, eval::Failure>) -> Check<QueryResult<Json>> {
        match result {
            Ok(rows) => Ok(QueryResult::Rows(self.normalized_rows(rows))),
            Err(eval::Failure::Runtime(e)) => Err(e),
            Err(eval::Failure::Semantic(e)) => Ok(QueryResult::Error(QueryFailure::Semantic(e))),
        }
    }
}
