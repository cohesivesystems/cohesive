//! SQL target construction for adapters. The planner owns placement and scalar semantics.
//! Identifiers are single tokens. Runtime values enter through named slots only.
//! Compilation walks the entire tree once with a single parameter namespace.
//!
//! ```
//! use cohesive_host::sql::{Dialect, Select, Table, col, param};
//! let query = Select::from(Table::new("quotes").alias("q"))
//!     .column(col("q", "price"))
//!     .filter(col("q", "symbol").eq(param("symbol")));
//! let template = query.compile(Dialect::Postgres)?;
//! assert_eq!(template.parameters(), ["symbol"]);
//! # Ok::<(), cohesive_host::sql::Error>(())
//! ```
#![deny(missing_docs)]
mod render;

#[cfg(test)]
mod tests;

/// SQL grammar and physical conventions of a placed command.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Dialect {
    /// PostgreSQL, including data-changing CTEs.
    Postgres,
    /// SQLite with JSON functions and RETURNING.
    Sqlite,
}

/// Construction failures have a stable category independent of the diagnostic text.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Code {
    /// Empty, NUL-containing or too long for the backend.
    Identifier,
    /// Ambiguous output, assignment or CTE.
    Duplicate,
    /// Missing or incompatible statement components.
    Shape,
    /// The target cannot preserve the requested operation.
    Unsupported,
    /// JSON constructor exceeds the portable width.
    ObjectWidth,
    /// Text metadata cannot be represented exactly.
    Label,
    /// Invalid parameter name or number of bindings.
    Parameter,
}

/// A failure before any statement is submitted to a database.
#[derive(Debug, PartialEq, Eq)]
pub struct Error {
    /// Requested target.
    pub dialect: Dialect,
    /// Machine-readable reason.
    pub code: Code,
    /// Construct and remedy or rejected name.
    pub detail: String,
}
impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{:?} SQL {:?}: {}", self.dialect, self.code, self.detail)
    }
}
impl std::error::Error for Error {}

/// Immutable target text and its exact first-use binding order.
#[derive(Debug)]
pub struct Template {
    dialect: Dialect,
    text: String,
    parameters: Vec<String>,
}
impl Template {
    /// Target for which the statement was checked.
    pub fn dialect(&self) -> Dialect {
        self.dialect
    }
    /// Executable statement without runtime values.
    pub fn text(&self) -> &str {
        &self.text
    }
    /// Bind once per entry in order, starting at position one.
    pub fn parameters(&self) -> &[String] {
        &self.parameters
    }
    /// Transfer ownership to an adapter that stores SQL and slots separately.
    pub fn into_parts(self) -> (String, Vec<String>) {
        (self.text, self.parameters)
    }
}

// Keep slot numbering independent of hash iteration. Small statements only
// scan the ordered keys. A wide statement builds one index on first overflow.
// Keys borrow the source tree until the final template takes ownership.
const LINEAR_SLOTS: usize = 16;
pub(crate) struct Slots<T> {
    keys: Vec<T>,
    positions: Option<std::collections::HashMap<T, usize>>,
}
impl<T> Default for Slots<T> {
    fn default() -> Self {
        Self {
            keys: Vec::new(),
            positions: None,
        }
    }
}
impl<T: Copy + Eq + std::hash::Hash> Slots<T> {
    /// Return the one-based marker number, preserving the first occurrence.
    pub(crate) fn position(&mut self, key: T) -> usize {
        if let Some(index) = &mut self.positions {
            return *index.entry(key).or_insert_with(|| {
                self.keys.push(key);
                self.keys.len()
            });
        }
        if let Some(i) = self.keys.iter().position(|&k| k == key) {
            return i + 1;
        }
        self.keys.push(key);
        if self.keys.len() == LINEAR_SLOTS + 1 {
            self.positions = Some(
                self.keys
                    .iter()
                    .copied()
                    .enumerate()
                    .map(|(i, k)| (k, i + 1))
                    .collect(),
            );
        }
        self.keys.len()
    }

    pub(crate) fn into_keys(self) -> impl Iterator<Item = T> {
        self.keys.into_iter()
    }
}

/// A table or CTE reference. A dot in a name is data, never a qualifier.
#[derive(Clone, Debug)]
pub struct Table {
    schema: Option<String>,
    name: String,
    alias: Option<String>,
}
impl Table {
    /// An unqualified name, including a CTE reference.
    pub fn new(name: impl Into<String>) -> Self {
        Self {
            schema: None,
            name: name.into(),
            alias: None,
        }
    }
    /// Qualify with an explicit schema or SQLite database.
    pub fn in_schema(mut self, schema: impl Into<String>) -> Self {
        self.schema = Some(schema.into());
        self
    }
    /// Assign a local reference name.
    pub fn alias(mut self, alias: impl Into<String>) -> Self {
        self.alias = Some(alias.into());
        self
    }
}

