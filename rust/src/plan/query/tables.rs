//! Bind coordinator tables from the admitted schema. A read observes the
//! ledger and every external source at one PostgreSQL snapshot. Only a
//! separate backfill or correction grant can authorize writes to these tables.
use super::{Check, Kind, QueryPlan, impact::Impact};
use crate::plan::infra::BackfillPlan;
use crate::plan::infra::{Component, Placement};
use crate::plan::publication::PagePublication;
use crate::plan::{application::Application, infra::ReadTable};
use crate::sql::Expr::{ClockTimestamp, Count, Number};
use crate::sql::{
    Cte, Dialect, Expr, Mutation, Op, Order, Scalar, Select, Table, col, field, param,
};
use std::collections::BTreeSet;

fn identifier(name: &str) -> bool {
    Dialect::Postgres.identifier(name).is_ok()
}

pub(crate) fn validate<'a>(
    app: &Application,
    tables: Option<&'a [ReadTable]>,
) -> Check<&'a [ReadTable]> {
    let Some(tables) = tables else { return Ok(&[]) };
    let mut seen = BTreeSet::new();
    if tables.is_empty() {
        return Err("empty read table list".into());
    }
    for t in tables {
        let id = &t.subject.id;
        if !seen.insert(id)
            || id.contains('\0')
            || !identifier(&t.table)
            || t.keys.is_empty()
            || t.keys.iter().collect::<BTreeSet<_>>().len() != t.keys.len()
            || (0..app.roots.len()).any(|i| app.root(i).entity == *id)
        {
            return Err(format!("{id}: invalid or duplicate read table"));
        }
        let mut contract = None;
        for (_, q) in app.queries() {
            if let Some(e) = q.source_slots().find(|e| e.id == *id) {
                if let Some(scale) = &t.scaled
                    && (!(1..=i32::MAX as u64).contains(&scale.factor)
                        || !identifier(&scale.precise)
                        || e.fields.resolve(&scale.precise).is_ok()
                        || !matches!(e.fields.resolve(&scale.field), Ok((_, Kind::Integer))))
                {
                    return Err(format!("{id}: invalid scaled read"));
                }
                if let Some(name) = &t.writable
                    && (name == &e.partition
                        || name == &e.identity
                        || !matches!(e.fields.resolve(name), Ok((_, Kind::Integer))))
                {
                    return Err(format!("{id}: invalid correction field"));
                }
                if t.subject.revision != e.revision
                    || t.keys.iter().any(|key| {
                        key == &e.partition
                            || key == &e.identity
                            || !matches!(e.fields.resolve(key), Ok((_, Kind::Text)))
                    })
                {
                    return Err(format!("{id}: incompatible read table key or revision"));
                }
                if contract.replace(e).is_some_and(|prior| prior != e) {
                    return Err(format!("{id}: inconsistent read table contract"));
                }
            }
        }
        if contract.is_none() {
            return Err(format!("{id}: unused read table"));
        }
    }
    Ok(tables)
}

// The ledger route must match the placement for every occurrence of a scan.
pub(super) fn ledger_route(placements: &[Placement], root: &str, scope: &str) -> Expr {
    let components = placements
        .iter()
        .find(|p| p.root_id() == root)
        .map_or(&[Component::Scope][..], |p| p.components.as_slice());
    Expr::TextArray(
        components
            .iter()
            .map(|part| match part {
                Component::Identity => col("s", "key"),
                Component::Fixed(x) => Expr::Text(x.clone()),
                Component::Scope => Expr::Text(scope.to_owned()),
            })
            .collect(),
    )
}

// Both keyed and snapshot reads observe the same logical value during backfill.
pub(super) fn read_column(t: &ReadTable, name: &str) -> Expr {
    let whole = col("s", name);
    match &t.scaled {
        Some(scale) if scale.field == name => col("s", &scale.precise).coalesce(
            whole
                .cast(Scalar::BigInt)
                .binary(Op::Mul, Number(scale.factor as i64)),
        ),
        _ => whole,
    }
}

// Keep native index eligibility alongside exact ordinal equality. A case-insensitive
// collation may admit candidates but can never decide the final match.
pub(super) fn key_equals(column: Expr, parameter: Expr) -> Expr {
    column
        .clone()
        .eq(parameter.clone())
        .and(column.binary_text().eq(parameter))
}

