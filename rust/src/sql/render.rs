//! Render the tree directly into one buffer. Even nested queries share its slots.
use super::*;
use std::{borrow::Cow, collections::BTreeSet, fmt::Write};

type Result<T = ()> = std::result::Result<T, Error>;

impl Dialect {
    pub(crate) fn flag(self, value: bool) -> &'static str {
        match (self, value) {
            (Self::Postgres, true) => "true",
            (Self::Postgres, false) => "false",
            (Self::Sqlite, true) => "1",
            (Self::Sqlite, false) => "0",
        }
    }
    fn error(self, code: Code, detail: impl Into<String>) -> Error {
        Error {
            dialect: self,
            code,
            detail: detail.into(),
        }
    }

    /// Validate a single identifier before quoting it. PostgreSQL truncates by UTF-8 byte length.
    pub fn identifier(self, name: &str) -> Result<()> {
        if name.trim().is_empty()
            || name.contains('\0')
            || (self == Self::Postgres && name.len() > 63)
        {
            return Err(self.error(
                Code::Identifier,
                format!("invalid physical identifier {name:?}"),
            ));
        }
        Ok(())
    }

    pub(crate) fn normalize(self, name: &str) -> Cow<'_, str> {
        match self {
            Self::Sqlite if name.bytes().any(|b| b.is_ascii_uppercase()) => {
                Cow::Owned(name.to_ascii_lowercase())
            }
            _ => Cow::Borrowed(name),
        }
    }

    fn postgres(self, construct: &str) -> Result {
        if self != Self::Postgres {
            return Err(self.error(
                Code::Unsupported,
                format!("{construct} requires PostgreSQL"),
            ));
        }
        Ok(())
    }
}

// Only the delimiter needs escaping. Copy whole UTF-8 spans between quotes.
fn push_quoted(out: &mut String, mut name: &str) {
    out.push('"');
    while let Some((head, tail)) = name.split_once('"') {
        out.push_str(head);
        out.push_str("\"\"");
        name = tail;
    }
    out.push_str(name);
    out.push('"');
}

// Earlier emitters need an owned fragment after validating table contracts.
pub(crate) fn quoted(name: &str) -> String {
    let mut out = String::with_capacity(name.len() + 2);
    push_quoted(&mut out, name);
    out
}

