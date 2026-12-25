//! Resolve a row-local publication against the exact linked root. A change to
//! one identity cannot affect another result in this profile.
use super::{
    Check, ErrorBody, Expr, Plan, Value,
    application::{Action, Application, HttpBinding, Operation, Projection, Route, register_route},
    infra::{
        BackfillPlan, Component, Durability, Freshness, ImportPlan, Infrastructure, Maintenance,
        MaterializedGet, MaterializedTable, Placement, PublicationPlan,
    },
    query::sql::scalar as sql_type,
    valid_id, validate_path,
};
use crate::sql::{Dialect, Expr as Sql, Op, Scalar, Select, Table, field, param};

/// Both backfill and trigger read the same checked projection. The GET reads
/// only the physical table, even if its row has been lost.
#[derive(Clone)]
pub(crate) struct Published {
    pub(crate) root: String,
    pub(crate) table: String,
    pub(crate) key_column: String,
    operation: usize,
    pub(crate) source: String,
    pub(crate) read: String,
    pub(crate) maintenance: Maintenance,
    /// A separate projection authority consumes the source's durable change feed.
    pub(crate) remote: Option<super::infra::Postgres>,
    /// Non-key columns and PostgreSQL catalog types, in projection order.
    pub(crate) values: Vec<(String, &'static str)>,
}

pub(crate) type Stores =
    Infrastructure<Placement, ImportPlan, BackfillPlan, MaterializedTable, super::infra::KeyedPlan>;
pub(crate) type PagePublication = super::infra::PagePublication<super::infra::KeyedPlan>;

impl Stores {
    pub(crate) fn pages(&self) -> impl Iterator<Item = &PagePublication> {
        self.page_publication
            .iter()
            .chain(self.keyed_publications.iter().flatten())
    }
}

impl Published {
    /// Match declarations, physical stores and GETs by exact reference. Route
    /// aliases share a reader. A private materialization needs no public route.
    pub(crate) fn link(
        app: &mut Application,
        i: &Stores,
        pg: &super::infra::Postgres,
        models: &[PublicationPlan],
        gets: &[MaterializedGet],
        revision: &str,
    ) -> Check<Vec<Self>> {
        if models.len() != i.materializations.len() {
            return Err("expected one store per materialization".into());
        }
        let mut readers = Vec::with_capacity(models.len());
        let mut ids = std::collections::BTreeMap::new();
        let mut tables = std::collections::BTreeSet::new();
        for model in models {
            let q = &model.query;
            if ids.insert(&q.id, (q.revision, readers.len())).is_some() {
                return Err(format!("duplicate materialization '{}'", q.id));
            }
            let store = i
                .materializations
                .iter()
                .find(|b| b.target.id == q.id && b.target.revision == q.revision)
                .ok_or_else(|| format!("missing exact materialization store for '{}'", q.id))?;
            if !tables.insert(&store.table)
                || i.read_tables
                    .iter()
                    .flatten()
                    .any(|t| t.table == store.table)
                || i.backfill.as_ref().is_some_and(|b| b.table == store.table)
            {
                return Err("materialization requires a dedicated table".into());
            }
            readers.push(Self::prepare(app, i, pg, model, store)?);
        }
        for resource in &i.resources {
            if let super::infra::Resource::Projection(db) = resource
                && (!readers.iter().any(|s| s.remote.as_ref() == Some(db))
                    || db.durability != Durability::Synchronous
                    || !(1..1 << 53).contains(&db.version)
                    || db.isolation != super::infra::Isolation::ReadCommitted)
            {
                return Err("unused or unsupported projection database".into());
            }
        }
        for get in gets {
            validate_path("materialized GET", &get.path, false)?;
            if app.receipts.is_none()
                || !valid_id(&get.name)
                || get.path.ends_with('/')
                || get.path.contains("//")
            {
                return Err("invalid materialized GET".into());
            }
            let &(_, index) = ids
                .get(&get.target.id)
                .filter(|(rev, _)| *rev == get.target.revision)
                .ok_or("unresolved materialized GET")?;
            register_route(
                &mut app.routes,
                Route {
                    binding: HttpBinding::Materialized {
                        index,
                        revision: revision.to_owned(),
                    },
                    projection: Projection::Standard,
                    name: get.name.clone(),
                    path: get.path.clone(),
                    get: true,
                    operation: readers[index].operation,
                    statuses: vec![],
                    fixed: None,
                    errors: ErrorBody::Code,
                },
                true,
            )?;
        }
        Ok(readers)
    }

