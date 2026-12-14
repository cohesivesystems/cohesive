//! PostgreSQL ordered-key recipe. Match the *whole* admitted subtree before
//! producing a statement. No residual predicate, implicit scan or nested
//! remote loop is available. Both scopes are supplied by the same $1.
use super::{
    batch::Batch,
    placement::{Action, Binding, Limits, Method, Stage},
    wire::{Columns, Path},
    *,
};

type Scalar = Expr<Path>;

fn ident(s: &str) -> Check<String> {
    if s.is_empty() || s.len() > 63 || !s.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_') {
        return Err(format!("unsupported SQL identifier '{s}'"));
    }
    Ok(format!("\"{s}\""))
}

struct Input<'a> {
    index: usize,
    mapping: &'a Binding,
    shape: &'a Shape,
    partition: usize,
    key: usize,
    alias: &'static str,
}

impl Input<'_> {
    fn field(&self, slot: usize) -> Check<String> {
        let name = &self.shape.0[slot].0;
        Ok(format!("{}.{}", self.alias, ident(name)?))
    }

    fn relation(&self) -> Check<String> {
        if self.shape.0.iter().any(|(n, _)| n == "__ordinal") {
            return Err("reserved physical order column __ordinal".into());
        }
        Ok(format!(
            "public.{} AS {}",
            ident(&self.mapping.relation)?,
            self.alias
        ))
    }

    fn scope(&self) -> Check<String> {
        Ok(format!(
            "{} COLLATE \"C\" = $1",
            self.field(self.partition)?
        ))
    }

    fn transfer(&self, slots: &BTreeSet<usize>) -> Check<Vec<String>> {
        slots
            .iter()
            .map(|&slot| {
                let field = &self.shape.0[slot].0;
                if !self.mapping.transfer.contains(field) {
                    return Err(format!(
                        "{}: transfer denied for '{field}'",
                        self.mapping.id
                    ));
                }
                Ok(field.clone())
            })
            .collect()
    }
}

struct Join<'a> {
    right: Input<'a>,
    left_key: usize,
    label: &'a str,
    matched: &'a Columns<Scalar>,
}

pub(super) struct Access<'a> {
    left: Input<'a>,
    join: Option<Join<'a>>,
    required: &'a Columns<Scalar>,
    arg: &'a str,
}

fn equality(p: &Scalar) -> Check<(usize, usize)> {
    if let Expr::Eq(a, b) = p {
        let (a, b) = match (&**a, &**b) {
            (Expr::Entity(a), Expr::Command(b)) | (Expr::Command(b), Expr::Entity(a)) => (a, b),
            _ => return Err("expected equality between the two bindings".into()),
        };
        if let ([x], [y]) = (a.as_slice(), b.as_slice()) {
            return Ok((*x, *y));
        }
    }
    Err("requires direct indexed field equality".into())
}

