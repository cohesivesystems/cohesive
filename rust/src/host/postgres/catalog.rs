//! PostgreSQL acquisition for the entity store. The normalized-table SQL
//! adapter has different bindings. Here a row is a validated JSONB document
//! and the physical key includes the deployment's partition route.
use super::{Json, PostgresApplication, Result, Row, database, indexes};
use crate::host::SNAPSHOT_ROWS;
use crate::plan::query::{LedgerRead, QueryPlan, TextLookup};
use futures_util::TryStreamExt;
use sqlx::{AssertSqlSafe, SqlSafeStr, SqlStr};
use std::sync::Arc;

const FULL: &str = "SELECT root,key,route,body FROM cohesive.entities WHERE root=ANY($1) ORDER BY ordinal LIMIT $2";

pub(super) struct Catalog {
    roots: Vec<usize>,
    external: Option<SqlStr>,
    keyed: Option<SqlStr>,
    selective: Option<(SqlStr, Vec<LedgerRead>)>,
}

impl Catalog {
    pub(super) fn prepare(
        roots: Vec<usize>,
        q: &QueryPlan,
        app: &super::Application,
        remotes: &[crate::plan::realization::RemotePlan],
        tables: &[super::infra::ReadTable],
        placements: &[super::infra::Placement],
    ) -> Result<Self> {
        let external = crate::plan::query::tables::statement(q, tables)?
            .map(|sql| AssertSqlSafe(Arc::<str>::from(sql)).into_sql_str());
        // Mixed-authority queries always acquire snapshots. Make that decision
        // once so the explanation and execution see the same eligible paths.
        if roots
            .iter()
            .any(|&r| remotes.iter().any(|m| m.root == app.root(r).entity))
        {
            if external.is_some() {
                return Err("read tables require one PostgreSQL authority".into());
            }
            return Ok(Self {
                roots,
                external,
                keyed: None,
                selective: None,
            });
        }
        if external.is_some() {
            let keyed =
                crate::plan::query::tables::keyed_statement(q, tables, placements, &app.partition)?
                    .map(|sql| AssertSqlSafe(Arc::<str>::from(sql)).into_sql_str());
            return Ok(Self {
                roots,
                external,
                keyed,
                selective: None,
            });
        }
        // One LIMIT plus at most three bound parameters per scan. PostgreSQL encodes
        // the count in an unsigned 16-bit field.
        let selective = q
            .text_lookups()
            .filter(|keys| {
                keys.iter().any(|k| k.lookup().is_some())
                    && roots.iter().all(|&r| !app.root(r).entity.contains('\0'))
                    && keys.len() <= (u16::MAX as usize - 1) / 3
            })
            .filter(|keys| {
                !keys
                    .iter()
                    .filter_map(LedgerRead::lookup)
                    .any(|k| k.field.as_ref().is_some_and(|name| name.contains('\0')))
            })
            .map(|keys| (statement(&keys, &roots, app), keys));
        Ok(Self {
            roots,
            external,
            keyed: None,
            selective,
        })
    }

    /// Only predicates in the prepared SQL can benefit from a secondary index.
    pub(super) fn secondary_lookups(&self) -> impl Iterator<Item = (usize, &str)> {
        self.selective
            .iter()
            .flat_map(|(_, keys)| keys.iter().enumerate())
            .filter_map(|(slot, key)| Some((slot, key.lookup()?.field.as_deref()?)))
    }
}

/// PostgreSQL must recognize the partial predicate and JSONB expression
/// even after switching to a generic prepared plan. Inline escaped schema
/// constants only. Every request value, including routing, stays bound.
fn statement(keys: &[LedgerRead], roots: &[usize], app: &super::Application) -> SqlStr {
    let mut next = 2; // $1 is the candidate limit
    let mut branches = Vec::with_capacity(keys.len());
    for (lookup, &root) in keys.iter().zip(roots) {
        let predicate = match lookup {
            LedgerRead::Unused => continue,
            LedgerRead::Whole => indexes::predicate(&app.root(root).entity),
            LedgerRead::By(TextLookup {
                field: Some(field), ..
            }) => {
                let arg = next;
                next += 1;
                let owner = indexes::predicate(&app.root(root).entity);
                let key = indexes::expression(field);
                format!("{owner} AND {key}=${arg}")
            }
            LedgerRead::By(_) => {
                let (owner, arg, route) = (next, next + 1, next + 2);
                next += 3;
                format!("root=${owner} AND key=${arg} AND route=${route}")
            }
        };
        branches.push(format!(
            "SELECT root,key,route,body,ordinal FROM cohesive.entities WHERE {predicate}"
        ));
    }
    let branches = branches.join(" UNION ALL ");
    let sql = format!(
        "SELECT root,key,route,body FROM ({branches}) AS candidates ORDER BY ordinal LIMIT $1"
    );
    AssertSqlSafe(Arc::<str>::from(sql)).into_sql_str()
}

