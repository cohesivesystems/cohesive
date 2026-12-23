use super::*;
use Dialect::{Postgres, Sqlite};
use Expr::Count;

#[test]
fn continuation_and_index_use_the_same_terms() {
    for d in [Postgres, Sqlite] {
        for first in [Order::Desc(field("score")), Order::Asc(field("score"))] {
            let keys = [first, Order::Asc(field("id").binary_text())];
            let index = d.index_keys(&keys).unwrap();
            let query = Select::from(Table::new("items"))
                .column(field("id"))
                .filter(field("region").eq(param("region")))
                .ordered(keys)
                .after(vec![param("score"), param("id")])
                .limit(param("take"));
            let t = query.compile(d).unwrap();
            assert_eq!(t.parameters(), ["region", "score", "id", "take"]);
            assert!(t.text().ends_with(&format!(" ORDER BY {index} LIMIT $4")));
            if index.contains("DESC") {
                assert!(
                    t.text()
                        .contains(r#""score" <= $2 AND ("score" < $2 OR ("score" = $2 AND "#)
                );
                assert!(t.text().contains(" > $3)) ORDER BY"));
            } else {
                assert!(t.text().contains(") > ($2, $3) ORDER BY"));
            }
        }
    }
}

#[test]
fn sum_frames_exclude_the_current_row_only_for_ordered_prefixes() {
    let sum = |order| Expr::WindowSum(Box::new(field("qty")), vec![field("sku")], order);
    let query = Select::from(Table::new("claims"))
        .column(sum(vec![]))
        .column(sum(vec![
            Order::Desc(field("priority")),
            Order::Asc(field("id")),
        ]));
    for dialect in [Postgres, Sqlite] {
        let template = query.compile(dialect).unwrap();
        assert!(template.text().contains(r#"OVER (PARTITION BY "sku")"#));
        assert_eq!(
            template
                .text()
                .matches("ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING")
                .count(),
            1
        );
    }
    let ordinal = Select::from(Table::new("claims")).column(Expr::Utf16(Box::new(field("id"))));
    assert!(ordinal.compile(Sqlite).is_err());
}

#[test]
fn malformed_continuations_and_windows_fail_closed() {
    let q = Select::from(Table::new("items"))
        .column(field("id"))
        .order_by(field("id"));
    let page = q.clone().after(vec![param("id")]).limit(Expr::Number(2));
    for d in [Postgres, Sqlite] {
        for invalid in [
            q.clone().after(vec![]),
            q.clone().after(vec![param("a"), param("b")]),
            q.clone().after(vec![Expr::Null]),
            page.clone().offset(1),
            page.clone().group_by(field("id")),
            Select::values().column(Expr::RowNumber(None, vec![])),
        ] {
            assert_eq!(invalid.compile(d).unwrap_err().code, Code::Shape);
        }
        assert_eq!(
            d.index_keys(&[Order::Asc(param("v"))]).unwrap_err().code,
            Code::Parameter
        );
        assert_eq!(
            Select::union_all(d, &[q.clone(), q.clone()])
                .unwrap_err()
                .code,
            Code::Shape
        );
    }
}

#[test]
fn json_projection_contracts_reject_ambiguous_labels_and_unsupported_order() {
    let object = |fields| Select::values().column(Expr::JsonObject(fields));
    for d in [Postgres, Sqlite] {
        for (fields, code) in [
            (vec![("bad\0label".into(), Expr::Null)], Code::Label),
            (vec![("x".into(), Expr::Null); 2], Code::Duplicate),
            (
                (0..51).map(|i| (i.to_string(), Expr::Null)).collect(),
                Code::ObjectWidth,
            ),
        ] {
            assert_eq!(object(fields).compile(d).unwrap_err().code, code);
        }
        let invalid_order = (d == Sqlite).then(|| Box::new(field("n")));
        let group = Expr::JsonGroup(Box::new(field("item")), invalid_order);
        assert_eq!(
            Select::values().column(group).compile(d).unwrap_err().code,
            Code::Unsupported
        );
    }
}

#[test]
fn indexed_bindings_keep_first_use_order_and_case_across_scopes() {
    let source = Select::from(Table::new("items"))
        .column(param("Sku"))
        .column(param("sku"));
    let mut query = Select::from(Table::new("visible")).column(param("sku"));
    let mut keys = vec![String::from("Sku"), String::from("sku")];
    for i in 0..64 {
        let key = format!("k{i}");
        query = query.column(param(&key)).column(param("Sku"));
        keys.push(key);
    }
    let inputs = [Cte::Materialized("visible".into(), source)];
    let query = query
        .column(param("k0"))
        .column(param("k63"))
        .column(param("sku"));
    for d in [Postgres, Sqlite] {
        let t = query.compile_with(d, &inputs).unwrap();
        assert_eq!(t.parameters(), keys);
        assert!(t.text().contains("SELECT $2, $3, $1, $4, $1"));
        assert!(t.text().ends_with(r#"$66, $1, $3, $66, $2 FROM "visible""#));
    }
}

#[test]
fn only_distinct_names_consume_the_target_parameter_budget() {
    // Exercise the renderer in isolation from each engine's SELECT width limit.
    let mut query = Select::from(Table::new("t"));
    let mut width = 0;
    for (d, max) in [(Sqlite, 32766), (Postgres, 65535)] {
        for i in width..max {
            query = query.column(param(&format!("v{i}")));
        }
        query = query.column(param("v0"));
        assert_eq!(query.compile(d).unwrap().parameters().len(), max);
        query = query.column(param(&format!("v{max}")));
        assert_eq!(query.compile(d).unwrap_err().code, Code::Parameter);
        width = max + 1;
    }
}

#[test]
fn escaped_names_and_signed_numbers_match_the_original_spelling() {
    for name in ["a", r#"""#, r#""""#, r#"a"λ""#, r#""a"#, "λ.表"] {
        let expected = format!("\"{}\"", name.replace('"', "\"\""));
        let q = Select::from(Table::new(name)).column(Expr::Number(i64::MIN));
        assert_eq!(
            q.compile(Postgres).unwrap().text(),
            format!("SELECT -9223372036854775808 FROM {expected}")
        );
    }
}

#[test]
fn nested_and_outer_queries_share_deterministic_slots() {
    let child = Select::from(Table::new("items"))
        .column(Count)
        .filter(field("owner").eq(param("owner")));
    let query = Select::from(Table::new("batch"))
        .column(child.scalar())
        .filter(field("id").eq(param("id")))
        .filter(field("owner").eq(param("owner")));
    for d in [Postgres, Sqlite] {
        let template = query.compile(d).unwrap();
        assert_eq!(template.parameters(), ["owner", "id"]);
        assert_eq!(
            template.text(),
            r#"SELECT (SELECT COUNT(*) FROM "items" WHERE "owner" = $1) FROM "batch" WHERE "id" = $2 AND "owner" = $1"#
        );
        assert_eq!(template.dialect(), d);
    }
}

#[test]
fn group_and_scope_keep_disjunctions_and_share_cte_slots() {
    let source = Select::from(Table::new("lines").alias("l"))
        .column(col("l", "sku"))
        .column(col("l", "units"))
        .filter(col("l", "tenant").binary_text().eq(param("tenant")))
        .filter(
            col("l", "id")
                .eq(param("id"))
                .binary(Op::Or, col("l", "parent").eq(param("id"))),
        );
    let inputs = [Cte::Materialized("visible".into(), source)];
    let totals = Select::from(Table::new("visible"))
        .project("sku", field("sku"))
        .project("total", Expr::Sum(Box::new(field("units"))))
        .group_by(field("sku"))
        .having(Count.binary(Op::Gt, param("minimum")));
    for (d, collation) in [(Postgres, r#""C""#), (Sqlite, "BINARY")] {
        let t = totals.compile_with(d, &inputs).unwrap();
        assert_eq!(t.parameters(), ["tenant", "id", "minimum"]);
        assert!(t.text().contains(&format!(
            r#"WHERE l."tenant" COLLATE {collation} = $1 AND ((l."id" = $2) OR (l."parent" = $2))"#
        )));
        assert!(
            t.text()
                .ends_with(r#"GROUP BY "sku" HAVING (COUNT(*) > $3)"#)
        );
    }
}

#[test]
fn names_are_indivisible_and_obey_dialect_limits() {
    let query = Select::from(Table::new("n.x").in_schema("a.b"))
        .column(field("c\"; -- $9"))
        .filter(field("x").eq(param("x' OR 1")));
    let sql = query.compile(Postgres).unwrap();
    assert_eq!(
        sql.text(),
        r#"SELECT "c""; -- $9" FROM "a.b"."n.x" WHERE "x" = $1"#
    );
    assert_eq!(sql.parameters(), ["x' OR 1"]);
    let long = "λ".repeat(32);
    assert_eq!(
        Postgres.identifier(&long).unwrap_err().code,
        Code::Identifier
    );
    Sqlite.identifier(&long).unwrap();
    for d in [Postgres, Sqlite] {
        for bad in ["", "  ", "a\0b"] {
            assert_eq!(d.identifier(bad).unwrap_err().code, Code::Identifier);
        }
        assert_eq!(
            Select::from(Table::new("t"))
                .column(param(""))
                .compile(d)
                .unwrap_err()
                .code,
            Code::Parameter
        );
    }
}

#[test]
fn unsupported_features_never_disappear() {
    let q = Select::from(Table::new("jobs"))
        .column(field("id"))
        .for_update_skip_locked();
    assert!(
        q.compile(Postgres)
            .unwrap()
            .text()
            .ends_with(" FOR UPDATE SKIP LOCKED")
    );
    assert_eq!(q.compile(Sqlite).unwrap_err().code, Code::Unsupported);
    assert_eq!(
        q.clone()
            .order_by(Count)
            .compile(Postgres)
            .unwrap_err()
            .code,
        Code::Shape
    );
    assert_eq!(
        q.group_by(field("id")).compile(Postgres).unwrap_err().code,
        Code::Shape
    );
    let q = Select::from(Table::new("jobs")).column(Expr::ClockTimestamp);
    assert_eq!(q.compile(Sqlite).unwrap_err().code, Code::Unsupported);
    let ctes = [Cte::Write("written".into(), upsert())];
    let q = Select::from(Table::new("written")).column(Count);
    assert_eq!(
        q.compile_with(Sqlite, &ctes).unwrap_err().code,
        Code::Unsupported
    );
    assert!(
        q.compile_with(Postgres, &ctes)
            .unwrap()
            .text()
            .contains("RETURNING")
    );
}

#[test]
fn reject_ambiguous_or_incomplete_mutations() {
    let update = |set| Mutation::Update {
        returning: vec![],
        table: Table::new("notes"),
        set,
        from: vec![],
        filter: field("id").eq(param("key")),
    };
    let duplicate = update(vec![
        ("note".into(), param("a")),
        ("NOTE".into(), param("b")),
    ]);
    assert_eq!(
        duplicate.compile(Sqlite, &[]).unwrap_err().code,
        Code::Duplicate
    );
    assert_eq!(
        duplicate.compile(Postgres, &[]).unwrap().parameters(),
        ["a", "b", "key"]
    );
    let missing = Mutation::Insert {
        table: Table::new("notes"),
        source: Box::new(Select::from(Table::new("a")).column(field("id"))),
        on_conflict: None,
        returning: vec![],
    };
    for d in [Postgres, Sqlite] {
        assert_eq!(
            update(vec![]).compile(d, &[]).unwrap_err().code,
            Code::Shape
        );
        assert_eq!(missing.compile(d, &[]).unwrap_err().code, Code::Shape);
    }
}

fn upsert() -> Mutation {
    Mutation::Insert {
        table: Table::new("notes"),
        source: Box::new(
            Select::from(Table::new("staged"))
                .project("id", field("id"))
                .project("body", param("value")),
        ),
        on_conflict: Some(("id".into(), "body".into())),
        returning: vec![field("body")],
    }
}

#[cfg(feature = "databases")]
mod live {
    use super::*;
    use sqlx::{AssertSqlSafe, Connection};

    // Execute exactly the same trees through each driver's binding implementation.
    macro_rules! exercise {
        ($db:expr,$dialect:expr) => {{
            let mut db = $db;
            for ddl in [
                "CREATE TEMP TABLE notes (id TEXT PRIMARY KEY, body TEXT NOT NULL)",
                "CREATE TEMP TABLE staged (id TEXT PRIMARY KEY)",
                "INSERT INTO staged VALUES ('a')",
            ] {
                sqlx::query(ddl).execute(&mut db).await.unwrap();
            }
            let insert = upsert().compile($dialect, &[]).unwrap();
            for value in ["new", "'updated; -- $2"] {
                let observed: String = sqlx::query_scalar(AssertSqlSafe(insert.text()))
                    .bind(value)
                    .fetch_one(&mut db)
                    .await
                    .unwrap();
                assert_eq!(observed, value);
            }
            let filter = col("t", "id").binary_text().eq(param("key"));
            let table = Table::new("notes").alias("t");
            let update = Mutation::Update {
                returning: vec![],
                table: table.clone(),
                set: vec![("body".into(), param("edit"))],
                from: vec![],
                filter: filter.clone(),
            };
            let sql = update.compile($dialect, &[]).unwrap();
            assert_eq!(sql.parameters(), ["edit", "key"]);
            let changed = sqlx::query(AssertSqlSafe(sql.text()))
                .bind("edited")
                .bind("a")
                .execute(&mut db)
                .await
                .unwrap();
            assert_eq!(changed.rows_affected(), 1);
            let read = Select::from(table.clone())
                .column(col("t", "body"))
                .filter(filter.clone())
                .compile($dialect)
                .unwrap();
            let observed: String = sqlx::query_scalar(AssertSqlSafe(read.text()))
                .bind("a")
                .fetch_one(&mut db)
                .await
                .unwrap();
            assert_eq!(observed, "edited");
            // A label containing path delimiters and both quote forms is one data key.
            let label = r#"quote.'"λ\path"#;
            let projected = Select::from(table.clone()).project(
                "doc",
                Expr::JsonObject(vec![(label.into(), col("t", "body"))]),
            );
            let read = Select::derived(vec![projected], "docs")
                .column(Expr::JsonMember(
                    Box::new(field("doc")),
                    label.into(),
                    Scalar::Text,
                ))
                .compile($dialect)
                .unwrap();
            let observed: String = sqlx::query_scalar(AssertSqlSafe(read.text()))
                .fetch_one(&mut db)
                .await
                .unwrap();
            assert_eq!(observed, "edited");
            let delete = Mutation::Delete { table, filter }
                .compile($dialect, &[])
                .unwrap();
            let removed = sqlx::query(AssertSqlSafe(delete.text()))
                .bind("a")
                .execute(&mut db)
                .await
                .unwrap();
            assert_eq!(removed.rows_affected(), 1);
        }};
    }

    #[tokio::test]
    async fn sqlite_commands() {
        exercise!(
            sqlx::SqliteConnection::connect("sqlite::memory:")
                .await
                .unwrap(),
            Sqlite
        );
    }
    #[tokio::test]
    #[ignore = "requires a disposable PostgreSQL instance in COHESIVE_STORAGE_TEST_URL"]
    async fn postgres_commands() {
        let url = std::env::var("COHESIVE_STORAGE_TEST_URL").unwrap();
        exercise!(sqlx::PgConnection::connect(&url).await.unwrap(), Postgres);
    }
}
