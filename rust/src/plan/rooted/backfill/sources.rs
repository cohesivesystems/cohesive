//! Compile candidate current-owner queries from the *referring* path.
//! The target can be missing or remote. Only the tables we join must
//! share the publishing resource. Catalog qualification happens at build.
use super::bounded;
use crate::plan::Check;
use crate::plan::codec::{RootedSpec, placement::RootedTable};
use crate::sql::{Expr, Op, Select, Table, col, param};
use std::collections::BTreeMap;

#[derive(serde::Serialize)]
pub(crate) struct SourceRoute {
    pub(crate) sql: String,
    /// Each pair needs a leading, deterministic text B-tree key.
    pub(crate) indexes: Vec<(String, String)>,
}

// Acquisition has already validated every physical identifier and alias.
fn physical<'a>(table: &'a RootedTable, name: &'a str) -> &'a str {
    table
        .rename
        .iter()
        .find(|(field, _)| field == name)
        .map_or(name, |(_, column)| column)
}

pub(super) fn candidates(
    spec: &RootedSpec,
    root: &RootedTable,
    tables: &[RootedTable],
) -> Check<BTreeMap<String, SourceRoute>> {
    let mut routes = BTreeMap::new();
    let table = |t: &RootedTable, alias| Table::new(&t.table).in_schema("public").alias(alias);
    let id = col("r", physical(root, &spec.root.key)).binary_text();
    for child in std::iter::once(None).chain(spec.children.iter().map(Some)) {
        let edges = child.map_or(&spec.optional, |c| &c.optional);
        for edge in edges.iter().flatten() {
            let mut query = Select::from(table(root, "r"))
                .column(id.clone())
                .filter(id.clone().binary(Op::Gt, param("after")));
            let mut indexes = vec![];
            let (owner, alias) = if let Some(parent) = &edge.parent {
                // Bound the inverse to one local intermediate. A deeper or
                // remote path keeps its stored requests, including absent keys.
                let Some(first) = edges
                    .iter()
                    .flatten()
                    .find(|e| e.input.name == *parent && e.parent.is_none() && child.is_none())
                else {
                    continue;
                };
                let Some(p) = tables.iter().find(|t| t.input == *parent) else {
                    continue;
                };
                let link = physical(root, &first.foreign_key);
                indexes.push((root.table.clone(), link.to_owned()));
                let key = physical(p, &first.input.key);
                indexes.push((p.table.clone(), key.to_owned()));
                query = query
                    .join(table(p, "p"), col("r", link).eq(col("p", key)))
                    .group_by(id.clone());
                (p, "p")
            } else if let Some(c) = child {
                let p = tables
                    .iter()
                    .find(|t| t.input == c.input.name)
                    .ok_or("missing child binding")?;
                let parent = col("p", physical(p, &c.owner)).binary_text();
                query = query
                    .join(table(p, "p"), id.clone().eq(parent.clone()))
                    .filter(parent.binary(Op::Gt, param("after")))
                    .group_by(id.clone());
                (p, "p")
            } else {
                (root, "r")
            };
            let column = physical(owner, &edge.foreign_key);
            indexes.push((owner.table.clone(), column.to_owned()));
            let predicate = Expr::EqualAny(Box::new(col(alias, column)), Box::new(param("keys")));
            let sql = bounded(
                query.filter(predicate).order_by(id.clone()),
                &["after", "keys", "limit"],
            )?;
            routes.insert(edge.input.name.clone(), SourceRoute { sql, indexes });
        }
    }
    Ok(routes)
}
