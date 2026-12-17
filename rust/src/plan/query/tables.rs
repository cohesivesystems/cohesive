//! Read-only coordinator tables. Bind direct columns from the admitted
//! schema. A single statement observes the ledger and every external source
//! at the same PostgreSQL snapshot. Evaluation stays in the ordered-bag VM.
use super::{
    Check, Kind, QueryPlan,
    sql::{literal, quoted},
};
use crate::plan::{application::Application, infra::ReadTable};
use std::collections::BTreeSet;

fn identifier(name: &str) -> bool {
    !name.trim().is_empty() && name.len() <= 63 && !name.contains('\0')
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

/// Project only declared fields. The host supplies the one deployment scope.
/// The external table is exclusively for that scope. Key tuples remain JSON
/// arrays, so delimiters in user data cannot introduce collisions.
pub(crate) fn statement(q: &QueryPlan, tables: &[ReadTable]) -> Check<Option<String>> {
    let mut branches = Vec::new();
    for e in q.source_slots() {
        let Some(t) = tables.iter().find(|t| t.subject.id == e.id) else {
            continue;
        };
        let names: Vec<_> = e
            .fields
            .0
            .iter()
            .map(|(n, _)| n)
            .filter(|n| **n != e.identity && **n != e.partition)
            .collect();
        if names.iter().any(|name| !identifier(name)) || names.len() > 50 {
            return Err(format!("{}: invalid read table columns", e.id));
        }
        let keys = t
            .keys
            .iter()
            .map(|name| quoted(name))
            .collect::<Vec<_>>()
            .join(",");
        let fields = names
            .into_iter()
            .map(|n| format!("{},{}", literal(n), quoted(n)))
            .collect::<Vec<_>>()
            .join(",");
        let key = format!("jsonb_build_array({keys})::text");
        let order = t
            .keys
            .iter()
            .map(|name| format!("{} COLLATE \"C\"", quoted(name)))
            .collect::<Vec<_>>()
            .join(",");
        branches.push(format!("SELECT {}::text AS root,{key} AS key,ARRAY[]::text[] AS route,jsonb_build_object({fields}) AS body,row_number() OVER (ORDER BY {order}) AS ordinal FROM public.{}",literal(&e.id),quoted(&t.table)));
    }
    if branches.is_empty() {
        return Ok(None);
    }
    branches.push(
        "SELECT root,key,route,body,ordinal FROM cohesive.entities WHERE root=ANY($2)".into(),
    );
    Ok(Some(format!(
        "SELECT root,key,route,body FROM ({}) AS sources ORDER BY root COLLATE \"C\",ordinal LIMIT $1",
        branches.join(" UNION ALL ")
    )))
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
    b: &crate::plan::infra::BackfillPlan,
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
    let mut writes = String::new();
    let mut complete = String::from("p.n > 0");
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
        let mut destinations = Vec::new();
        let mut sources = Vec::new();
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
            destinations.push(quoted(dest));
            sources.push(format!("t.{}", quoted(src)));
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
        writes.push_str(&format!(
            "out{i} AS (INSERT INTO public.{} ({}) SELECT {} FROM tickets t RETURNING 1),\n",
            quoted(&table.table),
            destinations.join(","),
            sources.join(",")
        ));
        complete.push_str(&format!(" AND p.n=(SELECT count(*) FROM out{i})"));
    }
    let (table, batch, ordinal) = (quoted(&b.table), quoted(&b.batch), quoted(&b.ordinal));
    let start = format!(
        "INSERT INTO cohesive.backfills(batch,total,rate)
        SELECT $1,count(*),$2 FROM public.{table} WHERE {batch}=$1 HAVING count(*)>0
        ON CONFLICT(batch) DO UPDATE SET rate=excluded.rate
        RETURNING batch,paused,imported,total,rate"
    );
    // Claims and controls take the same row lock. Pay for actual rows
    // relative to now, so paused or offline time never buys a burst.
    // A skipped insert forces a NOT NULL violation and rolls back every CTE.
    let advance = format!("WITH job AS MATERIALIZED (
        SELECT * FROM cohesive.backfills WHERE NOT paused AND imported<total AND due<=clock_timestamp()
        ORDER BY due,batch LIMIT 1 FOR UPDATE SKIP LOCKED
    ), tickets AS MATERIALIZED (
        SELECT h.* FROM job j JOIN public.{table} h ON h.{batch}=j.batch
        WHERE j.cursor IS NULL OR h.{ordinal}>j.cursor ORDER BY h.{ordinal}
        LIMIT (SELECT least(2,greatest(1,rate/8)) FROM job)
    ), {writes} progress AS (
        SELECT count(*) AS n,max({ordinal}) AS last FROM tickets
    )
    UPDATE cohesive.backfills j SET imported=CASE WHEN {complete} THEN j.imported+p.n END,
        cursor=p.last, due=clock_timestamp()+interval '1 second'*p.n/j.rate
    FROM job,progress p WHERE j.batch=job.batch");
    Ok(BackfillSql {
        start,
        advance,
        paths,
        max_rate: b.max_rate,
        tables: contracts,
    })
}