/// Binary operators with explicit grouping when rendered.
#[derive(Clone, Copy, Debug)]
pub enum Op {
    /// Equality.
    Eq,
    /// Strictly less.
    Lt,
    /// At most.
    Le,
    /// Strictly greater.
    Gt,
    /// Conjunction.
    And,
    /// Disjunction.
    Or,
    /// Inequality.
    Ne,
    /// Target subtraction.
    Sub,
    /// Integer remainder.
    Rem,
    /// Target addition.
    Add,
    /// Target multiplication.
    Mul,
    /// Target division.
    Div,
}

/// Physical type restored after extracting JSON or binding a PostgreSQL argument.
#[derive(Clone, Copy, Debug)]
pub enum Scalar {
    /// Signed 64-bit integer.
    BigInt,
    /// Boolean.
    Boolean,
    /// Text.
    Text,
    /// JSON document.
    Json,
    /// PostgreSQL exact decimal accumulator.
    Numeric,
}

/// A single ordering term. Explicit directions are shared by ORDER BY,
/// keyset comparisons, windows and index recommendations.
#[derive(Clone, Debug)]
pub enum Order {
    /// Ascending by default, preserving existing SQL text.
    Natural(Expr),
    /// Increasing.
    Asc(Expr),
    /// Decreasing.
    Desc(Expr),
}

/// Target expressions with closed grammar. Database types are checked by the planner.
#[derive(Clone, Debug)]
pub enum Expr {
    /// Optional table qualifier and one field.
    Column(Option<String>, String),
    /// A named runtime binding.
    Param(String),
    /// Compiler-owned integral constant.
    Number(i64),
    /// Compiler-owned boolean constant.
    Flag(bool),
    /// SQL NULL.
    Null,
    /// A qualified projection of all columns.
    All(String),
    /// Binary expression.
    Binary(Box<Expr>, Op, Box<Expr>),
    /// Null test.
    IsNull(Box<Expr>),
    /// Binary text comparison policy.
    BinaryText(Box<Expr>),
    /// SQL CASE with a null fallback.
    When(Box<Expr>, Box<Expr>),
    /// Row count.
    Count,
    /// Maximum over a group.
    Max(Box<Expr>),
    /// Native SUM. Planners must separately establish overflow and empty-group semantics.
    Sum(Box<Expr>),
    /// Minimum of two non-null scalars.
    Least(Box<Expr>, Box<Expr>),
    /// Maximum of two non-null scalars.
    Greatest(Box<Expr>, Box<Expr>),
    /// A single-column subquery. The caller must establish cardinality.
    Scalar(Box<Select>),
    /// Construct a JSON array of fields.
    JsonArray(Vec<Expr>),
    /// A compiler-owned string literal. Use param for runtime data.
    Text(String),
    /// JSON object with ordered labels, limited to 50 pairs on both targets.
    JsonObject(Vec<(String, Expr)>),
    /// Reassert a nested JSON value across SQLite query boundaries.
    Json(Box<Expr>),
    /// Encode a required Boolean as JSON true or false.
    JsonFlag(Box<Expr>),
    /// Access a named JSON member as a typed scalar or document.
    JsonMember(Box<Expr>, String, Scalar),
    /// Aggregate a JSON row set. PostgreSQL orders locally, SQLite requires an ordered input.
    JsonGroup(Box<Expr>, Option<Box<Expr>>),
    /// Count distinct non-null values.
    CountDistinct(Box<Expr>),
    /// Minimum value.
    Min(Box<Expr>),
    /// Boolean disjunction over the group.
    BoolOr(Box<Expr>),
    /// Boolean conjunction over the group.
    BoolAnd(Box<Expr>),
    /// Filter a single aggregate without eliminating its group.
    Filtered(Box<Expr>, Box<Expr>),
    /// First non-null value.
    Coalesce(Box<Expr>, Box<Expr>),
    /// Replace the first operand with NULL on equality.
    NullIf(Box<Expr>, Box<Expr>),
    /// PostgreSQL exact truncating numeric division.
    NumericDiv(Box<Expr>, Box<Expr>),
    /// PostgreSQL numeric remainder.
    NumericMod(Box<Expr>, Box<Expr>),
    /// PostgreSQL explicit type conversion.
    Cast(Box<Expr>, Scalar),
    /// Inclusive range.
    Between(Box<Expr>, Box<Expr>, Box<Expr>),
    /// Presence check, including a right-side join witness.
    IsNotNull(Box<Expr>),
    /// First matching branch, with an optional fallback.
    Case(Vec<(Expr, Expr)>, Option<Box<Expr>>),
    /// PostgreSQL comparison key matching the model's UTF-16 ordinal text order.
    Utf16(Box<Expr>),
    /// Exact partition sum, or a strict ROWS prefix with an explicit order.
    /// The caller handles an empty prefix, result bounds and tied keys.
    WindowSum(Box<Expr>, Vec<Expr>, Vec<Order>),
    /// Count all rows in a partition.
    PartitionCount(Box<Expr>),
    /// Number occurrences in an explicit order, optionally per partition.
    RowNumber(Option<Box<Expr>>, Vec<Order>),
    /// PostgreSQL membership in an array parameter.
    EqualAny(Box<Expr>, Box<Expr>),
    /// PostgreSQL text array, including an explicitly typed empty array.
    TextArray(Vec<Expr>),
    /// Project every input column.
    Star,
    /// PostgreSQL wall clock for physical worker scheduling.
    ClockTimestamp,
    /// PostgreSQL interval unit for physical worker scheduling.
    OneSecond,
}

