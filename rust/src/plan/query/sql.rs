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
pub(crate) use crate::sql::quoted;

// None identifies the trusted partition. Even an argument literally
// named "partition" must bind independently of that slot.
type Slots<'a> = target::Slots<Option<&'a str>>;

impl<'a> Slots<'a> {
    fn partition(&mut self) -> String {
        format!("${}", self.position(None))
    }
    fn argument(&mut self, name: &'a str) -> String {
        format!("${}", self.position(Some(name)))
    }
    fn parameters(self) -> Vec<Parameter> {
        self.into_keys()
            .map(|key| match key {
                None => Parameter::Partition,
                Some(name) => Parameter::Argument(name.to_owned()),
            })
            .collect()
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

    fn binary(self, lhs: String) -> String {
        format!("{lhs}{}", self.collation())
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
        let on = self.equality(right.column(j.right.partition), slots.partition());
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
        let filter = left.scope(Some(plan.arg), plan.flag);
        let (node, statement, slots) = if let Some((fields, rows)) = transfer {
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
            let source = target::Table::new(&plan.left.binding.relation)
                .in_schema(&table.namespace)
                .alias(left.alias);
            let query = fields
                .iter()
                .fold(target::Select::from(source), |q, &i| {
                    q.column(left.physical_column(i))
                })
                .filter(filter)
                .order_by(target::col(left.alias, &table.ordinal.column))
                .limit(target::Expr::Number(n));
            let (text, slots) = left.scoped(query.compile(self), Some(plan.arg))?;
            ("root.left", text, slots)
        } else {
            let (predicate, mut slots) = left.scoped(filter.predicate(self), Some(plan.arg))?;
            let mut from = left.table_name();
            let mut order = left.ordinal();
            let mut fields = left.project(self, plan.required, None)?;
            if let Some(j) = &plan.join {
                let (clause, ordinal, item) = self.left_join(&left, j, &mut slots)?;
                from += &clause;
                order += &format!(", {ordinal}");
                fields.push(item);
            }
            let select = self.object(fields)?;
            (
                "root",
                format!("SELECT {select} FROM {from} WHERE {predicate} ORDER BY {order}"),
                slots,
            )
        };
        Ok(Stage {
            node: node.into(),
            location: plan.left.binding.domain.clone(),
            action: Action::Statement(Statement {
                statement,
                parameters: slots.parameters(),
                aggregate: None,
            }),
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

    // "key" and "partition" are local roles, never user-supplied argument names.
    // This prevents an argument named "partition" from aliasing the scope guard.
    fn scope(&self, arg: Option<&str>, flag: Option<(usize, bool)>) -> target::Expr {
        let equal = |slot, role| {
            self.physical_column(slot)
                .binary_text()
                .eq(target::param(role))
        };
        let mut guard = equal(self.source.partition, "partition");
        if arg.is_some() {
            guard = guard.and(equal(self.source.key, "key"));
        }
        if let Some((slot, value)) = flag {
            guard = guard.and(self.physical_column(slot).eq(target::Expr::Flag(value)));
        }
        guard
    }

    fn scoped<'a>(
        &self,
        template: Result<target::Template, target::Error>,
        arg: Option<&'a str>,
    ) -> Admission<(String, Slots<'a>)> {
        let fail = |message| reject(RejectionCode::Predicate, &self.source.node, message);
        let (text, names) = template.map_err(|e| fail(e.to_string()))?.into_parts();
        let mut slots = Slots::default();
        for name in names {
            slots.position(match (name.as_str(), arg) {
                ("partition", _) => None,
                ("key", Some(key)) => Some(key),
                _ => return Err(fail(format!("unbound scope parameter {name}"))),
            });
        }
        Ok((text, slots))
    }

    fn field(&self, dialect: Dialect, name: &str, slot: usize) -> Admission<String> {
        let value = dialect.json_value(self.column(slot), &self.source.shape.0[slot].1);
        Ok(format!("{}, {value}", dialect.label(name)?))
    }

    fn column(&self, slot: usize) -> String {
        format!("{}.{}", self.alias, self.column_name(slot))
    }

    fn physical_column(&self, slot: usize) -> target::Expr {
        target::col(self.alias, self.physical_name(slot))
    }

    fn column_name(&self, slot: usize) -> String {
        quoted(self.physical_name(slot))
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
    let keys: Vec<_> = (0..64).map(|i| format!("key{i}")).collect();
    let mut slots = Slots::default();
    assert_eq!(slots.partition(), "$1");
    assert_eq!(slots.argument("partition"), "$2");
    for (i, key) in keys.iter().enumerate() {
        assert_eq!(slots.argument(key), format!("${}", i + 3));
    }
    assert_eq!(slots.partition(), "$1");
    assert_eq!(slots.argument("partition"), "$2");
    let parameters = slots.parameters();
    assert_eq!(parameters.len(), 66);
    assert_eq!(parameters[0], Parameter::Partition);
    assert_eq!(parameters[1], Parameter::Argument("partition".into()));
}
