//! One complete, tagged stream per resource. Grouping the tables into one
//! SQLite statement keeps each file on one read snapshot. A target-side
//! WHERE would hide missing relationships and change the public outcome.
use super::{Dialect, quoted};
use crate::plan::{
    Check,
    codec::{
        MappingSource, RootedSpec,
        placement::{Consistency, RootedTable},
    },
};
use std::collections::HashSet;

pub(in crate::plan) struct Scan {
    pub(in crate::plan) domain: String,
    pub(in crate::plan) slots: Vec<usize>,
    pub(in crate::plan) sql: String,
}

fn branch(slot: usize, input: &MappingSource, table: &RootedTable) -> Check<String> {
    let id = |name: &str| {
        Dialect::Sqlite
            .check_identifier(name, &input.name)
            .map_err(|_| format!("{}: invalid SQLite identifier", input.name))
    };
    id(&table.table)?;
    if table.ordinal.is_some() != (slot == 0) {
        return Err("expected an ordinal only on the root".into());
    }
    let mut aliases = std::collections::BTreeMap::new();
    for (field, physical) in &table.rename {
        input.fields.resolve(field)?;
        if aliases.insert(field.as_str(), physical.as_str()).is_some() {
            return Err(format!("{}: duplicate column alias", input.name));
        }
    }
    let mut seen = HashSet::new();
    // Qualify every column. In SQLite an unqualified double-quoted
    // unknown column may otherwise evaluate as a string constant.
    let mut column = |name: &str| -> Check<String> {
        id(name)?;
        if !seen.insert(name.to_ascii_lowercase()) {
            return Err(format!("{}: ambiguous SQLite column", input.name));
        }
        Ok(format!("t.{}", quoted(name)))
    };
    let ordinal = table
        .ordinal
        .as_deref()
        .map(&mut column)
        .transpose()?
        .unwrap_or_else(|| "NULL".into());
    let fields = input
        .fields
        .0
        .iter()
        .map(|(name, _)| column(aliases.get(name.as_str()).copied().unwrap_or(name)))
        .collect::<Check<Vec<_>>>()?
        .join(",");
    Ok(format!(
        "SELECT json_array({slot},{ordinal},json_array({fields})) FROM main.{} AS t",
        quoted(&table.table)
    ))
}

pub(in crate::plan) fn prepare(spec: &RootedSpec) -> Check<Vec<Scan>> {
    let Some(placement) = &spec.sqlite else {
        return Ok(Vec::new());
    };
    if placement.tables.len() != spec.inputs().count() {
        return Err("expected one table per mapping input".into());
    }
    let mut scans: Vec<Scan> = Vec::new();
    for (slot, input) in spec.inputs().enumerate() {
        let t = placement
            .tables
            .iter()
            .find(|t| t.input == input.name)
            .ok_or_else(|| format!("unbound input {}", input.name))?;
        if t.domain.trim().is_empty() || t.domain.contains(['=', '\0']) {
            return Err(format!("{}: invalid resource name", input.name));
        }
        let sql = branch(slot, input, t)?;
        if let Some(scan) = scans.iter_mut().find(|s| s.domain == t.domain) {
            scan.sql.push_str(" UNION ALL ");
            scan.sql.push_str(&sql);
            scan.slots.push(slot);
        } else {
            scans.push(Scan {
                domain: t.domain.clone(),
                slots: vec![slot],
                sql,
            });
        }
    }
    if scans.len() > 1 && placement.consistency == Consistency::SingleSnapshot {
        return Err("a single SQLite snapshot requires a single domain".into());
    }
    Ok(scans)
}
