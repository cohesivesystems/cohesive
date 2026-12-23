//! Render the tree directly into one buffer. Even nested queries share its slots.
use super::*;
mod relational;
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

    /// Quote an admitted DDL name with the same rules as a SELECT identifier.
    #[cfg(feature = "databases")]
    pub(crate) fn ddl_name(self, name: &str) -> Result<String> {
        self.identifier(name)?;
        let mut out = String::new();
        push_quoted(&mut out, name);
        Ok(out)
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

pub(super) enum Body<'a> {
    Order(&'a [Order]),
    Union(&'a [Select]),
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
                Cte::Query(n, _) | Cte::Materialized(n, _) | Cte::Write(n, _) => n,
            };
            w.unique(&mut seen, name)?;
            w.id(name)?;
            match cte {
                Cte::Query(_, q) | Cte::Materialized(_, q) => {
                    w.text.push_str(if matches!(cte, Cte::Query(..)) {
                        " AS ("
                    } else {
                        " AS MATERIALIZED ("
                    });
                    w.select(q, false)?;
                }
                Cte::Write(_, m) => {
                    dialect.postgres("data-modifying CTE")?;
                    if !matches!(m, Mutation::Insert{returning,..} | Mutation::Update{returning,..} if !returning.is_empty())
                    {
                        return Err(dialect.error(Code::Shape, "write CTE requires RETURNING"));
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
        Body::Order(terms) => w.order(terms)?,
        Body::Union(q) => w.union(q)?,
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
                // Most statements reuse a small set of slots. Emit the common
                // one-digit placeholder without invoking the integer formatter.
                self.text.push('$');
                if position < 10 {
                    self.text.push(char::from(b'0' + position as u8));
                } else {
                    write!(self.text, "{position}").expect("writing to a String cannot fail");
                }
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
                    Op::Ne => " <> ",
                    Op::Rem => " % ",
                    Op::Sub => " - ",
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
                if q.columns.len() != 1 || matches!(q.columns[0].0, All(_) | Star) {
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
            Star => self.text.push('*'),
            IsNotNull(x) => {
                self.expr(x)?;
                self.text.push_str(" IS NOT NULL");
            }
            Text(text) => self.label(text)?,
            JsonObject(fields) => self.object(fields)?,
            Json(x) | JsonFlag(x) => {
                if self.dialect == Dialect::Postgres {
                    self.expr(x)?;
                } else if matches!(e, JsonFlag(_)) {
                    self.text.push_str("json(CASE WHEN ");
                    self.expr(x)?;
                    self.text.push_str(" THEN 'true' ELSE 'false' END)");
                } else {
                    self.text.push_str("json(");
                    self.expr(x)?;
                    self.text.push(')');
                }
            }
            JsonMember(value, label, kind) => self.member(value, label, *kind)?,
            JsonGroup(value, order) => self.collect_json(value, order.as_deref())?,
            CountDistinct(x) | Min(x) | BoolOr(x) | BoolAnd(x) => {
                self.text.push_str(match e {
                    CountDistinct(_) => "COUNT(DISTINCT ",
                    Min(_) => "MIN(",
                    BoolOr(_) if self.dialect == Dialect::Postgres => "BOOL_OR(",
                    BoolAnd(_) if self.dialect == Dialect::Postgres => "BOOL_AND(",
                    BoolOr(_) => "MAX(",
                    _ => "MIN(",
                });
                self.expr(x)?;
                self.text.push(')');
            }
            Filtered(aggregate, filter) => {
                if !matches!(
                    **aggregate,
                    Count | Min(_) | Max(_) | Sum(_) | CountDistinct(_) | BoolOr(_) | BoolAnd(_)
                ) {
                    return Err(self
                        .dialect
                        .error(Code::Shape, "FILTER requires a direct aggregate"));
                }
                self.expr(aggregate)?;
                self.text.push_str(" FILTER (WHERE ");
                self.expr(filter)?;
                self.text.push(')');
            }
            Coalesce(a, b) | NullIf(a, b) | NumericDiv(a, b) | NumericMod(a, b) => {
                if matches!(e, NumericDiv(..) | NumericMod(..)) {
                    self.dialect.postgres("numeric div/mod")?;
                }
                self.text.push_str(match e {
                    Coalesce(..) => "COALESCE(",
                    NullIf(..) => "NULLIF(",
                    NumericDiv(..) => "div(",
                    _ => "mod(",
                });
                self.expr(a)?;
                self.text.push_str(", ");
                self.expr(b)?;
                self.text.push(')');
            }
            Cast(x, k) => {
                self.dialect.postgres("PostgreSQL cast")?;
                self.text.push_str("CAST(");
                self.expr(x)?;
                self.text.push_str(" AS ");
                self.text.push_str(k.postgres());
                self.text.push(')');
            }
            Between(x, lo, hi) => {
                self.text.push('(');
                self.expr(x)?;
                self.text.push_str(" BETWEEN ");
                self.expr(lo)?;
                self.text.push_str(" AND ");
                self.expr(hi)?;
                self.text.push(')');
            }
            Case(branches, fallback) => {
                if branches.is_empty() {
                    return Err(self.dialect.error(Code::Shape, "empty CASE"));
                }
                self.text.push_str("CASE");
                for (test, value) in branches {
                    self.text.push_str(" WHEN ");
                    self.expr(test)?;
                    self.text.push_str(" THEN ");
                    self.expr(value)?;
                }
                if let Some(value) = fallback {
                    self.text.push_str(" ELSE ");
                    self.expr(value)?;
                }
                self.text.push_str(" END");
            }
            Utf16(x) => {
                self.dialect.postgres("UTF-16 ordinal ordering")?;
                // Escape the last scalar before the surrogate block and prefix
                // every supplementary scalar with it. UTF-8 byte order now
                // compares D7FF, supplementary characters, E000 in that order.
                self.text.push_str("regexp_replace(");
                self.expr(x)?;
                self.text.push_str(
                    r#" COLLATE "C", U&'[\D7FF\+010000-\+10FFFF]', U&'\D7FF\\&', 'g') COLLATE "C""#,
                );
            }
            WindowSum(value, parts, order) => {
                self.text.push_str("SUM(");
                self.expr(value)?;
                self.text.push_str(") OVER (");
                if !parts.is_empty() {
                    self.text.push_str("PARTITION BY ");
                    self.list(parts)?;
                }
                if !order.is_empty() {
                    if !parts.is_empty() {
                        self.text.push(' ');
                    }
                    self.text.push_str("ORDER BY ");
                    self.order(order)?;
                    self.text
                        .push_str(" ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING");
                }
                self.text.push(')');
            }
            PartitionCount(key) => {
                self.text.push_str("COUNT(*) OVER (PARTITION BY ");
                self.expr(key)?;
                self.text.push(')');
            }
            RowNumber(partition, order) => {
                self.text.push_str("ROW_NUMBER() OVER (");
                if let Some(key) = partition {
                    self.text.push_str("PARTITION BY ");
                    self.expr(key)?;
                    self.text.push(' ');
                }
                self.text.push_str("ORDER BY ");
                self.order(order)?;
                self.text.push(')');
            }
            EqualAny(x, array) => {
                self.dialect.postgres("array membership")?;
                self.expr(x)?;
                self.text.push_str(" = ANY(");
                self.expr(array)?;
                self.text.push(')');
            }
            TextArray(items) => {
                self.dialect.postgres("text array")?;
                self.text.push_str("ARRAY[");
                self.list(items)?;
                self.text.push_str("]::text[]");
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

    fn union(&mut self, branches: &'a [Select]) -> Result {
        if branches.is_empty() {
            return Err(self.dialect.error(Code::Shape, "empty UNION ALL"));
        }
        for (i, branch) in branches.iter().enumerate() {
            if branches.len() > 1
                && (!branch.order.is_empty() || branch.limit.is_some() || branch.claim)
            {
                return Err(self.dialect.error(
                    Code::Shape,
                    "wrap an ordered or limited UNION ALL input in a derived table",
                ));
            }
            if i > 0 {
                self.text.push_str(" UNION ALL ");
            }
            self.select(branch, false)?;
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
        match &q.source {
            Some(Source::Table(table)) => {
                self.text.push_str(" FROM ");
                self.table(table)?;
            }
            Some(Source::Derived(branches, alias)) => {
                self.text.push_str(" FROM (");
                self.union(branches)?;
                self.text.push_str(") AS ");
                self.alias(alias)?;
            }
            None if !q.joins.is_empty() => {
                return Err(self.dialect.error(Code::Shape, "JOIN requires a source"));
            }
            None => {}
        }
        for (kind, t, on) in &q.joins {
            self.text.push_str(match kind {
                Join::Inner => " JOIN ",
                Join::Left => " LEFT JOIN ",
            });
            self.table(t)?;
            self.text.push_str(" ON ");
            self.expression(on, true)?;
        }
        if let Some(predicate) = &q.filter {
            self.text.push_str(" WHERE ");
            self.expression(predicate, true)?;
        }
        if let Some(boundary) = &q.boundary {
            if !q.groups.is_empty() || q.having.is_some() {
                return Err(self.dialect.error(
                    Code::Shape,
                    "apply a continuation outside the grouped query",
                ));
            }
            self.text.push_str(if q.filter.is_some() {
                " AND "
            } else {
                " WHERE "
            });
            self.seek(&q.order, boundary)?;
        } else if q.filter.is_none() && upsert && self.dialect == Dialect::Sqlite {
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
            self.order(&q.order)?;
        }
        if let Some(limit) = &q.limit {
            self.text.push_str(" LIMIT ");
            self.expr(limit)?;
        }
        if q.offset != 0 {
            if q.limit.is_none() || q.boundary.is_some() {
                return Err(self
                    .dialect
                    .error(Code::Shape, "OFFSET requires LIMIT without a continuation"));
            }
            write!(self.text, " OFFSET {}", q.offset).expect("writing to a String cannot fail");
        }
        if q.claim {
            self.dialect.postgres("FOR UPDATE SKIP LOCKED")?;
            if !matches!(q.source, Some(Source::Table(_)))
                || !q.joins.is_empty()
                || !q.groups.is_empty()
                || q.having.is_some()
                || q.columns.iter().any(|(e, _)| e.aggregate())
                || q.order.iter().any(|k| k.expr().aggregate())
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
                returning,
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
                if !returning.is_empty() {
                    self.text.push_str(" RETURNING ");
                    self.list(returning)?;
                }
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
            Count | Max(_) | Sum(_) | Min(_) | CountDistinct(_) | Filtered(..) | BoolOr(_)
            | BoolAnd(_) | JsonGroup(..) | PartitionCount(_) | RowNumber(..) | WindowSum(..) => {
                true
            }
            JsonObject(fields) => fields.iter().any(|(_, e)| e.aggregate()),
            Case(arms, fallback) => {
                arms.iter().any(|(t, v)| t.aggregate() || v.aggregate())
                    || fallback.as_deref().is_some_and(Self::aggregate)
            }
            Between(e, a, b) => e.aggregate() || a.aggregate() || b.aggregate(),
            Cast(x, _)
            | Json(x)
            | JsonFlag(x)
            | JsonMember(x, ..)
            | IsNotNull(x)
            | IsNull(x)
            | Utf16(x)
            | BinaryText(x) => x.aggregate(),
            EqualAny(a, b)
            | NullIf(a, b)
            | NumericDiv(a, b)
            | NumericMod(a, b)
            | Coalesce(a, b)
            | Binary(a, _, b)
            | When(a, b)
            | Greatest(a, b)
            | Least(a, b) => a.aggregate() || b.aggregate(),
            TextArray(xs) | JsonArray(xs) => xs.iter().any(Self::aggregate),
            Star | Text(_) | Flag(_) | Column(..) | All(_) | Scalar(_) | ClockTimestamp
            | OneSecond | Param(_) | Number(_) | Null => false,
        }
    }
}
