//! Shared SQL construction for scoped lookups and groups. Bind logical fields
//! to validated physical identifiers. Dialects own encodings and grammar.
//! Only generated grammar, checked integer limits and escaped metadata become
//! syntax. Runtime parameters are allocated once in first-use order.
use super::{
    access::{Input, Lookup},
    placement::{Action, Admission, Parameter, RejectionCode, Stage, reject},
    wire::{Columns, Path},
    *,
};
use crate::plan::codec::placement::{Encoding, Statement, Table};
mod aggregate;
mod compose;
pub(super) mod page;
pub(in crate::plan) mod rooted;

use crate::sql as target;
pub use crate::sql::Dialect;
use target::{Cte, Expr as Sql, Order, Select, col, field, param};

// Keep the trusted partition distinct from every user argument, including
// an argument literally named "partition". One renderer owns all slot positions.
const PARTITION: &str = "partition";
const ARG: &str = "argument:";
fn argument(name: &str) -> Sql {
    Sql::Param(format!("{ARG}{name}"))
}

fn construction(e: target::Error) -> placement::Issue {
    let code = match e.code {
        target::Code::Identifier => RejectionCode::Identifier,
        target::Code::Label => RejectionCode::ResultLabel,
        target::Code::ObjectWidth => RejectionCode::ObjectWidth,
        target::Code::Parameter => RejectionCode::Predicate,
        _ => RejectionCode::NativeUnavailable,
    };
    reject(code, "root", e.detail)
}

fn statement(
    dialect: Dialect,
    query: Select,
    inputs: &[Cte],
    aggregate: Option<placement::AggregateContract>,
) -> Admission<Statement> {
    let (statement, keys) = query
        .compile_with(dialect, inputs)
        .map_err(construction)?
        .into_parts();
    let parameters = keys
        .into_iter()
        .map(|key| {
            if key == PARTITION {
                return Ok(Parameter::Partition);
            }
            key.strip_prefix(ARG)
                .map(|name| Parameter::Argument(name.to_owned()))
                .ok_or_else(|| reject(RejectionCode::Predicate, "root", "unbound SQL argument"))
        })
        .collect::<Admission<_>>()?;
    Ok(Statement {
        statement,
        parameters,
        aggregate,
    })
}

fn json_value(value: Sql, kind: &Kind) -> Sql {
    match kind {
        Kind::Optional(_) | Kind::Collection(_) | Kind::Object(_) => Sql::Json(Box::new(value)),
        Kind::Flag => Sql::JsonFlag(Box::new(value)),
        _ => value,
    }
}

impl Dialect {
    fn check_identifier(self, name: &str, node: &str) -> Admission<()> {
        self.identifier(name)
            .map_err(|e| reject(RejectionCode::Identifier, node, e.detail))
    }

    fn encoding(self, kind: &Kind) -> Option<Encoding> {
        match kind {
            Kind::Text | Kind::Enum(_) => Some(Encoding::Text),
            Kind::Integer => Some(Encoding::Int64),
            Kind::Flag => Some(match self {
                Self::Postgres => Encoding::Boolean,
                Self::Sqlite => Encoding::ZeroOne,
            }),
            _ => None,
        }
    }

    pub(super) fn validate(
        self,
        table: &Table,
        source: &Input<'_>,
        fields: &BTreeSet<usize>,
    ) -> Admission<()> {
        let node = &source.node;
        let ordinal = &table.ordinal;
        for s in [&table.namespace, &source.binding.relation, &ordinal.column] {
            self.check_identifier(s, node)?
        }
        if ordinal.nullable || !ordinal.unique_within_partition {
            return Err(reject(
                RejectionCode::OrderEvidence,
                node,
                "ordering needs a non-null, partition-unique ordinal",
            ));
        }
        let mut used = BTreeSet::from([self.normalize(&ordinal.column)]);
        let mut logical = BTreeSet::new();
        for c in &table.columns {
            self.check_identifier(&c.column, node)?;
            if !logical.insert(&c.field) || !used.insert(self.normalize(&c.column)) {
                return Err(reject(
                    RejectionCode::ColumnCollision,
                    node,
                    format!("ambiguous mapping for '{}'", c.field),
                ));
            }
        }
        for slot in [source.partition, source.key]
            .into_iter()
            .chain(fields.iter().copied())
        {
            let (field, kind) = &source.shape.0[slot];
            let c = table
                .columns
                .iter()
                .find(|c| &c.field == field)
                .ok_or_else(|| {
                    reject(
                        RejectionCode::MissingColumn,
                        node,
                        format!("missing mapping for '{field}'"),
                    )
                })?;
            if c.nullable || self.encoding(kind).as_ref() != Some(&c.encoding) {
                return Err(reject(
                    RejectionCode::ColumnContract,
                    node,
                    format!("'{field}' requires a non-null exact {kind:?} encoding"),
                ));
            }
        }
        Ok(())
    }

