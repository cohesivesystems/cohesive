using Cohesive.Adapters.Sql;
using Cohesive.Adapters.Postgres;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresSqlConstructionTests
{
    [Fact]
    public void Shared_constants_use_expression_identity_and_statement_local_slots()
    {
        var shared = SqlExpression.SharedConstant("tenant");
        var ordinary = SqlExpression.Constant("tenant");
        var query = new SqlSelectBuilder(new SqlQualifiedTable("orders"), "o")
            .Select(ordinary, "first")
            .Select(shared, "second")
            .Select(SqlExpression.SharedConstant("tenant"), "third")
            .Select(shared, "repeat")
            .Select(ordinary, "fourth")
            .Select(SqlExpression.JoinPresence, "present")
            .BuildQuery();
        var template = query.ToCommandTemplate(PostgresSqlDialect.Instance);
        Assert.Equal(4, template.Parameters.Length);
        Assert.Contains("$2 AS \"repeat\"", template.Text);
        Assert.Contains("$4 AS \"fourth\"", template.Text);
        Assert.DoesNotContain("tenant", template.Text);
        var next = new SqlSelectBuilder(new SqlQualifiedTable("orders"), "o")
            .Select(shared, "only").BuildQuery().ToCommandTemplate(PostgresSqlDialect.Instance);
        Assert.Single(next.Parameters);
        Assert.Contains("$1 AS \"only\"", next.Text);
    }

    [Fact]
    public void Lookup_flattening_requires_a_marker_and_an_unfiltered_unique_right_source()
    {
        static SqlExpression Equal(SqlExpression left, SqlExpression right) =>
            SqlExpression.Binary(SqlBinaryOperator.Equal, left, right);
        static SqlSelectBuilder Children(string alias = "c") =>
            new SqlSelectBuilder(new SqlQualifiedTable("children"), alias)
                .Select(SqlExpression.Column(alias, "owner"), "parent")
                .Select(SqlExpression.Constant(true), "present");
        static SqlSelectQuery Lookup(SqlSelectBuilder children, string trailing = "present") =>
            new SqlSelectBuilder(new SqlQualifiedTable("parents"), "p")
                .Join(children.BuildQuery(), "lines", SqlJoinKind.Left,
                    Equal(SqlExpression.Column("p", "id"), SqlExpression.Column("lines", "parent")))
                .Select(SqlExpression.Column("p", "id"), "parent")
                .Select(SqlExpression.Column("lines", trailing), "marker").BuildQuery();

        var flat = Lookup(Children()).FlattenLookup(1);
        Assert.NotNull(flat);
        Assert.Equal("""SELECT "p"."id" AS "c0" FROM "parents" AS "p" LEFT JOIN "children" AS "c" ON ("p"."id" = "c"."owner")""",
            flat.ToCommandTemplate(PostgresSqlDialect.Instance).Text);
        Assert.Null(Lookup(Children().Where(Equal(SqlExpression.Column("c", "owner"), SqlExpression.Constant("id")))).FlattenLookup(1));
        Assert.Null(Lookup(Children().Limit(1)).FlattenLookup(1));
        Assert.Null(Lookup(Children().Distinct()).FlattenLookup(1));
        Assert.Null(Lookup(Children("p")).FlattenLookup(1));
        Assert.Null(Lookup(Children(), "parent").FlattenLookup(1));
        Assert.Null(Lookup(Children()).FlattenLookup(2));
    }

    static SqlSelectQuery MarkerLookup(SqlExpression predicate, bool filtered = false)
    {
        var children = new SqlSelectBuilder(new SqlQualifiedTable("children"), "c")
            .Select(SqlExpression.Column("c", "owner"), "parent")
            .Select(SqlExpression.Column("c", "value"), "payload")
            .Select(SqlExpression.JoinPresence, "present");
        if (filtered) children.Where(SqlExpression.IsNotNull(SqlExpression.Column("c", "value")));
        return new SqlSelectBuilder(new SqlQualifiedTable("parents"), "p")
            .Join(children.BuildQuery(), "lines", SqlJoinKind.Left, predicate)
            .Select(SqlExpression.Column("p", "id"), "parent")
            .Select(SqlExpression.Column("lines", "payload"), "item")
            .Select(SqlExpression.Column("lines", "present"), "marker").BuildQuery();
    }

    [Fact]
    public void Only_a_mandatory_ordinal_comparison_can_supply_the_leading_field()
    {
        var key = SqlExpression.Column("o", "id");
        var tenant = SqlExpression.Column("o", "tenant");
        var parameter = SqlExpression.RuntimeParameter("order");
        var left = SqlExpression.Collate(key, "C");
        var right = SqlExpression.Collate(parameter, "C");
        var match = SqlExpression.Binary(SqlBinaryOperator.Equal, left, right);
        var prefilter = SqlExpression.Binary(SqlBinaryOperator.Equal, key, parameter);
        SqlSelectQuery Lookup(SqlExpression filter) =>
            new SqlSelectBuilder(new SqlQualifiedTable("orders"), "o")
                .Select(key, "key").Select(tenant, "partition").Where(filter).BuildQuery();
        var query = Lookup(SqlExpression.Binary(SqlBinaryOperator.And, prefilter, match));
        var reduced = query.WithoutBoundLeadingText("order", new("C"));
        Assert.NotNull(reduced);
        var template = reduced.ToCommandTemplate(PostgresSqlDialect.Instance);
        Assert.DoesNotContain("AS \"key\"", template.Text);
        Assert.Contains("AS \"partition\"", template.Text);
        Assert.True(template.Parameters.SequenceEqual(query.ToCommandTemplate(PostgresSqlDialect.Instance).Parameters));
        Assert.Null(query.WithoutBoundLeadingText("other", new("C")));
        Assert.Null(query.WithoutBoundLeadingText("order", new("default")));
        foreach (var filter in new[]
        {
            prefilter,
            SqlExpression.Binary(SqlBinaryOperator.Or, match, prefilter),
            SqlExpression.Binary(SqlBinaryOperator.IsNotDistinctFrom, left, right),
            SqlExpression.Binary(SqlBinaryOperator.Equal, SqlExpression.Collate(tenant, "C"), right)
        })
            Assert.Null(Lookup(filter).WithoutBoundLeadingText("order", new("C")));
    }

    [Fact]
    public void Folding_keeps_the_original_join_without_a_strict_right_key()
    {
        var parent = SqlExpression.Column("p", "id");
        var child = SqlExpression.Column("lines", "parent");
        var match = SqlExpression.Binary(SqlBinaryOperator.Equal, parent, child);
        foreach (var query in new[]
        {
            MarkerLookup(match, filtered: true),
            MarkerLookup(SqlExpression.Binary(SqlBinaryOperator.Equal, parent, parent)),
            MarkerLookup(SqlExpression.Binary(SqlBinaryOperator.IsNotDistinctFrom, parent, child)),
            MarkerLookup(SqlExpression.Binary(SqlBinaryOperator.Or, match, SqlExpression.IsNull(child)))
        })
            Assert.Same(query, query.FoldLookupJoins());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Folded_marker_distinguishes_a_null_payload_from_a_missing_match()
    {
        var query = MarkerLookup(SqlExpression.Binary(SqlBinaryOperator.Equal,
            SqlExpression.Column("lines", "parent"), SqlExpression.Column("p", "id")));
        var folded = query.FoldLookupJoins();
        Assert.NotSame(query, folded);
        await using var db = new Npgsql.NpgsqlConnection(
            Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"));
        await db.OpenAsync();
        await using var setup = new Npgsql.NpgsqlCommand("""
            CREATE TEMP TABLE parents(id int);
            CREATE TEMP TABLE children(owner int, value text);
            INSERT INTO parents VALUES (1), (2);
            INSERT INTO children VALUES (1, NULL), (NULL, 'unrelated');
            """, db);
        await setup.ExecuteNonQueryAsync();
        foreach (var statement in new[] { query, folded })
        {
            var sql = statement.ToCommandTemplate(PostgresSqlDialect.Instance).Text;
            await using var command = new Npgsql.NpgsqlCommand(sql + " ORDER BY 1", db);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(await reader.ReadAsync());
            Assert.Equal(2, reader.GetInt32(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.IsDBNull(2));
            Assert.False(await reader.ReadAsync());
        }
    }

    [Fact]
    public void ColumnProjectionFoldingPreservesOutputOrderAndRespectsBarriers()
    {
        static SqlSelectBuilder Source() => new SqlSelectBuilder(new SqlQualifiedTable("roots"), "r")
            .Select(SqlExpression.Column("r", "id"), "key")
            .Select(SqlExpression.Column("r", "name"), "label");
        static SqlSelectQuery Rename(SqlSelectQuery input) => new SqlSelectBuilder(input, "q")
            .Select(SqlExpression.Column("q", "label"), "title")
            .Select(SqlExpression.Column("q", "key"), "id").BuildQuery();

        var renamed = Rename(Source().BuildQuery());
        var reordered = new SqlSelectBuilder(new SqlQualifiedTable("roots"), "r")
            .Select(SqlExpression.Column("r", "name"), "title")
            .Select(SqlExpression.Column("r", "id"), "id").BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Equal(reordered.Text, renamed.FoldResultProjections().ToCommandTemplate(PostgresSqlDialect.Instance).Text);
        var query = new SqlSelectBuilder(renamed, "s")
            .Select(SqlExpression.Column("s", "title"), "result").BuildQuery();
        var expected = new SqlSelectBuilder(new SqlQualifiedTable("roots"), "r")
            .Select(SqlExpression.Column("r", "name"), "result").BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Equal(expected.Text, query.FoldResultProjections().ToCommandTemplate(PostgresSqlDialect.Instance).Text);
        foreach (var source in new[] { Source().Distinct(), Source().Limit(1),
            Source().OrderBy(SqlExpression.Column("r", "id")), Source().Select(SqlExpression.Constant(true), "present") })
        {
            var barrier = Rename(source.BuildQuery());
            Assert.Same(barrier, barrier.FoldResultProjections());
        }
    }

    [Fact]
    public void ResultProjectionCanRepeatAnOrderedPageButCannotChangeItsBoundary()
    {
        var source = new SqlQualifiedTable("entries");
        var id = SqlExpression.Column("e", "id");
        var name = SqlExpression.Column("e", "name");
        var page = new SqlSelectBuilder(source, "e")
            .Select(id, "key").Select(name, "value").Select(id, "hidden")
            .Where(SqlExpression.Binary(SqlBinaryOperator.GreaterThan, id, SqlExpression.RuntimeParameter("after")))
            .OrderBy(name, SqlSortDirection.Descending, SqlNullPlacement.First)
            .OrderBy(id).OffsetLimit(3, 8).BuildQuery();
        SqlSelectBuilder Result() => new SqlSelectBuilder(page, "q")
            .Select(SqlExpression.Column("q", "value"), "title")
            .Select(SqlExpression.Column("q", "key"), "number");
        SqlSelectBuilder Ordered() => Result().OrderBy(SqlExpression.Column("q", "value"),
            SqlSortDirection.Descending, SqlNullPlacement.First);

        var query = Ordered().OrderBy(SqlExpression.Column("q", "hidden")).BuildQuery();
        var expected = new SqlSelectBuilder(source, "e")
            .Select(name, "title").Select(id, "number")
            .Where(SqlExpression.Binary(SqlBinaryOperator.GreaterThan, id, SqlExpression.RuntimeParameter("after")))
            .OrderBy(name, SqlSortDirection.Descending, SqlNullPlacement.First)
            .OrderBy(id).OffsetLimit(3, 8).BuildTemplate(PostgresSqlDialect.Instance);
        var actual = query.FoldResultProjections().ToCommandTemplate(PostgresSqlDialect.Instance);
        Assert.Equal(expected.Text, actual.Text);

        // An explicit order immediately before the page must also collapse.
        var ordered = new SqlSelectBuilder(source, "e")
            .Select(id, "key").Select(name, "value").Select(id, "hidden")
            .Where(SqlExpression.Binary(SqlBinaryOperator.GreaterThan, id, SqlExpression.RuntimeParameter("after")))
            .OrderBy(name, SqlSortDirection.Descending, SqlNullPlacement.First)
            .OrderBy(id).BuildQuery();
        var projectedPage = new SqlSelectBuilder(ordered, "q")
            .Select(SqlExpression.Column("q", "value"), "title")
            .Select(SqlExpression.Column("q", "key"), "number")
            .OrderBy(SqlExpression.Column("q", "value"), SqlSortDirection.Descending, SqlNullPlacement.First)
            .OrderBy(SqlExpression.Column("q", "hidden")).OffsetLimit(3, 8).BuildQuery();
        Assert.Equal(expected.Text, projectedPage.FoldResultProjections().ToCommandTemplate(PostgresSqlDialect.Instance).Text);

        var key = SqlExpression.Column("q", "hidden");
        foreach (var barrier in new[]
        {
            Result(), Ordered(), Ordered().OrderBy(key, SqlSortDirection.Descending),
            Ordered().OrderBy(key, nullPlacement: SqlNullPlacement.First),
            Ordered().OrderBy(SqlExpression.Column("q", "value")),
            Ordered().OrderBy(key).Limit(1), Ordered().OrderBy(key).Distinct()
        })
        {
            var original = barrier.BuildQuery();
            Assert.Same(original, original.FoldResultProjections());
        }
    }

    [Fact]
    public void ForUpdateLocksABaseTableAndRejectsUnsupportedQueryShapes()
    {
        static SqlSelectBuilder Query() => new SqlSelectBuilder(new SqlQualifiedTable("public", "roots"), "r")
            .Select(SqlExpression.Column("r", "id"), "id");
        Assert.EndsWith("FOR UPDATE", Query().ForUpdate().Build(PostgresSqlDialect.Instance).Text);
        Assert.Throws<InvalidOperationException>(() => new SqlSelectBuilder()
            .Select(SqlExpression.Constant(1), "id").ForUpdate().BuildQuery());
        Assert.Throws<InvalidOperationException>(() => Query().Join(new SqlQualifiedTable("public", "other"), "o", SqlJoinKind.Cross).ForUpdate().BuildQuery());
        Assert.Throws<InvalidOperationException>(() => Query().Distinct().ForUpdate().BuildQuery());
        Assert.Throws<InvalidOperationException>(() => Query().GroupBy(SqlExpression.Column("r", "id")).ForUpdate().BuildQuery());
        Assert.Throws<InvalidOperationException>(() => new SqlSelectBuilder(Query().BuildQuery(), "nested")
            .Select(SqlExpression.Column("nested", "id"), "id").ForUpdate().BuildQuery());
    }

    [Fact]
    public void RowNumberUsesSharedOrderingEscapingAndRuntimeSlots()
    {
        var runtime = SqlExpression.RuntimeParameter("offset");
        var template = new SqlSelectBuilder(new SqlQualifiedTable("public", "candidates"), "c")
            .Select(runtime, "offset")
            .Select(SqlExpression.RowNumber([SqlExpression.Column("c", "category\"$1")],
                [new(SqlExpression.Binary(SqlBinaryOperator.Add, SqlExpression.Column("c", "score"), runtime),
                    SqlSortDirection.Descending, SqlNullPlacement.First),
                 new(SqlExpression.Column("c", "id"))]), "rank")
            .BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Single(template.Parameters);
        Assert.Equal("SELECT $1 AS \"offset\", ROW_NUMBER() OVER (PARTITION BY \"c\".\"category\"\"$1\" "
            + "ORDER BY (\"c\".\"score\" + $1) DESC NULLS FIRST, \"c\".\"id\" ASC NULLS LAST) AS \"rank\" "
            + "FROM \"public\".\"candidates\" AS \"c\"", template.Text);
    }

    [Fact]
    public void ScalarSubqueriesShareTheOuterRuntimeBindingAndSerializeAsTemplates()
    {
        var child = new SqlSelectBuilder(new SqlQualifiedTable("public", "loads"), "l")
            .Select(SqlExpression.Column("l", "status"), "status")
            .Where(SqlExpression.Binary(SqlBinaryOperator.Equal,
                SqlExpression.Column("l", "id"), SqlExpression.RuntimeParameter("id")))
            .Limit(1).BuildQuery();
        var template = new SqlSelectBuilder()
            .Select(SqlExpression.RuntimeParameter("id"), "id")
            .Select(SqlExpression.ScalarSubquery(child), "status")
            .BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Single(template.Parameters);
        Assert.Equal("SELECT $1 AS \"id\", (SELECT \"l\".\"status\" AS \"status\" FROM \"public\".\"loads\" AS \"l\" WHERE (\"l\".\"id\" = $1) LIMIT 1) AS \"status\"", template.Text);
        var restored = System.Text.Json.JsonSerializer.Deserialize<SqlCommandTemplate>(
            System.Text.Json.JsonSerializer.Serialize(template))!;
        Assert.Equal(template.Text, restored.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["id"] = 7L }).Text);
    }

    [Fact]
    public void Build_QuotesEveryIdentifierAsOneInjectionSafeToken()
    {
        const string schema = "public\"; DROP SCHEMA public; --";
        const string table = "loads; DELETE FROM customers";
        const string source = "l\" JOIN secrets ON TRUE --";
        const string column = "id\"; SELECT pg_sleep(10); --";
        const string result = "value\" FROM secrets --";

        var statement = new SqlSelectBuilder(
                new SqlQualifiedTable(schema, table),
                source)
            .Select(SqlExpression.Column(source, column), result)
            .Build(PostgresSqlDialect.Instance);

        Assert.Equal(
            "SELECT \"l\"\" JOIN secrets ON TRUE --\".\"id\"\"; SELECT pg_sleep(10); --\" AS "
            + "\"value\"\" FROM secrets --\" FROM \"public\"\"; DROP SCHEMA public; --\"."
            + "\"loads; DELETE FROM customers\" AS \"l\"\" JOIN secrets ON TRUE --\"",
            statement.Text);
        Assert.Empty(statement.Parameters);
        Assert.Throws<ArgumentException>(() => PostgresSqlDialect.Identifier("invalid\0identifier"));
    }

    [Fact]
    public void Identifier_RejectsUtf8NamesThatPostgresWouldSilentlyTruncate()
    {
        Assert.Equal(
            new string('a', PostgresSqlDialect.StandardMaxUtf8ByteLength),
            PostgresSqlDialect.Identifier(new string('a', PostgresSqlDialect.StandardMaxUtf8ByteLength)).Value);
        Assert.Throws<ArgumentException>(() =>
            PostgresSqlDialect.Identifier(new string('a', PostgresSqlDialect.StandardMaxUtf8ByteLength + 1)));

        Assert.Equal(new string('\u00e9', 31), PostgresSqlDialect.Identifier(new string('\u00e9', 31)).Value);
        Assert.Throws<ArgumentException>(() => PostgresSqlDialect.Identifier(new string('\u00e9', 32)));
        Assert.Throws<ArgumentException>(() => PostgresSqlDialect.Identifier("invalid\ud800"));
    }

    [Fact]
    public void BuildTemplate_DoesNotTreatQuotedIdentifierDigitsAsParameterSlots()
    {
        var template = new SqlSelectBuilder(
                new SqlQualifiedTable("public", "loads$1"),
                "l$2")
            .Select(SqlExpression.Column("l$2", "amount\"$3"), "result$4")
            .BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Empty(template.Parameters);
        Assert.Contains("\"amount\"\"$3\"", template.Text, StringComparison.Ordinal);
        Assert.Equal(template.Text, template.Bind(PostgresSqlDialect.Instance).Text);
    }

    [Fact]
    public void Values_RejectTextOutsideTheExactPostgresUtf8Domain()
    {
        Assert.Throws<ArgumentException>(() => SqlExpression.Constant("invalid\0text"));
        Assert.Throws<ArgumentException>(() => SqlExpression.Constant("invalid\ud800"));

        var template = new SqlSelectBuilder()
            .Select(SqlExpression.RuntimeParameter("value"), "value")
            .BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Throws<ArgumentException>(() => template.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["value"] = "invalid\0text" }));
        Assert.Throws<ArgumentException>(() => template.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["value"] = "invalid\ud800" }));

        var bytes = new byte[] { 0, 255, 0 };
        var bound = template.Bind(PostgresSqlDialect.Instance, new Dictionary<string, object?> { ["value"] = bytes });
        var firstRead = Assert.IsType<byte[]>(Assert.Single(bound.Parameters).Value);
        Assert.Equal(bytes, firstRead);
        Assert.NotSame(bytes, firstRead);
        firstRead[0] = 42;
        Assert.Equal(bytes, Assert.IsType<byte[]>(Assert.Single(bound.Parameters).Value));

        Assert.Throws<ArgumentException>(() => template.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["value"] = new object() }));
        Assert.Throws<ArgumentException>(() => template.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["value"] = DateTime.UtcNow }));
        Assert.Throws<ArgumentException>(() => template.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?>
            {
                ["value"] = new DateTime(2026, 7, 18).AddTicks(1)
            }));
        var nonUtcInstant = new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.FromHours(2));
        Assert.Throws<ArgumentException>(() => new SqlSelectBuilder().Select(SqlExpression.Constant(nonUtcInstant), "value").BuildTemplate(PostgresSqlDialect.Instance));
        Assert.Throws<ArgumentException>(() => template.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["value"] = nonUtcInstant }));
    }

    [Fact]
    public void PersistedTimestampConstantsRequireCanonicalPostgresTemporalDomain()
    {
        _ = new SqlConstant(
            SqlConstantKind.Timestamp,
            "2026-07-18T12:00:00.0000010");
        _ = new SqlConstant(
            SqlConstantKind.TimestampWithTimeZone,
            "2026-07-18T12:00:00.0000010+00:00");

        Assert.Throws<ArgumentException>(() => PostgresSqlDialect.Instance.ValidateParameter(new SqlConstant(
            SqlConstantKind.Timestamp,
            "2026-07-18T12:00:00.0000001").ToClrValue()));
        Assert.Throws<ArgumentException>(() => PostgresSqlDialect.Instance.ValidateParameter(new SqlConstant(
            SqlConstantKind.TimestampWithTimeZone,
            "2026-07-18T12:00:00.0000001+00:00").ToClrValue()));
        Assert.Throws<ArgumentException>(() => PostgresSqlDialect.Instance.ValidateParameter(new SqlConstant(
            SqlConstantKind.TimestampWithTimeZone,
            "2026-07-18T12:00:00.0000010+02:00").ToClrValue()));
    }

    [Fact]
    public void BuildTemplate_ParameterizesValuesDeterministicallyAndBindsRuntimeValues()
    {
        var builder = new SqlSelectBuilder(new SqlQualifiedTable("public", "loads"), "l")
            .Select(SqlExpression.Column("l", "id"), "id")
            .Where(SqlExpression.Binary(
                SqlBinaryOperator.Equal,
                SqlExpression.Column("l", "status"),
                SqlExpression.RuntimeParameter("status")))
            .Where(SqlExpression.Binary(
                SqlBinaryOperator.GreaterThan,
                SqlExpression.Column("l", "amount"),
                SqlExpression.Constant(10m)))
            .Where(SqlExpression.Binary(
                SqlBinaryOperator.NotEqual,
                SqlExpression.Column("l", "prior_status"),
                SqlExpression.RuntimeParameter("status")));

        var first = builder.BuildTemplate(PostgresSqlDialect.Instance);
        var second = builder.BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Equal(first.Text, second.Text);
        Assert.Equal(
            "SELECT \"l\".\"id\" AS \"id\" FROM \"public\".\"loads\" AS \"l\" "
            + "WHERE (\"l\".\"status\" = $1) AND (\"l\".\"amount\" > $2) "
            + "AND (\"l\".\"prior_status\" <> $1)",
            first.Text);
        Assert.Equal(
            [
                (1, SqlParameterBindingKind.Runtime, "status", null),
                (2, SqlParameterBindingKind.Constant, null, 10m)
            ],
            first.Parameters.Select(static parameter =>
                (parameter.Position, parameter.Kind, parameter.Binding, parameter.ConstantValue)));

        var bound = first.Bind(PostgresSqlDialect.Instance, new Dictionary<string, object?> { ["status"] = "Open" });
        Assert.Equal(first.Text, bound.Text);
        Assert.Equal(
            [(1, "status", (object?)"Open"), (2, null, (object?)10m)],
            bound.Parameters.Select(static parameter =>
                (parameter.Position, parameter.Binding, parameter.Value)));
        Assert.Throws<ArgumentException>(() => first.Bind(PostgresSqlDialect.Instance, new Dictionary<string, object?>()));
        Assert.Throws<ArgumentException>(() => first.Bind(PostgresSqlDialect.Instance,
            new Dictionary<string, object?> { ["status"] = "Open", ["unknown"] = 1 }));
    }

    [Fact]
    public void Exists_ComposesCorrelatedQueriesWithOneDeterministicParameterContext()
    {
        var occurrence = new SqlSelectBuilder(
                new SqlQualifiedTable("public", "order_stops"),
                "s")
            .Select(SqlExpression.Constant(1), "match")
            .Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.Column("s", "order_id"),
                right: SqlExpression.Column("o", "id")))
            .Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.Column("s", "location_id"),
                right: SqlExpression.RuntimeParameter("location")))
            .BuildQuery();

        var template = new SqlSelectBuilder(
                new SqlQualifiedTable("public", "orders"),
                "o")
            .Select(SqlExpression.Column("o", "id"), "id")
            .Where(SqlExpression.Exists(occurrence))
            .BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Equal(
            "SELECT \"o\".\"id\" AS \"id\" FROM \"public\".\"orders\" AS \"o\" "
            + "WHERE EXISTS (SELECT $1 AS \"match\" FROM \"public\".\"order_stops\" AS \"s\" "
            + "WHERE (\"s\".\"order_id\" = \"o\".\"id\") AND (\"s\".\"location_id\" = $2))",
            template.Text);
        Assert.Equal(2, template.Parameters.Length);
        Assert.Equal("location", template.Parameters[1].Binding);
    }

    [Fact]
    public void MutationBuildersShareSafeIdentifiersExpressionsAndParameterTemplates()
    {
        SqlQualifiedTable table = new("transport", "loads");
        var insert = new SqlInsertBuilder(table)
            .Value("tenant_id", SqlExpression.RuntimeParameter("tenant"))
            .Value("load_id", SqlExpression.RuntimeParameter("id"))
            .Value("status", SqlExpression.RuntimeParameter("status"))
            .OnConflictDoUpdate(
                conflictColumns: ["tenant_id", "load_id"],
                excludedUpdateColumns: ["status"])
            .Returning(SqlExpression.UnqualifiedColumn("xmin"), "concurrency_token")
            .BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Equal(
            "INSERT INTO \"transport\".\"loads\" (\"tenant_id\", \"load_id\", \"status\") "
            + "VALUES ($1, $2, $3) ON CONFLICT (\"tenant_id\", \"load_id\") DO UPDATE SET "
            + "\"status\" = EXCLUDED.\"status\" RETURNING \"xmin\" AS \"concurrency_token\"",
            insert.Text);
        Assert.Equal(
            ["tenant", "id", "status"],
            insert.Parameters.Select(static parameter => parameter.Binding));

        var deduplicatedInsert = new SqlInsertBuilder(table)
            .Value("tenant_id", SqlExpression.RuntimeParameter("tenant"))
            .Value("load_id", SqlExpression.RuntimeParameter("id"))
            .OnConflictDoNothing(["tenant_id", "load_id"])
            .BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Equal(
            "INSERT INTO \"transport\".\"loads\" (\"tenant_id\", \"load_id\") VALUES ($1, $2) "
            + "ON CONFLICT (\"tenant_id\", \"load_id\") DO NOTHING",
            deduplicatedInsert.Text);

        var clock = new SqlSelectBuilder()
            .Select(SqlExpression.Intrinsic(PostgresSqlDialect.ClockTimestampIntrinsic), "provider_now")
            .BuildTemplate(PostgresSqlDialect.Instance);
        Assert.Equal("SELECT CLOCK_TIMESTAMP() AS \"provider_now\"", clock.Text);

        var update = new SqlUpdateBuilder(table)
            .Set("load_id", SqlExpression.RuntimeParameter("id"))
            .Set("status", SqlExpression.RuntimeParameter("status"))
            .Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.UnqualifiedColumn("load_id"),
                right: SqlExpression.RuntimeParameter("id")))
            .Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.UnqualifiedColumn("xmin"),
                right: SqlExpression.RuntimeParameter("expected-concurrency")))
            .Returning(SqlExpression.UnqualifiedColumn("xmin"), "concurrency_token")
            .BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Equal(
            "UPDATE \"transport\".\"loads\" SET \"load_id\" = $1, \"status\" = $2 "
            + "WHERE (\"load_id\" = $1) AND (\"xmin\" = $3) "
            + "RETURNING \"xmin\" AS \"concurrency_token\"",
            update.Text);
        Assert.Equal(
            ["id", "status", "expected-concurrency"],
            update.Parameters.Select(static parameter => parameter.Binding));

        var delete = new SqlDeleteBuilder(table)
            .Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.UnqualifiedColumn("tenant_id"),
                right: SqlExpression.RuntimeParameter("tenant")))
            .Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.UnqualifiedColumn("load_id"),
                right: SqlExpression.RuntimeParameter("id")))
            .Returning(SqlExpression.UnqualifiedColumn("load_id"), "deleted_id")
            .BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Equal(
            "DELETE FROM \"transport\".\"loads\" WHERE (\"tenant_id\" = $1) AND (\"load_id\" = $2) "
            + "RETURNING \"load_id\" AS \"deleted_id\"",
            delete.Text);
        Assert.Equal(
            ["tenant", "id"],
            delete.Parameters.Select(static parameter => parameter.Binding));
    }

    [Fact]
    public void MutationBuildersRejectIncompleteOrUnrestrictedCommands()
    {
        SqlQualifiedTable table = new("transport", "loads");
        var unrestricted = new SqlUpdateBuilder(table)
            .Set("status", SqlExpression.RuntimeParameter("status"));
        var unrestrictedDelete = new SqlDeleteBuilder(table);
        var incompleteUpsert = new SqlInsertBuilder(table)
            .Value("load_id", SqlExpression.RuntimeParameter("id"))
            .OnConflictDoUpdate(
                conflictColumns: ["tenant_id", "load_id"],
                excludedUpdateColumns: ["status"]);

        Assert.Throws<InvalidOperationException>(() => unrestricted.BuildTemplate(PostgresSqlDialect.Instance));
        Assert.Throws<InvalidOperationException>(() => unrestrictedDelete.BuildTemplate(PostgresSqlDialect.Instance));
        Assert.Throws<InvalidOperationException>(() => incompleteUpsert.BuildTemplate(PostgresSqlDialect.Instance));
    }

    [Fact]
    public void Build_ComposesDerivedJoinAggregateFilterAndNullAwareKeysetPaging()
    {
        var activeLoads = new SqlSelectBuilder(
                new SqlQualifiedTable("transport", "loads"),
                "l")
            .Select(SqlExpression.Column("l", "customer_id"), "customer_id")
            .Select(
                SqlExpression.Aggregate(
                    SqlAggregateFunction.Sum,
                    SqlExpression.Column("l", "amount"),
                    SqlExpression.Binary(
                        SqlBinaryOperator.Equal,
                        SqlExpression.Column("l", "active"),
                        SqlExpression.Constant(true))),
                "active_total")
            .GroupBy(SqlExpression.Column("l", "customer_id"))
            .BuildQuery();
        var keyset = SqlExpression.KeysetAfter(
        [
            new(
                SqlExpression.Column("c", "name"),
                SqlExpression.RuntimeParameter("after-name"),
                SqlSortDirection.Ascending,
                SqlNullPlacement.Last),
            new(
                SqlExpression.Column("c", "id"),
                SqlExpression.RuntimeParameter("after-id"),
                SqlSortDirection.Ascending,
                SqlNullPlacement.Last)
        ]);

        var template = new SqlSelectBuilder(
                new SqlQualifiedTable("transport", "customers"),
                "c")
            .Select(SqlExpression.Column("c", "id"), "customer_id")
            .Select(SqlExpression.Column("t", "active_total"), "active_total")
            .Join(
                activeLoads,
                "t",
                SqlJoinKind.Left,
                SqlExpression.Binary(
                    SqlBinaryOperator.Equal,
                    SqlExpression.Column("c", "id"),
                    SqlExpression.Column("t", "customer_id")))
            .Where(keyset)
            .OrderBy(SqlExpression.Column("c", "name"))
            .OrderBy(SqlExpression.Column("c", "id"))
            .Limit(25)
            .BuildTemplate(PostgresSqlDialect.Instance);

        Assert.Contains(
            "LEFT JOIN (SELECT \"l\".\"customer_id\" AS \"customer_id\", "
            + "SUM(\"l\".\"amount\") FILTER (WHERE (\"l\".\"active\" = $1)) AS \"active_total\"",
            template.Text,
            StringComparison.Ordinal);
        Assert.Contains("GROUP BY \"l\".\"customer_id\") AS \"t\" ON", template.Text, StringComparison.Ordinal);
        Assert.Contains("IS NOT DISTINCT FROM", template.Text, StringComparison.Ordinal);
        Assert.EndsWith(
            "ORDER BY \"c\".\"name\" ASC NULLS LAST, \"c\".\"id\" ASC NULLS LAST LIMIT 25",
            template.Text,
            StringComparison.Ordinal);
        Assert.Equal(
            [
                (SqlParameterBindingKind.Constant, (string?)null, (object?)true),
                (SqlParameterBindingKind.Runtime, "after-name", null),
                (SqlParameterBindingKind.Runtime, "after-id", null)
            ],
            template.Parameters.Select(static parameter =>
                (parameter.Kind, parameter.Binding, parameter.ConstantValue)));

        var bound = template.Bind(PostgresSqlDialect.Instance, new Dictionary<string, object?>
        {
            ["after-name"] = "Acme",
            ["after-id"] = "customer-42"
        });
        Assert.Equal([true, "Acme", "customer-42"], bound.Parameters.Select(static parameter => parameter.Value));
    }
}