/// Bind to a direct point GET only. Keep the query used by workflows and
/// other presentations unchanged. Both comparisons share one parameter,
/// so the two tables may have different native text collations.
pub(crate) fn point_lookup(
    app: &mut Application,
    spec: &crate::plan::infra::LookupPlan,
    index: usize,
    revision: &str,
) -> Check<String> {
    use crate::plan::application::{Action, HttpBinding};
    let route = app
        .routes
        .iter_mut()
        .find(|r| r.name == spec.endpoint)
        .ok_or("unknown lookup endpoint")?;
    let op = &app.ops[route.operation];
    let Action::Query(q) = &op.action else {
        return Err("expected point read".into());
    };
    if !route.get
        || !matches!(route.binding, HttpBinding::Direct)
        || op.id != spec.query.id
        || op.revision != spec.query.revision
        || !crate::plan::valid_id(&spec.label)
        || q.result.0.iter().any(|(name, _)| name == &spec.label)
        || ![&spec.table, &spec.key, &spec.field]
            .into_iter()
            .all(|n| identifier(n))
        || spec.key == spec.field
        || spec.minimum > spec.maximum
        || i32::try_from(spec.minimum).is_err()
        || i32::try_from(spec.maximum).is_err()
    {
        return Err(format!("{}: invalid point lookup", spec.endpoint));
    }
    let (sql, slots) = Select::from(Table::new("entities").in_schema("cohesive").alias("e"))
        .column(col("e", "body"))
        .column(col("s", &spec.key))
        .column(col("s", &spec.field))
        .left_join(
            Table::new(&spec.table).in_schema("public").alias("s"),
            key_equals(col("s", &spec.key), param("id")),
        )
        .filter(key_equals(col("e", "key"), param("id")))
        .filter(col("e", "root").eq(param("root")))
        .filter(col("e", "route").eq(param("route")))
        .limit(Number(2))
        .compile(Dialect::Postgres)
        .map_err(|e| e.to_string())?
        .into_parts();
    if slots != ["id", "root", "route"] {
        return Err("unexpected lookup parameters".into());
    }
    route.binding = HttpBinding::Lookup {
        index,
        revision: revision.to_owned(),
    };
    Ok(sql)
}

/// Compile once after checking the logical column and ordered primary key.
/// Fixed parameter slots prevent a column name from aliasing the value slot.
pub(crate) fn correction(t: &ReadTable, name: &str) -> Check<(String, String)> {
    let table = Table::new(&t.table).in_schema("public").alias("s");
    let filter = t
        .keys
        .iter()
        .enumerate()
        .map(|(slot, key)| key_equals(col("s", key), param(&slot.to_string())))
        .reduce(Expr::and)
        .ok_or("empty correction key")?;
    let read = Select::from(table.clone())
        .column(read_column(t, name).cast(Scalar::BigInt))
        .filter(filter.clone())
        .compile(Dialect::Postgres)
        .map_err(|e| e.to_string())?;
    let target = t
        .scaled
        .as_ref()
        .filter(|s| s.field == name)
        .map_or(name, |s| s.precise.as_str());
    let write = Mutation::Update {
        table,
        set: vec![(target.to_owned(), param("value"))],
        from: vec![],
        filter,
        returning: vec![field(target).cast(Scalar::BigInt)],
    }
    .compile(Dialect::Postgres, &[])
    .map_err(|e| e.to_string())?;
    Ok((read.into_parts().0, write.into_parts().0))
}

/// Project only declared fields. The host supplies the one deployment scope.
/// The external table is exclusively for that scope. Key tuples remain JSON
/// arrays, so delimiters in user data cannot introduce collisions.
pub(crate) fn statement(q: &QueryPlan, tables: &[ReadTable]) -> Check<Option<String>> {
    snapshot(q, tables, None)
}

/// Restrict the four-column snapshot only when every occurrence is covered.
/// Preserve source order, validation and all logical operators in the evaluator.
pub(crate) fn keyed_statement(
    q: &QueryPlan,
    tables: &[ReadTable],
    placements: &[Placement],
    scope: &str,
) -> Check<Option<String>> {
    let scans = q.keyed_scans(tables, None);
    // A physical owner name must identify exactly one input contract.
    for scan in scans.iter().flatten() {
        if let Impact::Through { parent, .. } = scan
            && tables.iter().filter(|t| t.table == *parent).count() != 1
        {
            return Ok(None);
        }
    }
    snapshot(q, tables, Some((&scans, placements, scope)))
}

