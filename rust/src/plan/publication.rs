//! Resolve a row-local publication against the exact linked root. A change to
//! one identity cannot affect another result in this profile.
use super::{
    Check, Expr, Plan, Value,
    application::{Action, Application, overlaps},
    infra::{
        BackfillPlan, Component, Durability, ImportPlan, Infrastructure, Placement, PublicationPlan,
    },
    query::sql::scalar as sql_type,
    validate_path,
};
use crate::sql::{Dialect, Expr as Sql, Op, Scalar, Select, Table, field, param};

/// Both backfill and trigger read the same checked projection. The GET reads
/// only the physical table, even if its row has been lost.
#[derive(Clone)]
pub(crate) struct Published {
    pub(crate) source: String,
    pub(crate) read: String,
    /// Non-key columns and PostgreSQL catalog types, in projection order.
    pub(crate) values: Vec<(String, &'static str)>,
}

impl PublicationPlan {
    pub(crate) fn root_id(&self) -> &str {
        &self.query.target
    }
}

impl Published {
    pub(crate) fn prepare(
        app: &Application,
        i: &Infrastructure<Placement, ImportPlan, BackfillPlan, PublicationPlan>,
        pg: &super::infra::Postgres,
        p: &PublicationPlan,
    ) -> Check<Self> {
        let q = &p.query;
        validate_path("publication", &p.path, false)?;
        let conflict = |path: &str| overlaps(path, &p.path, true);
        if p.source.is_empty()
            || p.path.ends_with('/')
            || p.path.contains("//")
            || q.target.contains('\0')
            || app.routes.iter().any(|r| conflict(&r.path))
            || i.read_tables.iter().flatten().any(|t| t.table == p.table)
            || i.backfill.as_ref().is_some_and(|b| {
                b.table == p.table
                    || conflict(&b.path)
                    || conflict(&format!("{}/pause", b.path))
                    || conflict(&format!("{}/resume", b.path))
            })
        {
            return Err("invalid or conflicting publication binding".into());
        }
        for name in [&p.table, &p.key_column, &p.key] {
            Dialect::Postgres
                .identifier(name)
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
        let root = (0..app.roots.len())
            .map(|r| app.root(r))
            .find(|r| r.entity == q.target)
            .ok_or("unknown publication root")?;
        let prepared =
            q.clone()
                .prepare(&root.entity, root.domain.as_ref(), &root.state, &root.enums)?;
        for op in &app.ops {
            if let Action::Query(existing) = &op.action
                && existing.id == q.id
                && (op.revision != q.revision
                    || app.root(op.root).entity != q.target
                    || existing != &prepared)
            {
                return Err("conflicting publication query definition".into());
            }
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
        for ((label, kind), e) in prepared.result.0.into_iter().zip(prepared.fields) {
            if label == p.key {
                output.push((label, field(&p.key_column)));
                continue;
            }
            if label == p.key_column {
                return Err("duplicate publication column".into());
            }
            let ty = sql_type(&kind);
            let catalog = match ty {
                Scalar::BigInt => "int8",
                Scalar::Boolean => "bool",
                Scalar::Text => "text",
                _ => return Err("expected scalar publication column".into()),
            };
            source = source.project(&format!("v{}", values.len()), scalar(root, e)?.cast(ty));
            output.push((label.clone(), field(&label)));
            values.push((label, catalog));
        }
        if values.is_empty() {
            return Err("publication requires a non-key field".into());
        }
        let read = Select::from(Table::new(&p.table).in_schema("public"))
            .column(Sql::JsonObject(output))
            .filter(field(&p.key_column).eq(param("id")));
        let compile = |q: Select, slots: &[&str]| -> Check<String> {
            let t = q.compile(Dialect::Postgres).map_err(|e| e.to_string())?;
            if t.parameters() != slots {
                return Err("invalid publication bindings".into());
            }
            Ok(t.into_parts().0)
        };
        Ok(Self {
            source: compile(source, &[])?,
            read: compile(read, &["id"])?,
            values,
        })
    }
}

// Bindings already checked every operand and resolved enum cases to wire
// tokens. Use ordinal text equality even under a locale-sensitive database.
fn scalar(root: &Plan, e: Expr<usize>) -> Check<Sql> {
    let lower = |x: Box<_>| scalar(root, *x);
    Ok(match e {
        Expr::Entity(i) => {
            let (name, k) = &root.state.0[i];
            let ty = sql_type(k);
            let x = Sql::JsonMember(Box::new(field("body")), name.clone(), ty);
            if matches!(ty, Scalar::Text) {
                x.binary_text()
            } else {
                x
            }
        }
        Expr::Lit(Value::Integer(n)) => Sql::Number(n),
        Expr::Lit(Value::Flag(b)) => Sql::Flag(b),
        Expr::Lit(Value::Text(s)) => Sql::Text(s).binary_text(),
        Expr::Eq(a, b) => lower(a)?.eq(lower(b)?),
        Expr::Le(a, b) => lower(a)?.binary(Op::Le, lower(b)?),
        Expr::Both(a, b) => lower(a)?.and(lower(b)?),
        Expr::Choose(t, a, b) => Sql::Case(vec![(lower(t)?, lower(a)?)], Some(Box::new(lower(b)?))),
        _ => return Err("unsupported publication expression".into()),
    })
}
