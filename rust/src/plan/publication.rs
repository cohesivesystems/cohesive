//! Resolve a row-local publication against the exact linked root. A change to
//! one identity cannot affect another result in this profile.
use super::{
    Bindings, Check, Expr, Kind, Plan, Shape, Value,
    application::{Application, overlaps},
    infra::{
        BackfillPlan, Component, Durability, ImportPlan, Infrastructure, Placement, PublicationPlan,
    },
    model::check_target,
    validate_path,
};
use crate::sql::{Dialect, Expr as Sql, Op, Scalar, Select, Table, field, param};

/// Both backfill and trigger read the same checked projection. The GET reads
/// only the physical table, even if its row has been lost.
#[derive(Clone)]
pub(crate) struct Published {
    pub(crate) source: String,
    pub(crate) read: String,
}

impl PublicationPlan {
    pub(crate) fn root_id(&self) -> &str {
        &self.subject.id
    }
}

impl Published {
    pub(crate) fn prepare(
        app: &Application,
        i: &Infrastructure<Placement, ImportPlan, BackfillPlan, PublicationPlan>,
        pg: &super::infra::Postgres,
        p: &PublicationPlan,
    ) -> Check<Self> {
        check_target(&p.target)?;
        validate_path("publication", &p.path, false)?;
        let conflict = |path: &str| overlaps(path, &p.path, true);
        if p.source.is_empty()
            || p.path.ends_with('/')
            || p.path.contains("//")
            || p.key == p.value
            || p.key_column == p.value
            || p.subject.id.contains('\0')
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
        for name in [&p.table, &p.key_column, &p.value, &p.key] {
            Dialect::Postgres
                .identifier(name)
                .map_err(|e| e.to_string())?;
        }
        if pg.durability != Durability::Synchronous
            || i.placements.iter().any(|b| {
                b.subject.id == p.subject.id
                    && (b.resource != pg.connection || b.components != [Component::Scope])
            })
        {
            return Err(
                "publication requires synchronous PostgreSQL and scope partitioning".into(),
            );
        }
        let root = (0..app.roots.len())
            .map(|r| app.root(r))
            .find(|r| r.entity == p.subject.id)
            .ok_or("unknown publication root")?;
        if root.root_entity()?.revision != p.subject.revision {
            return Err("publication source revision mismatch".into());
        }
        let env = Bindings {
            state: &root.state,
            command: &Shape(vec![]),
            enums: &root.enums,
            arithmetic: false,
        };
        let bind = |e: &Expr<String>, k| scalar(root, env.checked(e.clone(), k)?);
        let fallback = bind(&p.otherwise, Kind::Integer)?;
        let cases = p
            .cases
            .iter()
            .map(|(test, v)| Ok((bind(test, Kind::Flag)?, bind(v, Kind::Integer)?)))
            .collect::<Check<Vec<_>>>()?;
        let value = if cases.is_empty() {
            fallback
        } else {
            Sql::Case(cases, Some(Box::new(fallback)))
        };
        let source = Select::from(Table::new("entities").in_schema("cohesive"))
            .project("id", field("key"))
            .project("amount", value.cast(Scalar::BigInt))
            .filter(field("root").eq(Sql::Text(root.entity.clone())))
            .filter(field("route").eq(Sql::TextArray(vec![Sql::Text(app.partition.clone())])));
        let read = Select::from(Table::new(&p.table).in_schema("public"))
            .column(field(&p.value))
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
            let ty = match k {
                Kind::Integer => Scalar::BigInt,
                Kind::Text | Kind::Enum(_) => Scalar::Text,
                Kind::Flag => Scalar::Boolean,
                _ => return Err("expected a required scalar".into()),
            };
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