/// Qualified column.
pub fn col(table: &str, name: &str) -> Expr {
    Expr::Column(Some(table.into()), name.into())
}
/// Unqualified column.
pub fn field(name: &str) -> Expr {
    Expr::Column(None, name.into())
}
/// Named parameter. Repeated names share one slot throughout a command.
pub fn param(name: &str) -> Expr {
    Expr::Param(name.into())
}

impl Expr {
    /// Apply a local filter to an aggregate.
    pub fn filtered(self, predicate: Expr) -> Self {
        Self::Filtered(Box::new(self), Box::new(predicate))
    }
    /// Provide a default for NULL.
    pub fn coalesce(self, fallback: Expr) -> Self {
        Self::Coalesce(Box::new(self), Box::new(fallback))
    }
    /// Convert to the requested PostgreSQL type.
    pub fn cast(self, kind: Scalar) -> Self {
        Self::Cast(Box::new(self), kind)
    }
    /// Test for a non-null value.
    pub fn present(self) -> Self {
        Self::IsNotNull(Box::new(self))
    }
    /// Combine two expressions with an explicit target operator.
    pub fn binary(self, op: Op, rhs: Expr) -> Self {
        Self::Binary(Box::new(self), op, Box::new(rhs))
    }
    /// SQL equality.
    pub fn eq(self, rhs: Expr) -> Self {
        self.binary(Op::Eq, rhs)
    }
    /// Conjunction.
    pub fn and(self, rhs: Expr) -> Self {
        self.binary(Op::And, rhs)
    }
    /// Apply the target's binary text collation.
    pub fn binary_text(self) -> Self {
        Self::BinaryText(Box::new(self))
    }
}

#[derive(Clone, Debug)]
enum Source {
    Table(Table),
    Derived(Vec<Select>, String),
}
#[derive(Clone, Copy, Debug)]
enum Join {
    Inner,
    Left,
}

