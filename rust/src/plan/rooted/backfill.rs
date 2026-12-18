//! Compile the acquisition order from the rooted mapping, independently
//! of PostgreSQL generation storage. Keep one query per collection to avoid
//! multiplying nested rows or cutting a root in the middle of a page.
use super::{Artifact, Check, Exact, Json, RootedPlan, json};
#[cfg(feature = "databases")]
use super::{Mapped, Object, Window};
use crate::plan::{codec::RootedBackfill, query::sql::rooted::acquisition};
use crate::sql::{Dialect, Expr, Op, Select, col, param};

/// A checked rooted projection with bounded PostgreSQL acquisition.
pub struct BackfillPlan {
    mapping: RootedPlan,
    domain: String,
    pub(crate) table: String,
    pub(crate) key: String,
    pub(crate) first: String,
    pub(crate) after: String,
    pub(crate) children: Vec<String>,
    pub(crate) max_roots: i64,
    pub(crate) source_rows: i64,
}

// Assert the binding contract at preparation, never per page.
fn bounded(query: Select, slots: &[&str]) -> Check<String> {
    let sql = query
        .limit(param("limit"))
        .compile(Dialect::Postgres)
        .map_err(|e| e.to_string())?;
    if sql.parameters() != slots {
        return Err("unexpected backfill parameter layout".into());
    }
    Ok(sql.into_parts().0)
}

impl BackfillPlan {
    /// Admit an exact Lean artifact and prepare all SQL before connecting.
    /// # Errors
    /// Rejects lookups, competing placements, ambiguous bindings and unsafe bounds.
    pub fn load(bytes: &[u8]) -> Check<Self> {
        let frame = Artifact::decode(bytes)?;
        let Exact(raw) =
            serde_json::from_str(frame.model.get()).map_err(|e| format!("backfill: {e}"))?;
        let RootedBackfill {
            mapping,
            tables,
            max_roots,
            source_rows,
        } = serde_json::from_value(raw).map_err(|e| format!("backfill: {e}"))?;
        let mapping = RootedPlan::prepare(mapping, frame.sha256)?;
        let spec = &mapping.spec;
        if spec.sqlite.is_some() || spec.page.is_some() || !spec.lookups.is_empty() {
            return Err("backfill requires unplaced roots and direct collections".into());
        }
        if !(1..=i32::MAX as u64).contains(&max_roots)
            || !(1..i32::MAX as u64).contains(&source_rows)
        {
            return Err("invalid backfill bounds".into());
        }
        if tables.len() != spec.inputs().count()
            || tables.iter().any(|t| t.domain != tables[0].domain)
        {
            return Err("expected one table per input in one PostgreSQL resource".into());
        }
        let binding = |name: &str| {
            tables
                .iter()
                .find(|t| t.input == name)
                .ok_or_else(|| format!("unbound input {name}"))
        };
        let root = binding(&spec.root.name)?;
        let (key, scan) = acquisition(root, &spec.root, None)?;
        let id = col("t", &key).binary_text();
        let scan = scan.order_by(id.clone());
        let first = bounded(scan.clone(), &["limit"])?;
        let after = bounded(
            scan.filter(id.binary(Op::Gt, param("after"))),
            &["after", "limit"],
        )?;
        let mut children = Vec::new();
        for child in &spec.children {
            let (owner, query) = acquisition(
                binding(&child.input.name)?,
                &child.input,
                Some(&child.owner),
            )?;
            let predicate = Expr::EqualAny(
                Box::new(col("t", &owner).binary_text()),
                Box::new(param("owners")),
            );
            children.push(bounded(query.filter(predicate), &["owners", "limit"])?);
        }
        Ok(Self {
            mapping,
            domain: root.domain.clone(),
            table: root.table.clone(),
            key,
            first,
            after,
            children,
            max_roots: max_roots as i64,
            source_rows: source_rows as i64,
        })
    }

    /// Resource required for both acquisition and publication.
    pub fn domain(&self) -> &str {
        &self.domain
    }

    /// Exact artifact digest used to isolate generations of this view.
    pub fn revision(&self) -> &str {
        &self.mapping.revision
    }

    /// Inspect physical SQL, page budgets and the mapping without connecting.
    pub fn explain(&self) -> Json {
        json!({"mapping":self.mapping.spec,"revision":self.revision(),"domain":self.domain,
            "table":self.table,"key":self.key,"maxRoots":self.max_roots,"sourceRows":self.source_rows,
            "first":self.first,"after":self.after,"children":self.children})
    }

    #[cfg(feature = "databases")]
    pub(crate) fn keys(&self, roots: &[Json]) -> Check<Vec<String>> {
        let key = &self.mapping.spec.root.key;
        roots
            .iter()
            .map(|r| {
                r[key]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .map(str::to_owned)
                    .ok_or_else(|| format!("invalid root identity {key}"))
            })
            .collect()
    }

    #[cfg(feature = "databases")]
    pub(crate) fn project(&self, roots: Vec<Json>, children: Vec<Vec<Json>>) -> Check<Vec<Json>> {
        let spec = &self.mapping.spec;
        let count = roots.len();
        let mut snapshot = Object::new();
        snapshot.insert(spec.root.name.clone(), Json::Array(roots));
        for (child, rows) in spec.children.iter().zip(children) {
            snapshot.insert(child.input.name.clone(), Json::Array(rows));
        }
        match self.mapping.evaluate(&snapshot, &[], Window::all(), &[])? {
            Mapped::Rows { rows, .. } if rows.len() == count => Ok(rows),
            _ => Err("expected one document per root".into()),
        }
    }
}