impl PostgresApplication {
    pub(super) async fn acquire_rows_in(
        &self,
        i: usize,
        q: &QueryPlan,
        args: Row,
        conn: Option<&mut sqlx::PgConnection>,
    ) -> Result<Vec<Row>> {
        let catalog = &self.sources[&i];
        let roots = &catalog.roots;
        let names = roots
            .iter()
            .map(|&r| self.app.root(r).entity.as_str())
            .filter(|id| !self.remotes.contains_key(*id));
        let mut tables = (0..q.source_ids().len())
            .map(|_| Vec::new())
            .collect::<Vec<_>>();
        // Arguments outside PostgreSQL text's domain require a snapshot.
        // Never retry after a provider failure.
        let selected = catalog.selective.as_ref().filter(|(_, keys)| {
            keys.iter()
                .filter_map(LedgerRead::lookup)
                .all(|k| k.argument(&args).is_some_and(|v| !v.contains('\0')))
        });
        let keyed = catalog
            .keyed
            .as_ref()
            .zip(TextLookup::single_argument(&args));
        let sql = if let Some((sql, _)) = keyed {
            sql.clone()
        } else {
            selected.map_or_else(
                || {
                    catalog
                        .external
                        .clone()
                        .unwrap_or_else(|| FULL.into_sql_str())
                },
                |(sql, _)| sql.clone(),
            )
        };
        let mut query = sqlx::query_as::<_, (String, String, Vec<String>, Json)>(sql);
        let limit = SNAPSHOT_ROWS as i64 + 1;
        if let Some((_, key)) = keyed {
            query = query.bind(key).bind(limit);
        } else if let Some((_, keys)) = selected {
            query = query.bind(limit);
            for (root, lookup) in names.zip(keys) {
                let Some(lookup) = lookup.lookup() else {
                    continue;
                };
                let arg = lookup.argument(&args).ok_or("expected text argument")?;
                query = match &lookup.field {
                    None => query.bind(root).bind(arg).bind(self.route(root, arg)),
                    Some(_) => query.bind(arg),
                };
            }
        } else {
            query = query.bind(names.collect::<Vec<_>>()).bind(limit);
        }
        let mut stream = match conn {
            Some(c) => query.fetch(c),
            None => query.fetch(&self.pool),
        };
        let mut remaining = SNAPSHOT_ROWS;
        let mut external_keys = std::collections::BTreeSet::new();
        while let Some((root, key, route, body)) = stream.try_next().await.map_err(database)? {
            remaining = remaining
                .checked_sub(1)
                .ok_or_else(|| format!("{}: snapshot exceeds {SNAPSHOT_ROWS} rows", q.id()))?;
            let j = q
                .source_ids()
                .position(|s| s == root)
                .ok_or("unexpected query source")?;
            // Ordinary catalogs retain one repository slot per query source.
            let repository = if catalog.external.is_none() {
                Some(roots[j])
            } else {
                roots
                    .iter()
                    .copied()
                    .find(|&r| self.app.root(r).entity == root)
            };
            if let Some(r) = repository {
                if route != self.route(&root, &key) {
                    return Err("stored entity outside its admitted partition".into());
                }
                tables[j].push(self.app.decode(self.app.root(r), &key, body)?);
            } else {
                if !external_keys.insert((j, key.clone())) {
                    return Err(format!("{root}: duplicate read table key"));
                }
                tables[j].push(q.read_table_row(j, super::object(body)?, key, self.partition())?);
            }
        }
        drop(stream);
        for remote in self.remotes.values().filter(|r| r.reads.contains(&i)) {
            let j = roots
                .iter()
                .position(|&r| self.app.root(r).entity == remote.root)
                .ok_or("unresolved remote scan")?;
            for (key, body) in remote.snapshot().await? {
                remaining = remaining
                    .checked_sub(1)
                    .ok_or("mixed snapshot row limit exceeded")?;
                tables[j].push(self.app.decode(self.app.root(roots[j]), &key, body)?);
            }
        }
        q.evaluate_rows(&args, &tables)
    }
}
