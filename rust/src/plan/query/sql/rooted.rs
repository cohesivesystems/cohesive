//! Shared column resolution for rooted reads, updates and PostgreSQL backfills.
//! Live SQLite reads use one complete, tagged stream per resource. Grouping the tables into one
//! SQLite statement keeps each file on one read snapshot. A target-side
//! WHERE would hide missing relationships and change the public outcome.
use crate::plan::{
    Check,
    codec::{
        MappingSource, RootedSpec,
        placement::{Consistency, RootedTable},
    },
};
use crate::sql::{Dialect, Expr, Mutation, Select, Table, Template, col, param};
use std::collections::HashSet;

pub(in crate::plan) struct Scan {
    pub(in crate::plan) domain: String,
    pub(in crate::plan) slots: Vec<usize>,
    pub(in crate::plan) sql: String,
}

// Resolve aliases once for either a read layout or the destination of an edit.
// Check collisions after renaming, including the identity and hidden ordinal.
fn binding(dialect: Dialect, table: &RootedTable, fields: &[&str]) -> Check<Vec<String>> {
    let id = |name: &str| {
        dialect
            .check_identifier(name, &table.input)
            .map_err(|_| format!("{}: invalid physical identifier", table.input))
    };
    id(&table.table)?;
    aliases(table, fields, id)
}

// Resolve logical fields once. Identifier syntax belongs to the provider.
pub(in crate::plan) fn aliases(
    table: &RootedTable,
    fields: &[&str],
    id: impl Fn(&str) -> Check<()>,
) -> Check<Vec<String>> {
    if table.domain.trim().is_empty() || table.domain.contains(['=', '\0']) {
        return Err(format!("{}: invalid resource name", table.input));
    }
    let mut aliases = std::collections::BTreeMap::new();
    for (field, physical) in &table.rename {
        if !fields.contains(&field.as_str())
            || aliases.insert(field.as_str(), physical.as_str()).is_some()
        {
            return Err(format!(
                "{}: unknown or duplicate column alias",
                table.input
            ));
        }
    }
    let mut seen = HashSet::new();
    fields
        .iter()
        .map(|name| aliases.get(name).copied().unwrap_or(name))
        .chain(table.ordinal.as_deref())
        .map(|name| {
            id(name)?;
            if !seen.insert(name.to_ascii_lowercase()) {
                return Err(format!("{}: ambiguous physical column", table.input));
            }
            Ok(name.to_owned())
        })
        .collect()
}

fn branch(slot: usize, input: &MappingSource, table: &RootedTable) -> Check<Select> {
    if table.ordinal.is_some() != (slot == 0) {
        return Err("expected an ordinal only on the root".into());
    }
    let names = input
        .fields
        .0
        .iter()
        .map(|(name, _)| name.as_str())
        .collect::<Vec<_>>();
    let columns = binding(Dialect::Sqlite, table, &names)?;
    // Qualification prevents SQLite from treating unknown quoted names as literals.
    let column = |name: &String| col("t", name);
    let ordinal = columns.get(names.len()).map(column).unwrap_or(Expr::Null);
    let fields = columns[..names.len()].iter().map(column).collect();
    let query = Select::from(Table::new(&table.table).in_schema("main").alias("t")).column(
        Expr::JsonArray(vec![
            Expr::Number(slot as i64),
            ordinal,
            Expr::JsonArray(fields),
        ]),
    );
    Ok(query)
}

/// Keep the physical layout key-first for schema checks. Bind SQL parameters in
/// the order produced by the renderer, independently of the layout.
pub(in crate::plan) fn update(
    edit: &MappingSource,
    table: &RootedTable,
) -> Check<(Template, Vec<String>)> {
    if edit.name != table.input || table.ordinal.is_some() || edit.columns.is_empty() {
        return Err("expected assignments to one bound table without an ordinal".into());
    }
    let fields = std::iter::once(edit.key.as_str())
        .chain(edit.columns.iter().map(|(label, _)| label.as_str()))
        .collect::<Vec<_>>();
    let physical = binding(Dialect::Sqlite, table, &fields)?;
    let set = physical[1..]
        .iter()
        .zip(&edit.columns)
        .map(|(name, (_, field))| (name.clone(), param(field)))
        .collect();
    let sql = Mutation::Update {
        returning: vec![],
        table: Table::new(&table.table).in_schema("main").alias("t"),
        set,
        from: vec![],
        filter: col("t", &physical[0]).binary_text().eq(param(&edit.key)),
    }
    .compile(Dialect::Sqlite, &[])
    .map_err(|e| e.to_string())?;
    Ok((sql, physical))
}

pub(in crate::plan) fn prepare(spec: &RootedSpec) -> Check<Vec<Scan>> {
    let Some(placement) = &spec.sqlite else {
        return Ok(Vec::new());
    };
    if placement.tables.len() != spec.inputs().count() {
        return Err("expected one table per mapping input".into());
    }
    let mut scans: Vec<(&str, Vec<usize>, Vec<Select>)> = Vec::new();
    for (slot, input) in spec.inputs().enumerate() {
        let t = placement
            .tables
            .iter()
            .find(|t| t.input == input.name)
            .ok_or_else(|| format!("unbound input {}", input.name))?;
        let query = branch(slot, input, t)?;
        if let Some((_, slots, queries)) = scans.iter_mut().find(|s| s.0 == t.domain) {
            slots.push(slot);
            queries.push(query);
        } else {
            scans.push((&t.domain, vec![slot], vec![query]));
        }
    }
    if scans.len() > 1 && placement.consistency == Consistency::SingleSnapshot {
        return Err("a single SQLite snapshot requires a single domain".into());
    }
    scans
        .into_iter()
        .map(|(domain, slots, queries)| {
            let template =
                Select::union_all(Dialect::Sqlite, &queries).map_err(|e| e.to_string())?;
            Ok(Scan {
                domain: domain.to_owned(),
                slots,
                sql: template.into_parts().0,
            })
        })
        .collect()
}

/// Compile one bounded acquisition. The first root scan has no sentinel,
/// so even an invalid empty key reaches row validation. Subsequent scans
/// use the exact same collation in the predicate and ordering.
pub(in crate::plan) fn acquisition(
    table: &RootedTable,
    input: &MappingSource,
    owner: Option<&str>,
) -> Check<(String, Select)> {
    let (key, query, _) = acquisition_columns(table, input, owner)?;
    Ok((key, query))
}

/// Preserve the resolved physical names for callers checking the live catalog.
pub(in crate::plan) fn acquisition_columns(
    table: &RootedTable,
    input: &MappingSource,
    owner: Option<&str>,
) -> Check<(String, Select, Vec<String>)> {
    if table.ordinal.is_some() {
        return Err("PostgreSQL backfills order by the root identity".into());
    }
    let fields: Vec<_> = input
        .fields
        .0
        .iter()
        .map(|(name, _)| name.as_str())
        .collect();
    let names = binding(Dialect::Postgres, table, &fields)?;
    let key = names[input.fields.resolve(owner.unwrap_or(&input.key))?.0].clone();
    let values = fields
        .into_iter()
        .zip(&names)
        .map(|(field, name)| (field.to_owned(), col("t", name)))
        .collect();
    let query = Select::from(Table::new(&table.table).in_schema("public").alias("t"))
        .project("payload", Expr::JsonObject(values));
    Ok((key, query, names))
}