pub(super) enum Body<'a> {
    Predicate(&'a Expr),
    Select(&'a Select),
    Mutation(&'a Mutation),
}

pub(super) fn compile(dialect: Dialect, inputs: &[Cte], body: Body<'_>) -> Result<Template> {
    let mut w = Writer {
        dialect,
        // A scoped read or keyed edit usually fits in the initial buffer.
        text: String::with_capacity(128),
        slots: Slots::default(),
    };
    if !inputs.is_empty() {
        w.text.push_str("WITH ");
        let mut seen = BTreeSet::new();
        for (i, cte) in inputs.iter().enumerate() {
            w.comma(i);
            let name = match cte {
                Cte::Materialized(n, _) | Cte::Write(n, _) => n,
            };
            w.unique(&mut seen, name)?;
            w.id(name)?;
            match cte {
                Cte::Materialized(_, q) => {
                    w.text.push_str(" AS MATERIALIZED (");
                    w.select(q, false)?;
                }
                Cte::Write(_, m) => {
                    dialect.postgres("data-modifying CTE")?;
                    if !matches!(m, Mutation::Insert{returning,..} if !returning.is_empty()) {
                        return Err(
                            dialect.error(Code::Shape, "write CTE requires INSERT with RETURNING")
                        );
                    }
                    w.text.push_str(" AS (");
                    w.mutation(m)?;
                }
            }
            w.text.push(')');
        }
        w.text.push(' ');
    }
    match body {
        Body::Predicate(e) => w.expression(e, true)?,
        Body::Select(q) => w.select(q, false)?,
        Body::Mutation(m) => w.mutation(m)?,
    }
    Ok(Template {
        dialect,
        text: w.text,
        parameters: w.slots.into_keys().map(str::to_owned).collect(),
    })
}

struct Writer<'a> {
    dialect: Dialect,
    text: String,
    slots: Slots<&'a str>,
}

impl<'a> Writer<'a> {
    fn comma(&mut self, i: usize) {
        if i != 0 {
            self.text.push_str(", ");
        }
    }

    fn id(&mut self, name: &str) -> Result {
        self.dialect.identifier(name)?;
        push_quoted(&mut self.text, name);
        Ok(())
    }

    fn unique(&self, seen: &mut BTreeSet<Cow<'a, str>>, name: &'a str) -> Result {
        if !seen.insert(self.dialect.normalize(name)) {
            return Err(self
                .dialect
                .error(Code::Duplicate, format!("duplicate SQL name {name:?}")));
        }
        Ok(())
    }

    // Existing v4 physical fingerprints include bare one-letter aliases.
    // Schema, table and column names always go through id, even single letters.
    fn alias(&mut self, name: &str) -> Result {
        if matches!(name.as_bytes(), [b'a'..=b'z']) {
            self.text.push_str(name);
            Ok(())
        } else {
            self.id(name)
        }
    }

    fn table(&mut self, t: &Table) -> Result {
        if let Some(schema) = &t.schema {
            self.id(schema)?;
            self.text.push('.');
        }
        self.id(&t.name)?;
        if let Some(alias) = &t.alias {
            self.text.push_str(" AS ");
            self.alias(alias)?;
        }
        Ok(())
    }

    fn list(&mut self, items: &'a [Expr]) -> Result {
        for (i, e) in items.iter().enumerate() {
            self.comma(i);
            self.expr(e)?;
        }
        Ok(())
    }

    fn expr(&mut self, e: &'a Expr) -> Result {
        self.expression(e, false)
    }

    // In WHERE, plain conjunctions of comparisons retain their pinned text.
    // Nested arithmetic and disjunctions always keep their parentheses.
    fn expression(&mut self, e: &'a Expr, conjunct: bool) -> Result {
        use Expr::*;
        match e {
            Column(table, name) => {
                if let Some(t) = table {
                    self.alias(t)?;
                    self.text.push('.');
                }
                self.id(name)?;
            }
            All(t) => {
                self.alias(t)?;
                self.text.push_str(".*");
            }
            Param(key) => {
                if key.trim().is_empty() || key.contains('\0') {
                    return Err(self
                        .dialect
                        .error(Code::Parameter, "expected a named binding"));
                }
                let position = self.slots.position(key);
                let max = match self.dialect {
                    Dialect::Postgres => 65535,
                    Dialect::Sqlite => 32766,
                };
                if position > max {
                    return Err(self.dialect.error(Code::Parameter, "too many bindings"));
                }
                write!(self.text, "${position}").expect("writing to a String cannot fail");
            }
            Flag(b) => self.text.push_str(self.dialect.flag(*b)),
            Null => self.text.push_str("NULL"),
            Number(n) => write!(self.text, "{n}").expect("writing to a String cannot fail"),
            Count => self.text.push_str("COUNT(*)"),
            BinaryText(x) if matches!(**x, Column(..)) => {
                self.expr(x)?;
                self.text.push_str(self.dialect.collation());
            }
            IsNull(x) | BinaryText(x) | Max(x) | Sum(x) => {
                self.text.push_str(match e {
                    Max(_) => "MAX(",
                    Sum(_) => "SUM(",
                    _ => "(",
                });
                self.expr(x)?;
                self.text.push(')');
                if matches!(e, IsNull(_)) {
                    self.text.push_str(" IS NULL");
                }
                if matches!(e, BinaryText(_)) {
                    self.text.push_str(self.dialect.collation());
                }
            }
            Binary(a, op, b) => {
                let wrap = !(conjunct && matches!(op, Op::Eq | Op::And));
                let child = conjunct && matches!(op, Op::And);
                if wrap {
                    self.text.push('(');
                }
                self.expression(a, child)?;
                self.text.push_str(match op {
                    Op::Eq => " = ",
                    Op::Lt => " < ",
                    Op::Le => " <= ",
                    Op::Gt => " > ",
                    Op::And => " AND ",
                    Op::Or => " OR ",
                    Op::Add => " + ",
                    Op::Mul => " * ",
                    Op::Div => " / ",
                });
                self.expression(b, child)?;
                if wrap {
                    self.text.push(')');
                }
            }
            Least(a, b) | Greatest(a, b) => {
                self.text
                    .push_str(match (self.dialect, matches!(e, Least(..))) {
                        (Dialect::Postgres, true) => "LEAST(",
                        (Dialect::Postgres, false) => "GREATEST(",
                        (Dialect::Sqlite, true) => "min(",
                        (Dialect::Sqlite, false) => "max(",
                    });
                self.expr(a)?;
                self.text.push_str(", ");
                self.expr(b)?;
                self.text.push(')');
            }
            When(test, value) => {
                self.text.push_str("CASE WHEN ");
                self.expr(test)?;
                self.text.push_str(" THEN ");
                self.expr(value)?;
                self.text.push_str(" END");
            }
            Scalar(q) => {
                if q.columns.len() != 1 || matches!(q.columns[0].0, All(_)) {
                    return Err(self
                        .dialect
                        .error(Code::Shape, "scalar query must project one field"));
                }
                self.text.push('(');
                self.select(q, false)?;
                self.text.push(')');
            }
            JsonArray(items) => {
                self.text.push_str(match self.dialect {
                    Dialect::Postgres => "jsonb_build_array(",
                    Dialect::Sqlite => "json_array(",
                });
                self.list(items)?;
                self.text.push(')');
            }
            ClockTimestamp | OneSecond => {
                self.dialect.postgres("wall-clock interval scheduling")?;
                self.text.push_str(if matches!(e, ClockTimestamp) {
                    "clock_timestamp()"
                } else {
                    "interval '1 second'"
                });
            }
        }
        Ok(())
    }

    fn select(&mut self, q: &'a Select, upsert: bool) -> Result {
        if q.columns.is_empty() {
            return Err(self.dialect.error(Code::Shape, "empty SELECT projection"));
        }
        let mut names = BTreeSet::new();
        self.text.push_str("SELECT ");
        for (i, (e, label)) in q.columns.iter().enumerate() {
            self.comma(i);
            self.expr(e)?;
            if let Some(name) = label {
                self.unique(&mut names, name)?;
                self.text.push_str(" AS ");
                self.id(name)?;
            }
        }
        self.text.push_str(" FROM ");
        self.table(&q.table)?;
        for (t, on) in &q.joins {
            self.text.push_str(" JOIN ");
            self.table(t)?;
            self.text.push_str(" ON ");
            self.expr(on)?;
        }
        if let Some(predicate) = &q.filter {
            self.text.push_str(" WHERE ");
            self.expression(predicate, true)?;
        } else if upsert && self.dialect == Dialect::Sqlite {
            // Disambiguate SQLite's INSERT ... SELECT ... ON (JOIN vs conflict).
            self.text.push_str(" WHERE 1");
        }
        if !q.groups.is_empty() {
            self.text.push_str(" GROUP BY ");
            self.list(&q.groups)?;
        }
        if let Some(having) = &q.having {
            self.text.push_str(" HAVING ");
            self.expr(having)?;
        }
        if !q.order.is_empty() {
            self.text.push_str(" ORDER BY ");
            self.list(&q.order)?;
        }
        if let Some(limit) = &q.limit {
            self.text.push_str(" LIMIT ");
            self.expr(limit)?;
        }
        if q.claim {
            self.dialect.postgres("FOR UPDATE SKIP LOCKED")?;
            if !q.joins.is_empty()
                || !q.groups.is_empty()
                || q.having.is_some()
                || q.columns.iter().any(|(e, _)| e.aggregate())
                || q.order.iter().any(Expr::aggregate)
            {
                return Err(self
                    .dialect
                    .error(Code::Shape, "claim a single ungrouped base table"));
            }
            self.text.push_str(" FOR UPDATE SKIP LOCKED");
        }
        Ok(())
    }

    fn mutation(&mut self, m: &'a Mutation) -> Result {
        match m {
            Mutation::Insert {
                table,
                source,
                on_conflict,
                returning,
            } => {
                if table.alias.is_some() {
                    return Err(self.dialect.error(Code::Shape, "unexpected INSERT alias"));
                }
                self.text.push_str("INSERT INTO ");
                self.table(table)?;
                self.text.push_str(" (");
                for (i, (expr, label)) in source.columns.iter().enumerate() {
                    self.comma(i);
                    let name = label
                        .as_ref()
                        .filter(|_| !matches!(expr, Expr::All(_)))
                        .ok_or_else(|| {
                            self.dialect
                                .error(Code::Shape, "name each inserted expression")
                        })?;
                    self.id(name)?;
                }
                self.text.push_str(") ");
                self.select(source, on_conflict.is_some())?;
                if let Some((key, value)) = on_conflict {
                    for name in [key, value] {
                        if !source
                            .columns
                            .iter()
                            .any(|(_, label)| label.as_ref() == Some(name))
                        {
                            return Err(self.dialect.error(
                                Code::Shape,
                                format!("unprojected conflict field {name:?}"),
                            ));
                        }
                    }
                    self.text.push_str(" ON CONFLICT (");
                    self.id(key)?;
                    self.text.push_str(") DO UPDATE SET ");
                    self.id(value)?;
                    self.text.push_str(" = excluded.");
                    self.id(value)?;
                }
                if !returning.is_empty() {
                    self.text.push_str(" RETURNING ");
                    self.list(returning)?;
                }
            }
            Mutation::Update {
                table,
                set,
                from,
                filter,
            } => {
                if set.is_empty() {
                    return Err(self.dialect.error(Code::Shape, "expected assignments"));
                }
                self.text.push_str(match self.dialect {
                    Dialect::Sqlite => "UPDATE OR ABORT ",
                    Dialect::Postgres => "UPDATE ",
                });
                self.table(table)?;
                self.text.push_str(" SET ");
                let mut seen = BTreeSet::new();
                for (i, (name, value)) in set.iter().enumerate() {
                    self.comma(i);
                    self.unique(&mut seen, name)?;
                    self.id(name)?;
                    self.text.push_str(" = ");
                    self.expr(value)?;
                }
                for (i, t) in from.iter().enumerate() {
                    if i == 0 {
                        self.text.push_str(" FROM ");
                    }
                    self.comma(i);
                    self.table(t)?;
                }
                self.text.push_str(" WHERE ");
                self.expr(filter)?;
            }
            Mutation::Delete { table, filter } => {
                self.text.push_str("DELETE FROM ");
                self.table(table)?;
                self.text.push_str(" WHERE ");
                self.expr(filter)?;
            }
        }
        Ok(())
    }
}

impl Dialect {
    pub(crate) fn collation(self) -> &'static str {
        match self {
            Self::Postgres => " COLLATE \"C\"",
            Self::Sqlite => " COLLATE BINARY",
        }
    }
}

impl Expr {
    fn aggregate(&self) -> bool {
        use Expr::*;
        match self {
            Count | Max(_) | Sum(_) => true,
            IsNull(x) | BinaryText(x) => x.aggregate(),
            Binary(a, _, b) | When(a, b) | Greatest(a, b) | Least(a, b) => {
                a.aggregate() || b.aggregate()
            }
            JsonArray(xs) => xs.iter().any(Self::aggregate),
            Flag(_) | Column(..) | All(_) | Scalar(_) | ClockTimestamp | OneSecond | Param(_)
            | Number(_) | Null => false,
        }
    }
}
