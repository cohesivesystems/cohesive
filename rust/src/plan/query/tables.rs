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