type Restrictions<'a> = (&'a [Option<Impact>], &'a [Placement], &'a str);

fn restrict(input: Select, route: &Impact, key: Expr) -> Select {
    match route {
        Impact::Direct { .. } => input.filter(key_equals(key, param("page"))),
        Impact::Through {
            parent,
            key: owner,
            page,
            ..
        } => input
            .join(
                Table::new(parent).alias("o"),
                key.binary_text().eq(col("o", owner).binary_text()),
            )
            .filter(col("o", page).binary_text().eq(param("page"))),
        Impact::All => unreachable!("unrestricted source"),
    }
}

// Snapshot reads and publication comparisons must agree on synthetic fields.
fn stored_fields(e: &super::Entity) -> impl Iterator<Item = &String> {
    e.fields
        .0
        .iter()
        .map(|(n, _)| n)
        .filter(|n| **n != e.identity && **n != e.partition)
}

/// Include every decoded field, even those used only for validation or ordering.
/// Admission has already checked identical contracts across all occurrences.
pub(crate) fn observed_fields<'a>(
    app: &'a Application,
    table: &'a ReadTable,
) -> Check<BTreeSet<&'a String>> {
    let entity = app
        .queries()
        .flat_map(|(_, q)| q.source_slots())
        .find(|e| e.id == table.subject.id)
        .ok_or("missing page input contract")?;
    Ok(stored_fields(entity).chain(&table.keys).collect())
}

fn snapshot(
    q: &QueryPlan,
    tables: &[ReadTable],
    restrictions: Option<Restrictions<'_>>,
) -> Check<Option<String>> {
    let mut branches = Vec::new();
    let mut owners = Vec::new();
    for (slot, e) in q.source_slots().enumerate() {
        let table = tables.iter().find(|t| t.subject.id == e.id);
        let source = Table::new(table.map_or("entities", |t| t.table.as_str()))
            .in_schema(if table.is_some() {
                "public"
            } else {
                "cohesive"
            })
            .alias("s");
        let mut input = Select::from(source);
        if let Some((routes, placements, scope)) = restrictions {
            let Some(route @ (Impact::Direct { column } | Impact::Through { column, .. })) =
                &routes[slot]
            else {
                return Ok(None);
            };
            let Some(t) = table else {
                if column != &e.identity {
                    return Ok(None);
                }
                input = restrict(input, route, col("s", "key"))
                    .filter(col("s", "root").eq(Expr::Text(e.id.clone())))
                    .filter(col("s", "route").eq(ledger_route(placements, &e.id, scope)));
                for name in ["root", "key", "route", "body", "ordinal"] {
                    input = input.column(col("s", name));
                }
                branches.push(input);
                continue;
            };
            if column == &e.identity {
                return Ok(None);
            }
            if routes
                .iter()
                .flatten()
                .any(|r| matches!(r, Impact::Through {parent, ..} if parent == &t.table))
            {
                // A summary view can be expensive. Evaluate it once for all
                // dependent lookups. Keep native equality inside the CTE for
                // index selection, then enforce ordinal equality on both uses.
                let mut candidates = input.filter(col("s", column).eq(param("page")));
                for field in stored_fields(e).chain(t.scaled.iter().map(|s| &s.precise)) {
                    candidates = candidates.column(col("s", field));
                }
                owners.push(Cte::Materialized(t.table.clone(), candidates));
                input = Select::from(Table::new(&t.table).alias("s"))
                    .filter(col("s", column).binary_text().eq(param("page")));
            } else {
                input = restrict(input, route, col("s", column));
            }
        }
        let Some(t) = table else { continue };
        let names: Vec<_> = stored_fields(e).collect();
        if names.iter().any(|name| !identifier(name)) || names.len() > 50 {
            return Err(format!("{}: invalid read table columns", e.id));
        }
        let keys = t.keys.iter().map(|name| col("s", name)).collect();
        let fields = names
            .into_iter()
            .map(|n| {
                let value = read_column(t, n);
                (n.clone(), value)
            })
            .collect();
        let order = t
            .keys
            .iter()
            .map(|name| Order::Natural(col("s", name).binary_text()))
            .collect();
        branches.push(
            input
                .project("root", Expr::Text(e.id.clone()).cast(Scalar::Text))
                .project("key", Expr::JsonArray(keys).cast(Scalar::Text))
                .project("route", Expr::TextArray(vec![]))
                .project("body", Expr::JsonObject(fields))
                .project("ordinal", Expr::RowNumber(None, order)),
        );
    }
    if branches.is_empty() {
        return Ok(None);
    }
    if restrictions.is_none() {
        branches.push(
            Select::from(Table::new("entities").in_schema("cohesive"))
                .column(field("root"))
                .column(field("key"))
                .column(field("route"))
                .column(field("body"))
                .column(field("ordinal"))
                .filter(Expr::EqualAny(
                    Box::new(field("root")),
                    Box::new(param("roots")),
                )),
        );
    }
    let template = Select::derived(branches, "sources")
        .column(field("root"))
        .column(field("key"))
        .column(field("route"))
        .column(field("body"))
        .order_by(field("root").binary_text())
        .order_by(field("ordinal"))
        .limit(param("limit"))
        .compile_with(Dialect::Postgres, &owners)
        .map_err(|e| e.to_string())?;
    if template.parameters()
        != [
            if restrictions.is_some() {
                "page"
            } else {
                "roots"
            },
            "limit",
        ]
    {
        return Err("snapshot binding mismatch".into());
    }
    Ok(Some(template.into_parts().0))
}

