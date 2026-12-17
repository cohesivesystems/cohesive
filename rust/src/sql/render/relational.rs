//! Dialect rendering for typed projections and ordered windows.
use super::*;

impl Scalar {
    pub(super) fn postgres(self) -> &'static str {
        match self {
            Self::Text => "text",
            Self::Boolean => "boolean",
            Self::Json => "jsonb",
            Self::BigInt => "bigint",
            Self::Numeric => "numeric",
        }
    }
}

impl Order {
    pub(super) fn expr(&self) -> &Expr {
        match self {
            Self::Natural(x) | Self::Asc(x) | Self::Desc(x) => x,
        }
    }
    fn descending(&self) -> bool {
        matches!(self, Self::Desc(_))
    }
    fn comparison(&self) -> &'static str {
        if self.descending() { " <" } else { " >" }
    }
}

impl Dialect {
    // DDL and projections share the escaping of admitted, NUL-free metadata.
    pub(crate) fn push_literal(self, out: &mut String, name: &str) {
        let pg = self == Dialect::Postgres;
        if pg {
            out.push('E');
        }
        out.push('\'');
        for ch in name.chars() {
            if ch == '\'' || (pg && ch == '\\') {
                out.push(ch);
            }
            out.push(ch);
        }
        out.push('\'');
    }

    /// Render an index column list using the query's ordering and collation rules.
    /// Index keys must be independent of runtime bindings.
    pub fn index_keys(self, terms: &[Order]) -> Result<String> {
        let template = compile(self, &[], Body::Order(terms))?;
        if !template.parameters.is_empty() {
            return Err(self.error(Code::Parameter, "index keys cannot use runtime bindings"));
        }
        Ok(template.text)
    }
}

impl<'a> Writer<'a> {
    pub(super) fn order(&mut self, terms: &'a [Order]) -> Result {
        if terms.is_empty() {
            return Err(self
                .dialect
                .error(Code::Shape, "expected at least one ordering term"));
        }
        for (i, k) in terms.iter().enumerate() {
            self.comma(i);
            self.expr(k.expr())?;
            self.text.push_str(match k {
                Order::Natural(_) => "",
                Order::Asc(_) => " ASC",
                Order::Desc(_) => " DESC",
            });
        }
        Ok(())
    }

    // Compare required keys in their declared order. A tuple comparison
    // supports an index seek when all terms run in the same direction.
    // Mixed directions use a leading inclusive range and strict tie breaks.
    pub(super) fn seek(&mut self, keys: &'a [Order], args: &'a [Expr]) -> Result {
        if keys.is_empty()
            || keys.len() != args.len()
            || !args.iter().all(|v| matches!(v, Expr::Param(_)))
        {
            return Err(self.dialect.error(
                Code::Shape,
                "expected one continuation parameter per ordered field",
            ));
        }
        let first = &keys[0];
        if keys.iter().all(|k| k.descending() == first.descending()) {
            if keys.len() == 1 {
                self.expr(first.expr())?;
                self.text.push_str(first.comparison());
                self.text.push(' ');
                return self.expr(&args[0]);
            }
            self.text.push('(');
            for (i, k) in keys.iter().enumerate() {
                self.comma(i);
                self.expr(k.expr())?;
            }
            self.text.push(')');
            self.text.push_str(first.comparison());
            self.text.push_str(" (");
            self.list(args)?;
            self.text.push(')');
            return Ok(());
        }
        self.expr(first.expr())?;
        self.text.push_str(first.comparison());
        self.text.push_str("= ");
        self.expr(&args[0])?;
        self.text.push_str(" AND ");
        for (i, (k, arg)) in keys.iter().zip(args).enumerate() {
            let more = i + 1 < keys.len();
            if more {
                self.text.push('(');
            }
            self.expr(k.expr())?;
            self.text.push_str(k.comparison());
            self.text.push(' ');
            self.expr(arg)?;
            if more {
                self.text.push_str(" OR (");
                self.expr(k.expr())?;
                self.text.push_str(" = ");
                self.expr(arg)?;
                self.text.push_str(" AND ");
            }
        }
        for _ in 1..keys.len() {
            self.text.push_str("))");
        }
        Ok(())
    }

    // Labels are metadata, never paths or identifiers. PostgreSQL escape
    // strings make the result independent of standard_conforming_strings.
    pub(super) fn label(&mut self, name: &str) -> Result {
        if name.contains('\0') {
            return Err(self.dialect.error(Code::Label, "NUL in SQL result label"));
        }
        self.dialect.push_literal(&mut self.text, name);
        Ok(())
    }

    pub(super) fn object(&mut self, fields: &'a [(String, Expr)]) -> Result {
        if fields.len() > 50 {
            return Err(self
                .dialect
                .error(Code::ObjectWidth, "JSON object argument limit exceeded"));
        }
        self.text.push_str(match self.dialect {
            Dialect::Postgres => "jsonb_build_object(",
            Dialect::Sqlite => "json_object(",
        });
        for (i, (label, value)) in fields.iter().enumerate() {
            if fields[..i].iter().any(|(other, _)| other == label) {
                return Err(self.dialect.error(Code::Duplicate, "duplicate JSON label"));
            }
            self.comma(i);
            self.label(label)?;
            self.text.push_str(", ");
            self.expr(value)?;
        }
        self.text.push(')');
        Ok(())
    }

    pub(super) fn member(&mut self, value: &'a Expr, label: &str, kind: Scalar) -> Result {
        match self.dialect {
            Dialect::Postgres => {
                self.text.push_str("CAST((");
                self.expr(value)?;
                self.text.push_str(" ->> ");
                self.label(label)?;
                self.text.push_str(") AS ");
                self.text.push_str(kind.postgres());
                self.text.push(')');
            }
            Dialect::Sqlite => {
                if matches!(kind, Scalar::Numeric) {
                    return Err(self
                        .dialect
                        .error(Code::Unsupported, "exact numeric JSON member"));
                }
                // Compare arbitrary labels as data, including quotes and dots.
                self.text.push_str("(SELECT j.value FROM json_each(");
                self.expr(value)?;
                self.text.push_str(") AS j WHERE j.key = ");
                self.label(label)?;
                self.text.push_str(" COLLATE BINARY)");
            }
        }
        Ok(())
    }

    pub(super) fn collect_json(&mut self, item: &'a Expr, order: Option<&'a Expr>) -> Result {
        match (self.dialect, order) {
            (Dialect::Postgres, Some(key)) => {
                self.text.push_str("jsonb_agg(");
                self.expr(item)?;
                self.text.push_str(" ORDER BY ");
                self.expr(key)?;
                self.text.push(')');
            }
            (Dialect::Sqlite, None) => {
                self.text.push_str("json_group_array(json(");
                self.expr(item)?;
                self.text.push_str("))");
            }
            _ => {
                return Err(self.dialect.error(
                    Code::Unsupported,
                    "use aggregate ordering on PostgreSQL and a sorted input on SQLite",
                ));
            }
        }
        Ok(())
    }
}