/// One SELECT. Repeated filters are conjoined in declaration order.
#[derive(Clone, Debug)]
#[must_use]
pub struct Select {
    source: Option<Source>,
    columns: Vec<(Expr, Option<String>)>,
    joins: Vec<(Join, Table, Expr)>,
    filter: Option<Expr>,
    groups: Vec<Expr>,
    having: Option<Expr>,
    order: Vec<Order>,
    boundary: Option<Vec<Expr>>,
    offset: u64,
    limit: Option<Expr>,
    claim: bool,
}
impl Select {
    /// Start a query on a single source.
    pub fn from(table: Table) -> Self {
        Self {
            source: Some(Source::Table(table)),
            ..Self::values()
        }
    }
    /// A scalar SELECT without a FROM clause.
    pub fn values() -> Self {
        Self {
            source: None,
            boundary: None,
            offset: 0,
            columns: vec![],
            joins: vec![],
            filter: None,
            groups: vec![],
            having: None,
            order: vec![],
            limit: None,
            claim: false,
        }
    }
    /// Read one subquery or an ordered list of UNION ALL branches.
    pub fn derived(branches: Vec<Select>, alias: &str) -> Self {
        Self {
            source: Some(Source::Derived(branches, alias.into())),
            ..Self::values()
        }
    }
    /// Append a projection.
    pub fn column(mut self, value: Expr) -> Self {
        self.columns.push((value, None));
        self
    }
    /// Append a named projection.
    pub fn project(mut self, name: &str, value: Expr) -> Self {
        self.columns.push((value, Some(name.into())));
        self
    }
    /// Append an inner join with its predicate.
    pub fn join(mut self, table: Table, on: Expr) -> Self {
        self.joins.push((Join::Inner, table, on));
        self
    }
    /// Join while preserving each unmatched left row. Include right-side guards in ON.
    pub fn left_join(mut self, table: Table, on: Expr) -> Self {
        self.joins.push((Join::Left, table, on));
        self
    }
    /// Restrict input rows.
    pub fn filter(mut self, condition: Expr) -> Self {
        self.filter = Some(match self.filter {
            Some(left) => left.and(condition),
            None => condition,
        });
        self
    }
    /// Append a grouping key.
    pub fn group_by(mut self, key: Expr) -> Self {
        self.groups.push(key);
        self
    }
    /// Restrict groups.
    pub fn having(mut self, condition: Expr) -> Self {
        self.having = Some(condition);
        self
    }
    /// Append an ascending ordering key.
    pub fn order_by(mut self, key: Expr) -> Self {
        self.order.push(Order::Natural(key));
        self
    }
    /// Append ordered terms, including mixed directions.
    pub fn ordered(mut self, keys: impl IntoIterator<Item = Order>) -> Self {
        self.order.extend(keys);
        self
    }
    /// Strict continuation on required, non-null keys in ORDER BY order.
    /// The caller must establish a unique order and matching scalar types.
    pub fn after(mut self, boundary: Vec<Expr>) -> Self {
        self.boundary = Some(boundary);
        self
    }
    /// Skip rows in a limited result with no continuation.
    pub fn offset(mut self, n: u64) -> Self {
        self.offset = n;
        self
    }
    /// Cap the result size.
    pub fn limit(mut self, n: Expr) -> Self {
        self.limit = Some(n);
        self
    }
    /// Claim unlocked base rows for the enclosing transaction. Never downgraded.
    pub fn for_update_skip_locked(mut self) -> Self {
        self.claim = true;
        self
    }
    /// Use a single-column query as an expression.
    pub fn scalar(self) -> Expr {
        Expr::Scalar(Box::new(self))
    }
    /// Render a standalone query and allocate its bindings.
    pub fn compile(&self, dialect: Dialect) -> Result<Template, Error> {
        self.compile_with(dialect, &[])
    }
    /// Compile one tagged stream with a single parameter namespace across branches.
    pub fn union_all(dialect: Dialect, branches: &[Select]) -> Result<Template, Error> {
        render::compile(dialect, &[], render::Body::Union(branches))
    }
    /// Render a query with ordered common table expressions.
    pub fn compile_with(&self, dialect: Dialect, inputs: &[Cte]) -> Result<Template, Error> {
        render::compile(dialect, inputs, render::Body::Select(self))
    }
}

/// Data mutations require an explicit predicate for updates and deletes.
#[derive(Debug)]
pub enum Mutation {
    /// Insert a projected row set. Optionally update one field from EXCLUDED on conflict.
    Insert {
        /// Destination without an alias.
        table: Table,
        /// Projection labels supply the destination columns in order.
        source: Box<Select>,
        /// Conflict key and replacement field.
        on_conflict: Option<(String, String)>,
        /// Returned expressions, in order.
        returning: Vec<Expr>,
    },
    /// Assign expressions to selected rows.
    Update {
        /// Target table.
        table: Table,
        /// Assignments in statement order.
        set: Vec<(String, Expr)>,
        /// Returned expressions in row order, empty for a count-only update.
        returning: Vec<Expr>,
        /// Additional input relations.
        from: Vec<Table>,
        /// Mandatory restriction.
        filter: Expr,
    },
    /// Remove selected rows.
    Delete {
        /// Target table.
        table: Table,
        /// Mandatory restriction.
        filter: Expr,
    },
}

/// A named input to a command. Writable CTEs require PostgreSQL and a returned row set.
#[derive(Debug)]
pub enum Cte {
    /// Name a query and leave materialization to the optimizer.
    Query(String, Select),
    /// Materialize a shared read once.
    Materialized(String, Select),
    /// Expose inserted rows to sibling statements.
    Write(String, Mutation),
}
impl Mutation {
    /// Render a mutation with ordered common table expressions.
    pub fn compile(&self, dialect: Dialect, inputs: &[Cte]) -> Result<Template, Error> {
        render::compile(dialect, inputs, render::Body::Mutation(self))
    }
}