/// Prepared only for an explicit append grant. Existing read bindings by
/// themselves confer no write access.
#[derive(Clone)]
pub(crate) struct BackfillSql {
    pub(crate) start: String,
    pub(crate) advance: String,
    pub(crate) paths: [String; 3],
    pub(crate) max_rate: u64,
    pub(crate) tables: Vec<TableContract>,
}

#[derive(Clone)]
pub(crate) struct TableContract {
    pub(crate) name: String,
    pub(crate) keys: Vec<String>,
    pub(crate) columns: Vec<(String, &'static str)>,
}

fn pg_kind(kind: &Kind) -> Check<&'static str> {
    match kind {
        Kind::Integer => Ok("int4"),
        Kind::Text => Ok("text"),
        Kind::Flag => Ok("bool"),
        _ => Err("unsupported backfill field".into()),
    }
}

/// Only the linked table catalog may supply a destination. Recheck every
/// assignment before quoting the identifiers and preparing the worker.
pub(crate) fn backfill(
    app: &Application,
    b: &BackfillPlan,
    tables: Option<&[ReadTable]>,
) -> Check<BackfillSql> {
    use crate::plan::{application::overlaps, model::check_target, validate_path};
    check_target(&b.target)?;
    validate_path("backfill", &b.path, false)?;
    let paths = [
        b.path.clone(),
        format!("{}/pause", b.path),
        format!("{}/resume", b.path),
    ];
    if b.source.is_empty()
        || b.path.ends_with('/')
        || b.path.contains("//")
        || !(1..=i32::MAX as u64).contains(&b.max_rate)
        || paths
            .iter()
            .any(|p| app.routes.iter().any(|r| overlaps(&r.path, p, true)))
    {
        return Err("invalid or overlapping backfill controls".into());
    }
    b.input.validate(&Default::default(), false)?;
    if !identifier(&b.table) {
        return Err("invalid backfill source table".into());
    }
    if b.outputs.is_empty() {
        return Err("expected at least one backfill output".into());
    }
    if b.input.resolve(&b.batch)?.1 != Kind::Text || b.input.resolve(&b.ordinal)?.1 != Kind::Integer
    {
        return Err("expected batch text and integer ordinal".into());
    }
    let columns = b
        .input
        .0
        .iter()
        .map(|(n, k)| {
            if !identifier(n) {
                return Err("invalid backfill column".into());
            }
            Ok((n.clone(), pg_kind(k)?))
        })
        .collect::<Check<_>>()?;
    let mut contracts = vec![TableContract {
        name: b.table.clone(),
        keys: vec![b.batch.clone(), b.ordinal.clone()],
        columns,
    }];
    let tables = validate(app, tables)?;
    let mut inputs = claim(b);
    let mut complete = col("p", "n").binary(Op::Gt, Number(0));
    for (i, (target, projection)) in b.outputs.iter().enumerate() {
        let table = tables
            .iter()
            .find(|t| t.subject == *target)
            .ok_or("unbound backfill output")?;
        if contracts.iter().any(|c| c.name == table.table) {
            return Err("backfill requires distinct tables".into());
        }
        let e = app
            .queries()
            .find_map(|(_, q)| q.source_slots().find(|e| e.id == target.id))
            .ok_or("missing backfill contract")?;
        let mut names = BTreeSet::new();
        let mut columns = Vec::new();
        let mut source = Select::from(Table::new("tickets").alias("t"));
        for (dest, src) in projection {
            let kind = e.fields.resolve(dest)?.1;
            if !names.insert(dest)
                || !identifier(dest)
                || dest == &e.identity
                || dest == &e.partition
                || b.input.resolve(src)?.1 != kind
            {
                return Err(format!("invalid backfill assignment {}.{dest}", target.id));
            }
            columns.push((dest.clone(), pg_kind(&kind)?));
            source = source.project(dest, col("t", src));
        }
        if columns.is_empty()
            || e.fields
                .0
                .iter()
                .any(|(n, _)| *n != e.identity && *n != e.partition && !names.contains(n))
        {
            return Err("incomplete backfill projection".into());
        }
        contracts.push(TableContract {
            name: table.table.clone(),
            keys: table.keys.clone(),
            columns,
        });
        let name = format!("out{i}");
        let count = Select::from(Table::new(&name)).column(Count).scalar();
        complete = complete.and(col("p", "n").eq(count));
        inputs.push(Cte::Write(
            name,
            Mutation::Insert {
                table: Table::new(&table.table).in_schema("public"),
                source: Box::new(source),
                on_conflict: None,
                returning: vec![Number(1)],
            },
        ));
    }
    inputs.push(Cte::Materialized(
        "progress".into(),
        Select::from(Table::new("tickets"))
            .project("n", Count)
            .project("last", Expr::Max(Box::new(field(&b.ordinal)))),
    ));
    let start = compile(start(b), &[], &["batch", "rate"])?;
    let advance = compile(advance(complete), &inputs, &[])?;
    Ok(BackfillSql {
        start,
        advance,
        paths,
        max_rate: b.max_rate,
        tables: contracts,
    })
}

