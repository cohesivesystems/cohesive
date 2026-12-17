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

/// SQL grammar, parameter conventions and result encodings of a placed query.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Dialect {
    /// PostgreSQL with signed bigint and native Boolean parameters.
    Postgres,
    /// SQLite with integer flags and signed integer parameters.
    Sqlite,
}

impl Dialect {
    fn check_identifier(self, name: &str, node: &str) -> Admission<()> {
        if name.trim().is_empty()
            || name.contains('\0')
            || (self == Self::Postgres && name.len() > 63)
        {
            return Err(reject(
                RejectionCode::Identifier,
                node,
                format!("invalid physical identifier {name:?}"),
            ));
        }
        Ok(())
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
        let normalize = |name: &str| match self {
            Self::Postgres => name.to_owned(),
            Self::Sqlite => name.to_ascii_lowercase(),
        };
        let mut used = BTreeSet::from([normalize(&ordinal.column)]);
        let mut logical = BTreeSet::new();
        for c in &table.columns {
            self.check_identifier(&c.column, node)?;
            if !logical.insert(&c.field) || !used.insert(normalize(&c.column)) {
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

    fn flag(self, value: bool) -> String {
        match self {
            Self::Sqlite => u8::from(value).to_string(),
            Self::Postgres => value.to_string(),
        }
    }

    fn binary(self, lhs: String) -> String {
        let collation = match self {
            Self::Postgres => "\"C\"",
            Self::Sqlite => "BINARY",
        };
        format!("{lhs} COLLATE {collation}")
    }

    fn equality(self, lhs: String, rhs: String) -> String {
        format!("{} = {rhs}", self.binary(lhs))
    }

    fn json_value(self, value: String, kind: &Kind) -> String {
        if self == Self::Sqlite
            && matches!(
                kind,
                Kind::Optional(_) | Kind::Collection(_) | Kind::Object(_)
            )
        {
            format!("json({value})")
        } else if self == Self::Sqlite && *kind == Kind::Flag {
            format!("json(CASE WHEN {value} THEN 'true' ELSE 'false' END)")
        } else {
            value
        }
    }

    fn object(self, fields: Vec<String>) -> Admission<String> {
        // Keep both profiles within the common 100-argument JSON constructor.
        if fields.len() > 50 {
            return Err(reject(
                RejectionCode::ObjectWidth,
                "root",
                "JSON object argument limit exceeded",
            ));
        }
        let name = match self {
            Self::Postgres => "jsonb_build_object",
            Self::Sqlite => "json_object",
        };
        Ok(format!("{name}({})", fields.join(", ")))
    }

    // Logical labels are text, never identifiers. Escape backslashes in
    // PostgreSQL escape strings independently of standard_conforming_strings.
    fn label(self, name: &str) -> Admission<String> {
        if name.contains('\0') {
            return Err(reject(
                RejectionCode::ResultLabel,
                "root",
                "NUL in SQL result label",
            ));
        }
        let text = name.replace('\'', "''");
        Ok(match self {
            Self::Postgres => format!("E'{}'", text.replace('\\', "\\\\")),
            Self::Sqlite => format!("'{text}'"),
        })
    }

    // Use the same partition guard and presence marker in both access paths.
    fn left_join(
        self,
        left: &Relation<'_>,
        j: &access::Join<'_>,
        slots: &mut Slots,
    ) -> Admission<(String, String, String)> {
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
        let on = self.equality(
            right.column(j.right.partition),
            slots.bind(Parameter::Partition),
        );
        let pair = self.equality(left.column(j.left_key), right.column(j.right.key));
        let clause = format!(" LEFT JOIN {} ON {on} AND {pair}", right.table_name());

        let body = self.object(left.project(self, j.matched, Some(&right))?)?;
        let mut value = format!("CASE WHEN {} IS NOT NULL THEN {body} END", right.ordinal());
        if self == Self::Sqlite {
            value = format!("json({value})");
        }
        Ok((
            clause,
            right.ordinal(),
            format!("{}, {value}", self.label(j.label)?),
        ))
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
        let mut slots = Slots::default();
        let predicate = left.predicate(self, &mut slots, Some(plan.arg), plan.flag);
        let mut from = left.table_name();
        let mut order = left.ordinal();
        let (node, select, probe) = if let Some((fields, rows)) = transfer {
            // A probe row proves overflow. A consumer must reject it, never
            // publish the prefix. The fixture executor charges before append.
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
            let select = fields
                .iter()
                .map(|&i| left.column(i))
                .collect::<Vec<_>>()
                .join(", ");
            ("root.left", select, format!(" LIMIT {n}"))
        } else {
            let mut fields = left.project(self, plan.required, None)?;
            if let Some(j) = &plan.join {
                let (clause, ordinal, item) = self.left_join(&left, j, &mut slots)?;
                from += &clause;
                order += &format!(", {ordinal}");
                fields.push(item);
            }
            ("root", self.object(fields)?, String::new())
        };
        let statement =
            format!("SELECT {select} FROM {from} WHERE {predicate} ORDER BY {order}{probe}");
        Ok(Stage {
            node: node.into(),
            location: plan.left.binding.domain.clone(),
            action: Action::Statement(Statement {
                statement,
                parameters: slots.0,
                aggregate: None,
            }),
        })
    }
}

#[derive(Default)]
struct Slots(Vec<Parameter>);
impl Slots {
    fn bind(&mut self, param: Parameter) -> String {
        let position = self.0.iter().position(|p| p == &param).unwrap_or_else(|| {
            self.0.push(param);
            self.0.len() - 1
        });
        format!("${}", position + 1)
    }
}

/// Only admitted schema metadata becomes syntax. Escape both delimiters
/// explicitly so session string-literal settings cannot change the parse.
/// Queries and DDL must have the same constants even in a generic plan.
#[cfg(feature = "databases")]
pub(crate) fn literal(value: &str) -> String {
    format!("E'{}'", value.replace('\\', "\\\\").replace('\'', "''"))
}

pub(crate) fn quoted(name: &str) -> String {
    format!("\"{}\"", name.replace('"', "\"\""))
}

struct Relation<'a> {
    source: &'a Input<'a>,
    table: &'a Table,
    alias: &'static str,
}
impl Relation<'_> {
    fn table_name(&self) -> String {
        format!(
            "{}.{} AS {}",
            quoted(&self.table.namespace),
            quoted(&self.source.binding.relation),
            self.alias
        )
    }
    fn ordinal(&self) -> String {
        format!("{}.{}", self.alias, quoted(&self.table.ordinal.column))
    }
    fn project(
        &self,
        dialect: Dialect,
        cols: &Columns<Expr<Path>>,
        right: Option<&Relation<'_>>,
    ) -> Admission<Vec<String>> {
        cols.iter()
            .map(|(name, e)| {
                let (source, slot) = match e {
                    Expr::Entity(p) => (self, p[0]),
                    Expr::Command(p) => (right.expect("matched projection"), p[0]),
                    _ => unreachable!("direct projections only"),
                };
                source.field(dialect, name, slot)
            })
            .collect()
    }

    fn predicate(
        &self,
        dialect: Dialect,
        slots: &mut Slots,
        arg: Option<&str>,
        flag: Option<(usize, bool)>,
    ) -> String {
        let mut predicate = dialect.equality(
            self.column(self.source.partition),
            slots.bind(Parameter::Partition),
        );
        if let Some(arg) = arg {
            let key = dialect.equality(
                self.column(self.source.key),
                slots.bind(Parameter::Argument(arg.into())),
            );
            predicate += &format!(" AND {key}");
        }
        if let Some((slot, value)) = flag {
            predicate += &format!(" AND {} = {}", self.column(slot), dialect.flag(value));
        }
        predicate
    }

    fn field(&self, dialect: Dialect, name: &str, slot: usize) -> Admission<String> {
        let value = dialect.json_value(self.column(slot), &self.source.shape.0[slot].1);
        Ok(format!("{}, {value}", dialect.label(name)?))
    }

    fn column(&self, slot: usize) -> String {
        format!("{}.{}", self.alias, self.column_name(slot))
    }

    fn column_name(&self, slot: usize) -> String {
        let name = self.source.name(slot);
        let c = self
            .table
            .columns
            .iter()
            .find(|c| c.field == name)
            .expect("validated field");
        quoted(&c.column)
    }
}