    pub(super) fn compile(
        self,
        table: &Table,
        plan: &Lookup<'_>,
        transfer: Option<(&BTreeSet<usize>, usize)>,
    ) -> Admission<Stage> {
        let left = Relation {
            source: &plan.left,
            table,
            alias: "l",
        };
        let base = Select::from(left.table()).filter(left.scope(Some(plan.arg), plan.flag));
        let (node, query) = if let Some((fields, rows)) = transfer {
            // A probe row proves overflow. Never publish a truncated prefix.
            let n = i64::try_from(rows)
                .ok()
                .and_then(|n| n.checked_add(1))
                .ok_or_else(|| {
                    reject(
                        RejectionCode::Limits,
                        "root.left",
                        "row probe is outside signed 64-bit limits",
                    )
                })?;
            (
                "root.left",
                fields
                    .iter()
                    .fold(base, |q, &i| q.column(left.column(i)))
                    .order_by(left.ordinal())
                    .limit(Sql::Number(n)),
            )
        } else {
            let fields = left.project(plan.required, None);
            let (mut q, ordinal) = left.project_join(base, fields, plan.join.as_ref());
            q = q.order_by(left.ordinal());
            if let Some(right) = ordinal {
                q = q.order_by(right);
            }
            ("root", q)
        };
        Ok(Stage {
            node: node.into(),
            location: plan.left.binding.domain.clone(),
            action: Action::Statement(statement(self, query, &[], None)?),
        })
    }
}

/// Only admitted schema metadata becomes syntax. Escape both delimiters
/// explicitly so session string-literal settings cannot change the parse.
/// Queries and DDL must have the same constants even in a generic plan.
#[cfg(feature = "databases")]
pub(crate) fn literal(value: &str) -> String {
    format!("E'{}'", value.replace('\\', "\\\\").replace('\'', "''"))
}

struct Relation<'a> {
    source: &'a Input<'a>,
    table: &'a Table,
    alias: &'static str,
}
impl Relation<'_> {
    fn table(&self) -> target::Table {
        target::Table::new(&self.source.binding.relation)
            .in_schema(&self.table.namespace)
            .alias(self.alias)
    }
    fn ordinal(&self) -> Sql {
        col(self.alias, &self.table.ordinal.column)
    }
    fn column(&self, slot: usize) -> Sql {
        col(self.alias, self.physical_name(slot))
    }
    fn field(&self, name: &str, slot: usize) -> (String, Sql) {
        (
            name.to_owned(),
            json_value(self.column(slot), &self.source.shape.0[slot].1),
        )
    }
    fn project(
        &self,
        cols: &Columns<Expr<Path>>,
        right: Option<&Relation<'_>>,
    ) -> Vec<(String, Sql)> {
        cols.iter()
            .map(|(name, e)| {
                let (source, slot) = match e {
                    Expr::Entity(p) => (self, p[0]),
                    Expr::Command(p) => (right.expect("matched projection"), p[0]),
                    _ => unreachable!("direct projections only"),
                };
                source.field(name, slot)
            })
            .collect()
    }
    fn partition(&self) -> Sql {
        self.column(self.source.partition)
            .binary_text()
            .eq(param(PARTITION))
    }
    fn scope(&self, arg: Option<&str>, flag: Option<(usize, bool)>) -> Sql {
        let mut guard = self.partition();
        if let Some(name) = arg {
            guard = guard.and(
                self.column(self.source.key)
                    .binary_text()
                    .eq(argument(name)),
            );
        }
        if let Some((slot, value)) = flag {
            guard = guard.and(self.column(slot).eq(Sql::Flag(value)));
        }
        guard
    }

    // A NULL ordinal witnesses a missing match, independently of the payload.
    // The partition check stays inside ON so an unmatched left row survives.
    fn project_join(
        &self,
        mut q: Select,
        mut fields: Vec<(String, Sql)>,
        join: Option<&access::Join<'_>>,
    ) -> (Select, Option<Sql>) {
        let mut ordinal = None;
        if let Some(j) = join {
            let (_, table) = j
                .right
                .binding
                .adapter
                .native()
                .expect("co-located native join");
            let right = Relation {
                source: &j.right,
                table,
                alias: "r",
            };
            let pair = self
                .column(j.left_key)
                .binary_text()
                .eq(right.column(j.right.key));
            q = q.left_join(right.table(), right.partition().and(pair));
            let body = Sql::JsonObject(self.project(j.matched, Some(&right)));
            let value = Sql::When(Box::new(right.ordinal().present()), Box::new(body));
            fields.push((j.label.to_owned(), Sql::Json(Box::new(value))));
            ordinal = Some(right.ordinal());
        }
        (q.column(Sql::JsonObject(fields)), ordinal)
    }

    fn physical_name(&self, slot: usize) -> &str {
        let name = self.source.name(slot);
        let c = self
            .table
            .columns
            .iter()
            .find(|c| c.field == name)
            .expect("validated field");
        &c.column
    }
}

#[test]
fn indexed_arguments_cannot_shadow_the_partition() {
    let mut query = Select::values()
        .column(param(PARTITION))
        .column(argument("partition"));
    for i in 0..64 {
        query = query.column(argument(&format!("key{i}")));
    }
    let query = query.column(param(PARTITION)).column(argument("partition"));
    let Ok(s) = statement(Dialect::Postgres, query, &[], None) else {
        panic!("valid command")
    };
    assert!(s.statement.ends_with("$66, $1, $2"));
    assert_eq!(s.parameters.len(), 66);
    assert_eq!(s.parameters[0], Parameter::Partition);
    assert_eq!(s.parameters[1], Parameter::Argument("partition".into()));
}