// The driver binds these static commands positionally. Check that contract once
// at admission, including after changing a nested query or an output projection.
fn compile(statement: Mutation, inputs: &[Cte], expected: &[&str]) -> Check<String> {
    let template = statement
        .compile(Dialect::Postgres, inputs)
        .map_err(|e| e.to_string())?;
    if template.parameters() != expected {
        return Err("backfill binding mismatch".into());
    }
    Ok(template.into_parts().0)
}

fn jobs() -> Table {
    Table::new("backfills").in_schema("cohesive")
}

fn start(b: &BackfillPlan) -> Mutation {
    let source = Select::from(Table::new(&b.table).in_schema("public"))
        .project("batch", param("batch"))
        .project("total", Count)
        .project("rate", param("rate"))
        .filter(field(&b.batch).eq(param("batch")))
        .having(Count.binary(Op::Gt, Number(0)));
    Mutation::Insert {
        table: jobs(),
        source: Box::new(source),
        on_conflict: Some(("batch".into(), "rate".into())),
        returning: ["batch", "paused", "imported", "total", "rate"]
            .map(field)
            .into(),
    }
}

// Claims and controls take the same row lock. At most two rows per claim,
// so low rates also have a bounded pause latency.
fn claim(b: &BackfillPlan) -> Vec<Cte> {
    let job = Select::from(jobs())
        .column(field("batch"))
        .column(field("cursor"))
        .column(field("rate"))
        .filter(field("paused").eq(Expr::Flag(false)))
        .filter(field("imported").binary(Op::Lt, field("total")))
        .filter(field("due").binary(Op::Le, ClockTimestamp))
        .order_by(field("due"))
        .order_by(field("batch"))
        .limit(Number(1))
        .for_update_skip_locked();

    let chunk = Expr::Greatest(
        Box::new(Number(1)),
        Box::new(field("rate").binary(Op::Div, Number(8))),
    );
    let limit = Select::from(Table::new("job"))
        .column(Expr::Least(Box::new(Number(2)), Box::new(chunk)))
        .scalar();
    let tickets = Select::from(Table::new("job").alias("j"))
        .column(Expr::All("h".into()))
        .join(
            Table::new(&b.table).in_schema("public").alias("h"),
            col("h", &b.batch).eq(col("j", "batch")),
        )
        .filter(Expr::IsNull(Box::new(col("j", "cursor"))).binary(
            Op::Or,
            col("h", &b.ordinal).binary(Op::Gt, col("j", "cursor")),
        ))
        .order_by(col("h", &b.ordinal))
        .limit(limit);
    vec![
        Cte::Materialized("job".into(), job),
        Cte::Materialized("tickets".into(), tickets),
    ]
}