    fn prepare(
        app: &mut Application,
        i: &Stores,
        pg: &super::infra::Postgres,
        p: &PublicationPlan,
        store: &MaterializedTable,
    ) -> Check<Self> {
        let q = &p.query;
        if let Maintenance::Asynchronous(Freshness::Bounded(ms)) = p.maintenance
            && !(1..=2147483647).contains(&ms)
        {
            return Err("materialization lag must be between 1 and 2147483647 milliseconds".into());
        }
        let remote = i.resources.iter().find_map(|r| match r {
            super::infra::Resource::Projection(db) if db.connection == store.resource => {
                Some(db.clone())
            }
            _ => None,
        });
        if q.target.contains('\0')
            || (store.resource != pg.connection
                && (remote.is_none() || p.maintenance == Maintenance::Transactional))
        {
            return Err("materialization requires the source coordinator".into());
        }
        let mut names = std::collections::BTreeSet::new();
        for (_, physical) in &store.columns {
            if !names.insert(physical) {
                return Err("duplicate materialized column".into());
            }
            Dialect::Postgres
                .identifier(physical)
                .map_err(|e| e.to_string())?;
        }
        if pg.durability != Durability::Synchronous
            || i.placements.iter().any(|b| {
                b.subject.id == q.target
                    && (b.resource != pg.connection || b.components != [Component::Scope])
            })
        {
            return Err(
                "publication requires synchronous PostgreSQL and scope partitioning".into(),
            );
        }
        let owner = (0..app.roots.len())
            .find(|&r| app.root(r).entity == q.target)
            .ok_or("unknown publication root")?;
        let root = app.root(owner);
        let prepared =
            q.clone()
                .prepare(&root.entity, root.domain.as_ref(), &root.state, &root.enums)?;
        let existing = app.ops.iter().position(|op| op.id == q.id);
        if let Some(index) = existing {
            let op = &app.ops[index];
            if op.revision != q.revision
                || op.root != owner
                || !matches!(&op.action, Action::Query(other) if other == &prepared)
            {
                return Err("conflicting publication query definition".into());
            }
        }
        if !prepared
            .result
            .0
            .iter()
            .map(|(name, _)| name)
            .eq(store.columns.iter().map(|(name, _)| name))
        {
            return Err("materialized columns must match the query layout".into());
        }
        let identity = root.state.resolve(&root.root_entity()?.identity)?.0;
        let key = prepared.result.resolve(&p.key)?.0;
        if prepared.fields[key] != Expr::Entity(identity) {
            return Err("publication key must select the source identity".into());
        }
        let mut source = Select::from(Table::new("entities").in_schema("cohesive"))
            .project("id", field("key"))
            .filter(field("root").eq(Sql::Text(root.entity.clone())))
            .filter(field("route").eq(Sql::TextArray(vec![Sql::Text(app.partition.clone())])));
        let mut values = Vec::new();
        let mut output = Vec::new();
        let key_column = &store.columns[key].1;
        for ((label, physical), ((_, kind), e)) in store
            .columns
            .iter()
            .zip(prepared.result.0.iter().zip(&prepared.fields))
        {
            output.push((label.clone(), field(physical)));
            if label == &p.key {
                continue;
            }
            let ty = sql_type(kind);
            let catalog = match ty {
                Scalar::BigInt => "int8",
                Scalar::Boolean => "bool",
                Scalar::Text => "text",
                _ => return Err("expected scalar publication column".into()),
            };
            source = source.project(&format!("v{}", values.len()), scalar(root, e)?.cast(ty));
            values.push((physical.clone(), catalog));
        }
        if values.is_empty() {
            return Err("publication requires a non-key field".into());
        }
        let read = Select::from(Table::new(&store.table).in_schema("public"))
            .column(Sql::JsonObject(output))
            .filter(field(key_column).eq(param("id")));
        let compile = |q: Select, slots: &[&str]| -> Check<String> {
            let t = q.compile(Dialect::Postgres).map_err(|e| e.to_string())?;
            if t.parameters() != slots {
                return Err("invalid publication bindings".into());
            }
            Ok(t.into_parts().0)
        };
        let operation = existing.unwrap_or_else(|| {
            let id = app.ops.len();
            app.ops.push(Operation {
                id: q.id.clone(),
                revision: q.revision,
                root: owner,
                action: Action::Query(prepared),
            });
            id
        });
        let mut read = compile(read, &["id"])?;
        if remote.is_none()
            && let Maintenance::Asynchronous(Freshness::Bounded(_)) = p.maintenance
        {
            // One MVCC snapshot covers the pending marker and the possibly
            // absent row. A stale absence must not escape as a fresh 404.
            read = format!(
                "SELECT COALESCE((SELECT EXTRACT(EPOCH FROM (clock_timestamp() - pending_since)) * 1000
                  BETWEEN 0 AND $3::bigint FROM cohesive.publication_work
                  WHERE target=$2 AND key=$1), true), ({read})"
            );
        }
        Ok(Self {
            root: q.target.clone(),
            table: store.table.clone(),
            key_column: key_column.clone(),
            operation,
            source: compile(source, &[])?,
            read,
            maintenance: p.maintenance.clone(),
            remote,
            values,
        })
    }
}

// Bindings already checked every operand and resolved enum cases to wire
// tokens. Use ordinal text equality even under a locale-sensitive database.
fn scalar(root: &Plan, e: &Expr<usize>) -> Check<Sql> {
    let lower = |x: &Expr<usize>| scalar(root, x);
    Ok(match e {
        Expr::Entity(i) => {
            let (name, k) = &root.state.0[*i];
            let ty = sql_type(k);
            let x = Sql::JsonMember(Box::new(field("body")), name.clone(), ty);
            if matches!(ty, Scalar::Text) {
                x.binary_text()
            } else {
                x
            }
        }
        Expr::Lit(Value::Integer(n)) => Sql::Number(*n),
        Expr::Lit(Value::Flag(b)) => Sql::Flag(*b),
        Expr::Lit(Value::Text(s)) => Sql::Text(s.clone()).binary_text(),
        Expr::Eq(a, b) => lower(a)?.eq(lower(b)?),
        Expr::Le(a, b) => lower(a)?.binary(Op::Le, lower(b)?),
        Expr::Both(a, b) => lower(a)?.and(lower(b)?),
        Expr::Choose(t, a, b) => Sql::Case(vec![(lower(t)?, lower(a)?)], Some(Box::new(lower(b)?))),
        _ => return Err("unsupported publication expression".into()),
    })
}
