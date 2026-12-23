//! Fold a complete flat relation into ordered groups. Visibility and take only
//! affect the list. Detail observes the same competition, including hidden keys.
use super::*;
use crate::plan::{
    MAX_SAFE, application::Application, infra::GroupPolicy, ordinal, query::QueryPlan,
};

pub(crate) struct Groups {
    key: Path,
    rank: Path,
    visible: Path,
    order: Path,
    header: Columns,
    items: Columns,
    width: usize,
}

impl Groups {
    pub(crate) fn bind(
        app: &Application,
        policy: &GroupPolicy,
        model: &str,
    ) -> Check<(Self, QueryPlan)> {
        super::super::validate_path("GET", &policy.path, false)?;
        if policy.path.contains("//")
            || policy.path.ends_with('/')
            || policy.collection.is_empty()
            || policy.header.is_empty()
            || policy.columns.is_empty()
            || policy.take == 0
            || policy.take > policy.max_rows
            || policy.max_rows > QueryPlan::WORK_LIMIT as u64
            || policy.max_bytes == 0
        {
            return Err("invalid grouped view limits or projection".into());
        }
        let q = QueryPlan::embedded(model)?;
        if app.ops.iter().any(|op| op.id == q.id()) {
            return Err("ambiguous grouped query identity".into());
        }
        let shape = &q.result;
        for (_, kind) in &shape.0 {
            kind.scalar()?;
        }
        let field = |path: &Vec<String>, expected| {
            let (slot, kind) = path.clone().resolve(shape)?;
            if kind != expected {
                return Err(format!("wrong grouped field type for {path:?}"));
            }
            Ok(slot)
        };
        Ok((
            Self {
                key: field(&policy.key, Kind::Text)?,
                rank: field(&policy.descending, Kind::Integer)?,
                visible: field(&policy.visible, Kind::Flag)?,
                order: field(&policy.order_by, Kind::Text)?,
                header: columns(shape, policy.header.clone(), Some(&policy.collection))?,
                items: columns(shape, policy.columns.clone(), None)?,
                width: shape.0.len(),
            },
            q,
        ))
    }

    pub(crate) fn project(
        &self,
        policy: &GroupPolicy,
        rows: &[Row],
        detail: Option<&str>,
    ) -> Check<Projected> {
        let mut sorted = Vec::with_capacity(rows.len());
        for row in rows {
            if row.len() != self.width {
                return Err("wrong grouped row width".into());
            }
            let (Value::Text(id), Value::Integer(rank), Value::Flag(show), Value::Text(order)) = (
                self.key.read(row),
                self.rank.read(row),
                self.visible.read(row),
                self.order.read(row),
            ) else {
                return Err("invalid group keys".into());
            };
            sorted.push((id, *rank, *show, order, row));
        }
        sorted.sort_unstable_by(|a, b| ordinal(a.0, b.0).then_with(|| ordinal(a.3, b.3)));
        let mut groups = Vec::new();
        for group in sorted.chunk_by(|a, b| a.0 == b.0) {
            let (id, rank, show, _, first) = group[0];
            let header = fields(&self.header, first)?;
            if group.windows(2).any(|pair| pair[0].3 == pair[1].3) {
                return Err("ambiguous group item order".into());
            }
            for &(_, r, v, _, row) in &group[1..] {
                if r != rank || v != show || fields(&self.header, row)? != header {
                    return Err("inconsistent grouped header".into());
                }
            }
            if detail.map_or(show, |d| d == id) {
                groups.push((rank, header, group));
            }
        }
        // Equal ranks retain the ordinal key order established above.
        groups.sort_by_key(|g| std::cmp::Reverse(g.0));
        let mut output = Vec::new();
        for (_, mut header, group) in groups.into_iter().take(policy.take as usize) {
            let items = group
                .iter()
                .map(|x| fields(&self.items, x.4).map(Json::Object))
                .collect::<Check<_>>()?;
            header.insert(policy.collection.clone(), Json::Array(items));
            output.push(Json::Object(header));
        }
        Ok(if detail.is_some() {
            output.pop().map_or(Projected::Missing, Projected::Body)
        } else {
            Projected::Body(Json::Array(output))
        })
    }
}

// Flat SQL rows can carry exact scaled quantities wider than the i32 page profile.
fn fields(columns: &Columns, row: &Row) -> Check<Map<String, Json>> {
    columns
        .iter()
        .map(|(name, field)| {
            let v = field
                .project(row, &mut 0, |v| {
                    if matches!(v, Value::Integer(n) if n.unsigned_abs() > MAX_SAFE) {
                        return Err("outside exact JSON integer range".into());
                    }
                    serde_json::to_value(v).map_err(|e| e.to_string())
                })
                .map_err(|_| format!("invalid grouped field {name}"))?;
            Ok((name.clone(), v))
        })
        .collect()
}