// A short insert produces NULL for the NOT NULL checkpoint, rolling back all
// sibling CTEs. Paused or offline time never earns a burst of future credits.
fn advance(complete: Expr) -> Mutation {
    let imported = col("j", "imported").binary(Op::Add, col("p", "n"));
    let delay = Expr::OneSecond
        .binary(Op::Mul, col("p", "n"))
        .binary(Op::Div, col("j", "rate"));
    Mutation::Update {
        returning: vec![],
        table: jobs().alias("j"),
        set: vec![
            (
                "imported".into(),
                Expr::When(Box::new(complete), Box::new(imported)),
            ),
            ("cursor".into(), col("p", "last")),
            ("due".into(), ClockTimestamp.binary(Op::Add, delay)),
        ],
        from: vec![Table::new("job"), Table::new("progress").alias("p")],
        filter: col("j", "batch").eq(col("job", "batch")),
    }
}

/// Resolve a stored selector against this query's inputs, excluding synthetic fields.
/// Check the full parameter-to-column projection against the registered source.
/// Synthetic identity, implicit scope and online-converted units are not physical keys.
pub(crate) fn validate_keys(q: &QueryPlan, plan: &PagePublication, table: &ReadTable) -> Check<()> {
    let Some(fields) = &plan.key_fields else {
        if !matches!(q.params.0.as_slice(), [(_, Kind::Text)])
            || !stored_text(q, &plan.subject, &plan.column)
        {
            return Err("expected a stored text key on a publication query input".into());
        }
        return Ok(());
    };
    let source = q
        .source_slots()
        .find(|s| s.id == plan.subject.id && s.revision == plan.subject.revision)
        .ok_or("missing enumeration source")?;
    if plan.endpoint.is_some() || plan.column != "key" || fields.len() != q.params.0.len() {
        return Err("invalid projected publication key".into());
    }
    for ((param, col), (name, kind)) in fields.iter().zip(&q.params.0) {
        if param != name
            || col == &source.identity
            || col == &source.partition
            || table.scaled.as_ref().is_some_and(|s| &s.field == col)
            || source.fields.resolve(col)?.1 != *kind
        {
            return Err(format!("invalid stored key column {col} for {name}"));
        }
    }
    Ok(())
}

pub(crate) fn stored_text(q: &QueryPlan, subject: &crate::plan::Target, column: &str) -> bool {
    q.source_slots().any(|s| {
        s.id == subject.id
            && s.revision == subject.revision
            && s.identity != column
            && s.partition != column
            && matches!(s.fields.resolve(column), Ok((_, Kind::Text)))
    })
}

#[cfg(test)]
mod input_tests {
    use super::*;
    #[test]
    fn stored_inputs_omit_only_synthetic_identity_and_partition() {
        let fixture: serde_json::Value =
            serde_json::from_str(include_str!("../query_vectors.json")).unwrap();
        let model = fixture["queries"]["stats"]["model"].clone();
        let query =
            QueryPlan::prepare(serde_json::from_value(model).unwrap(), "test".into()).unwrap();
        let source = query
            .source_slots()
            .find(|e| e.id == "example/reservation")
            .unwrap();
        assert_eq!(
            stored_fields(source).collect::<Vec<_>>(),
            ["orderId", "sku", "quantity", "released"]
        );
    }
}