impl<'a> Access<'a> {
    pub(super) fn resolve(q: &'a QueryPlan, bindings: &BTreeMap<&str, &'a Binding>) -> Check<Self> {
        use Node::*;
        let input = |n: &Prepared, key: usize, alias: &'static str| {
            let Scan(index) = n else {
                return Err(format!("{alias}: derived input lacks a remote lowering"));
            };
            let source = &q.sources[*index];
            let id = &source.entity.id;
            let mapping = *bindings
                .get(id.as_str())
                .ok_or_else(|| format!("unbound source '{id}'"))?;
            mapping.validate(q, *index, key)?;
            Ok(Input {
                index: *index,
                mapping,
                shape: &source.entity.fields,
                partition: source.partition,
                key,
                alias,
            })
        };
        let (driver, required, join) = match &q.plan {
            Project(driver, cols) => (driver, cols, None),
            LeftJoin(label, driver, r, p, cols, matched) => {
                let (left_key, key) = equality(p)?;
                let right = input(r, key, "r")?;
                (
                    driver,
                    cols,
                    Some(Join {
                        right,
                        left_key,
                        label,
                        matched,
                    }),
                )
            }
            Bind(..) => {
                return Err(
                    "correlation requires bounded decorrelation before remote execution".into(),
                );
            }
            Group(..) => return Err("no qualified remote aggregation strategy".into()),
            _ => return Err("remote plan requires a scoped projection or left join".into()),
        };
        let Filter(scan, p) = &**driver else {
            return Err(match &**driver {
                Bind(..) => "correlated driver requires bounded decorrelation",
                Group(..) => "no qualified remote aggregation strategy",
                _ => "unrestricted remote scans and derived drivers are unavailable",
            }
            .into());
        };
        let (key, param) = equality(p)?;
        let left = input(scan, key, "l")?;
        if !left.mapping.supports(Method::ScopedLookup) || left.shape.0[key].1 != Kind::Text {
            return Err("driver requires an indexed PostgreSQL text key".into());
        }
        if let Some(j) = &join
            && j.right.shape.0[j.right.key].1 != Kind::Text
        {
            return Err("join requires text keys".into());
        }
        Ok(Self {
            left,
            join,
            required,
            arg: &q.params.0[param].0,
        })
    }

    fn predicate(&self) -> Check<String> {
        Ok(format!(
            "{} AND {} COLLATE \"C\" = $2",
            self.left.scope()?,
            self.left.field(self.left.key)?
        ))
    }

    fn stage(&self, statement: String, node: &'static str) -> Stage {
        Stage {
            node,
            location: self.left.mapping.domain.clone(),
            action: Action::Statement {
                statement,
                parameters: ["$partition".into(), self.arg.into()],
            },
        }
    }

    pub(super) fn statement(&self) -> Check<Stage> {
        // Restrict this renderer to flat copy projections. Labels and column
        // names pass the same ASCII check before appearing in SQL.
        let mut fields = Vec::new();
        let mut from = self.left.relation()?;
        let mut order = "l.__ordinal".to_owned();
        let projection =
            |cols: &Columns<Scalar>, right: Option<&Input<'_>>| -> Check<Vec<String>> {
                cols.iter()
                    .map(|(name, expr)| {
                        ident(name)?;
                        let field = match expr {
                            Expr::Entity(p) => self.left.field(p[0])?,
                            Expr::Command(p) => right
                                .ok_or("parameter projection unsupported")?
                                .field(p[0])?,
                            _ => return Err("statement requires direct column projections".into()),
                        };
                        Ok(format!("'{name}', {field}"))
                    })
                    .collect()
            };
        if let Some(j) = &self.join {
            let right = &j.right;
            if !right.mapping.supports(Method::OrderedLeftJoin)
                || right.mapping.domain != self.left.mapping.domain
                || right.mapping.profile != self.left.mapping.profile
            {
                return Err("left join needs one PostgreSQL execution domain and profile".into());
            }
            ident(j.label)?;
            let matched = projection(j.matched, Some(right))?.join(", ");
            fields.push(format!(
                "'{}', CASE WHEN r.__ordinal IS NOT NULL THEN jsonb_build_object({matched}) END",
                j.label
            ));
            from += &format!(
                " LEFT JOIN {} ON {} AND {} COLLATE \"C\" = {}",
                right.relation()?,
                right.scope()?,
                self.left.field(j.left_key)?,
                right.field(right.key)?
            );
            order.push_str(", r.__ordinal");
        }
        fields.extend(projection(self.required, None)?);
        if fields.len() > 50 || self.join.as_ref().is_some_and(|j| j.matched.len() > 50) {
            return Err("PostgreSQL JSON object argument limit exceeded".into());
        }
        Ok(self.stage(
            format!(
                "SELECT jsonb_build_object({}) FROM {from} WHERE {} ORDER BY {order}",
                fields.join(", "),
                self.predicate()?
            ),
            "root",
        ))
    }

    pub(super) fn split(&self, limits: Limits) -> Check<(Batch, Vec<Stage>)> {
        limits.validate()?;
        let j = self
            .join
            .as_ref()
            .ok_or("batch strategy requires a left join")?;
        let r = &j.right;
        if !r.mapping.supports(Method::PartitionBatch)
            || self.left.mapping.domain == r.mapping.domain
        {
            return Err("requires an independent partition-batch reader".into());
        }
        let mut left = BTreeSet::from([j.left_key]);
        let mut right = BTreeSet::from([r.key]);
        for (_, e) in self.required.iter().chain(j.matched) {
            match e {
                Expr::Entity(p) => {
                    left.insert(p[0]);
                }
                Expr::Command(p) => {
                    right.insert(p[0]);
                }
                _ => return Err("split requires direct column projections".into()),
            }
        }
        let lfields = self.left.transfer(&left)?;
        let rfields = r.transfer(&right)?;
        let columns = left
            .iter()
            .map(|&i| self.left.field(i))
            .collect::<Check<Vec<_>>>()?
            .join(", ");
        let statement = format!(
            "SELECT {columns} FROM {} WHERE {} ORDER BY l.__ordinal",
            self.left.relation()?,
            self.predicate()?
        );
        let steps = vec![
            self.stage(statement, "root.left"),
            Stage::local("root.left", Action::Transfer { fields: lfields }),
            Stage::local(
                "root",
                Action::DistinctKeys {
                    field: self.left.shape.0[j.left_key].0.clone(),
                },
            ),
            Stage {
                node: "root.right",
                location: r.mapping.domain.clone(),
                action: Action::PartitionBatch {
                    key: r.shape.0[r.key].0.clone(),
                    batch_size: limits.batch_size,
                    fields: rfields,
                },
            },
            Stage::local(
                "root",
                Action::OrderedLeftJoin {
                    limits,
                    work_limit: QueryPlan::WORK_LIMIT,
                },
            ),
        ];
        Ok((
            Batch {
                limits,
                left,
                right,
                left_key: j.left_key,
                right_key: r.key,
                source: r.index,
            },
            steps,
        ))
    }
}
