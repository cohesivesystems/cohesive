using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Scalar = Cohesive.Adapters.Postgres.PostgresRelationQueryScalarType;
using Row = System.Collections.Immutable.ImmutableArray<object?>;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresNestedProjectionTests
{
    [JsonConverter(typeof(JsonStringEnumConverter<State>))]
    public enum State { [JsonStringEnumMemberName("open")] Open, Closed }

    public sealed record Input(string Id, State Status, string Code, int Quantity);
    public sealed record Item(string Code, int Quantity);
    public sealed record Detail(string Id, State Status, IReadOnlyList<Item> Lines);

    public sealed record Siblings(string Id, IReadOnlyList<Item> Lines, IReadOnlyList<Item> Notes);

    // Declare Notes first, opposite the DTO binding order, and reuse the item type.
    static RelationQuery<string, Siblings?> SiblingQuery(bool ordered = false) =>
        new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<Siblings>("siblings", (q, id, output) =>
        {
            var rows = q.Source<Input>().Where(row => row.Id == id.Value);
            return output.From(rows).Key(rows, row => row.Id, d => d.Id)
                .Collection(d => d.Notes, rows, row => row.Code, c => c.Code, items =>
                {
                    items.Field(c => c.Quantity, rows, row => row.Quantity);
                    if (ordered) items.OrderBy(c => c.Quantity);
                })
                .Collection(d => d.Lines, rows, row => row.Code, c => c.Code,
                    items => items.Field(c => c.Quantity, rows, row => row.Quantity));
        });

    static PostgresNestedProjection<Siblings?>? PrepareSiblings(RelationQuery<string, Siblings?> query)
    {
        var request = query.CompilationRequest;
        var assembly = request.DefinitionDocument.Definition.Assembly!;
        var graph = request.ShapeDocuments.Single(d => d.Graph.Id == assembly.Shape.GraphId).Graph;
        return PostgresNestedProjection<Siblings?>.Prepare(assembly, graph,
            ["slot_0", "slot_1", "slot_2", "slot_3", "slot_4"], [[], [5], [5], [6], [6]], stream: true);
    }

    [Fact]
    public void Siblings_match_portable_assembly_with_independent_presence_identity_and_order()
    {
        var query = SiblingQuery();
        var plan = Assert.IsType<PostgresNestedProjection<Siblings?>>(PrepareSiblings(query));
        Assert.False(plan.CanStream);
        Assert.Null(plan.PrepareJson());
        Assert.Null(PrepareSiblings(SiblingQuery(ordered: true)));
        Assert.True(plan.TryProject([], default, out var missing));
        Assert.Null(missing);

        Row a = ["p", "b", 2, "a", 3, true, true];
        Row b = ["p", "a", 1, "b", 4, true, true];
        Row c = ["p", "a", 1, "a", 3, true, true];
        Row d = ["p", "b", 2, "b", 4, true, true];
        Row note = ["p", "a", 1, "hidden", 7, true, false];
        Row line = ["p", null, null, "a", 3, true, true];
        Row empty = ["p", null, null, null, null, false, false];
        Check([a, b, d, a, c, line, note, empty]);
        Check([line, line]);
        Check([note]);
        Check([empty]);

        void Check(ImmutableArray<Row> rows)
        {
            var expected = query.AssembleResult([.. rows.Select(ObserveSiblings)]);
            Assert.True(plan.TryProject(rows, default, out var actual));
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        }

        static ObservationValue ObserveSiblings(Row row)
        {
            var fields = new Dictionary<string, object?> { ["slot_0"] = row[0] };
            if (row[5] is true)
            {
                fields.Add("slot_1", row[1]);
                fields.Add("slot_2", row[2]);
            }
            if (row[6] is true)
            {
                fields.Add("slot_3", row[3]);
                fields.Add("slot_4", row[4]);
            }
            return ObservationValue.FromObject(fields);
        }
    }

    [Fact]
    public void Either_sibling_can_reject_without_mutating_buffered_rows()
    {
        var plan = PrepareSiblings(SiblingQuery())!;
        Row first = ["p", "a", 1, "a", 2, true, true];
        Check(["p", "a", 3, "a", 2, true, true], PostgresProjectionRejection.ConflictingChild);
        Check(["p", "a", 1, "a", 3, true, true], PostgresProjectionRejection.ConflictingChild);
        Check(["p", "a", null, "a", 2, true, true], PostgresProjectionRejection.InvalidChildField);
        Check(["p", " ", 1, "a", 2, true, true], PostgresProjectionRejection.InvalidChildIdentity);
        Check(["q", "a", 1, "a", 2, true, true], PostgresProjectionRejection.ConflictingParent);
        Assert.Throws<OperationCanceledException>(() => plan.TryProject([first], new(true), out _));

        void Check(Row other, PostgresProjectionRejection expected)
        {
            ImmutableArray<Row> rows = [first, first, other];
            Assert.False(plan.TryProject(rows, default, out var result, out var reason));
            Assert.Null(result);
            Assert.Equal(expected, reason);
            Assert.Equal(new[] { first, first, other }, rows);
        }
    }

    static RelationQuery<string, Detail?> Query() =>
        new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<Detail>("details", (q, id, output) =>
        {
            var rows = q.Source<Input>().Where(row => row.Id == id.Value);
            return output.From(rows).Key(rows, row => row.Id, d => d.Id)
                .Field(d => d.Status, rows, row => row.Status)
                .Collection(d => d.Lines, rows, row => row.Code, c => c.Code,
                    items => items.Field(c => c.Quantity, rows, row => row.Quantity));
        });

    // Deliberately put the child slots first, independent of authoring order.
    static readonly string[] Names = ["slot_3", "slot_2", "slot_0", "slot_1"];
    static readonly int[][] Dependencies = [[4, 5], [4], [], []];

    static PostgresNestedProjection<Detail?>? Prepare(RelationQuery<string, Detail?> query, string[] names, bool stream = false)
    {
        var request = query.CompilationRequest;
        var assembly = request.DefinitionDocument.Definition.Assembly!;
        var graph = request.ShapeDocuments.Single(d => d.Graph.Id == assembly.Shape.GraphId).Graph;
        return PostgresNestedProjection<Detail?>.Prepare(assembly, graph, names, Dependencies, stream);
    }

    static ObservationValue Observe(Row row)
    {
        var fields = new Dictionary<string, object?> { ["slot_0"] = row[2], ["slot_1"] = row[3] };
        if (row[4] is true)
        {
            fields.Add("slot_2", row[1]);
            if (row[5] is true) fields.Add("slot_3", row[0]);
        }
        return ObservationValue.FromObject(fields);
    }

    [Fact]
    public void Json_order_preserves_ordinal_keys_and_falls_back_on_ambiguous_prefixes()
    {
        var plan = Prepare(Query(), Names, stream: true)!.PrepareJson()!;
        var random = new Random(635);
        foreach (var size in new[] { 31, 32, 512 })
        {
            var keys = Enumerable.Range(0, size).Select(i => $"group-{i:D4}").ToArray();
            random.Shuffle(keys);
            Check(keys);
            Check([.. keys, "a", "a\0", "abcdef-two", "abcdef-one"]);
            Check([.. keys, "\uE000", "\U00010000"]);
            Check([.. keys, keys[0]]);
            var conflict = plan.Begin();
            foreach (var code in keys) conflict.Add([1, code, "parent", "open", true, true]);
            conflict.Add([2, keys[0], "parent", "open", true, true]);
            Assert.False(conflict.TryFinish(default, out _));
            Assert.Equal(PostgresProjectionRejection.ConflictingChild, conflict.Rejection);
        }

        void Check(string[] keys)
        {
            var stream = plan.Begin();
            foreach (var code in keys) stream.Add([code.Length, code, "parent", "open", true, true]);
            var lines = keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(code => new Item(code, code.Length)).ToArray();
            var expected = new Detail("parent", State.Open, lines);
            Assert.True(stream.TryFinish(default, out var result));
            Assert.Equal(lines.Length, result!.Value.ChildCount);
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web), result.Value.Bytes.ToArray());
        }
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(65537)]
    public void Ordering_preserves_the_last_position_at_and_beyond_the_packed_limit(int count)
    {
        var stream = Prepare(Query(), Names, stream: true)!.PrepareJson()!.Begin();
        for (var i = count - 1; i >= 0; i--)
            stream.Add([i, i.ToString("X5"), "parent", "open", true, true]);
        Assert.True(stream.TryFinish(default, out var result));
        Assert.Equal(count, result!.Value.ChildCount);
        using var document = JsonDocument.Parse(result.Value.Bytes);
        var lines = document.RootElement.GetProperty("lines");
        Assert.Equal(0, lines[0].GetProperty("quantity").GetInt32());
        Assert.Equal(count - 1, lines[count - 1].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public void Compiled_projection_matches_portable_assembly_for_empty_shuffled_and_repeated_children()
    {
        var query = Query();
        var plan = Assert.IsType<PostgresNestedProjection<Detail?>>(Prepare(query, Names));
        Assert.True(plan.TryProject([], default, out var empty));
        Assert.Null(empty);
        Row absent = [0, "hidden", "one", "open", null, true];
        Row noKey = [0, null, "one", "open", true, true];
        Assert.True(plan.TryProject([absent, noKey], default, out var parent));
        Assert.Empty(parent!.Lines);

        Row a = [7, "\uE000", "one", "open", true, true];
        Row b = [9, "\U00010000", "one", "open", true, true];
        ImmutableArray<Row> rows = [a, absent, b, a, noKey];
        var expected = query.AssembleResult([.. rows.Select(Observe)]);
        Assert.True(plan.TryProject(rows, default, out var actual));
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        Assert.Equal(State.Open, actual!.Status);
        Assert.Equal([new Item("\U00010000", 9), new Item("\uE000", 7)], actual.Lines);
        Assert.True(plan.TryProject(rows, default, out var next));
        Assert.NotSame(actual.Lines, next!.Lines);
    }

    static void Fill(PostgresArrayCell[] cells, Row values)
    {
        for (var i = 0; i < cells.Length; i++)
            cells[i] = PostgresArrayCell.FromObject(values[i]);
    }

    [Fact]
    public void Buffered_cells_preserve_width_presence_and_duplicate_identity()
    {
        var plan = Prepare(Query(), Names)!;
        using var buffer = plan.BeginBuffer();
        var first = buffer.NextRow(6);
        Fill(first, [int.MinValue, "a", "one", "open", true, true]);
        var second = buffer.NextRow(6);
        first.CopyTo(second, 0);
        Assert.True(buffer.TryProject(default, out var value, out _));
        Assert.Equal(new Item("a", int.MinValue), Assert.Single(value!.Lines));
        second[0] = PostgresArrayCell.FromInt64(int.MinValue);
        Assert.False(buffer.TryProject(default, out _, out var wrongWidth));
        Assert.Equal(PostgresProjectionRejection.InvalidChildField, wrongWidth);
        second[0] = PostgresArrayCell.FromInt32(int.MaxValue);
        Assert.False(buffer.TryProject(default, out _, out var conflict));
        Assert.Equal(PostgresProjectionRejection.ConflictingChild, conflict);
        second[0] = default;
        Assert.False(buffer.TryProject(default, out _, out var missing));
        Assert.Equal(PostgresProjectionRejection.InvalidChildField, missing);
        second[4] = PostgresArrayCell.FromObject(false);
        second[5] = PostgresArrayCell.FromObject(false);
        Assert.True(buffer.TryProject(default, out var absent, out _));
        Assert.Equal(value.Lines, absent!.Lines);
    }

    [Fact]
    public void Buffered_rows_are_exclusive_cleared_and_bounded_and_results_are_owned()
    {
        var plan = Prepare(Query(), Names)!;
        var buffer = plan.BeginBuffer();
        using var overlapping = plan.BeginBuffer();
        Assert.NotSame(buffer, overlapping);
        Assert.NotSame(buffer.ScalarBytes, overlapping.ScalarBytes);
        Array.Fill(buffer.ScalarBytes, (byte)0xff);
        var first = buffer.NextRow(6);
        Assert.NotSame(buffer.Modes, overlapping.Modes);
        Array.Fill(buffer.Modes, PostgresArrayReadMode.Utf8);
        Fill(first, [7, "a", "one", "open", true, true]);
        Assert.True(buffer.TryProject(default, out var result, out _));
        buffer.Dispose();
        Assert.All(first, cell => Assert.Null(cell.Snapshot()));
        var reused = plan.BeginBuffer();
        Assert.Same(buffer, reused);
        Assert.All(reused.Modes, mode => Assert.Equal(PostgresArrayReadMode.Unknown, mode));
        Assert.All(reused.ScalarBytes, value => Assert.Equal((byte)0, value));
        Assert.True(reused.TryProject(default, out var empty, out _));
        Assert.Null(empty);
        Assert.Same(first, reused.NextRow(6));
        first[0] = PostgresArrayCell.FromInt32(9);
        Assert.Throws<OperationCanceledException>(() => reused.TryProject(new(true), out _, out _));
        reused.Dispose();
        Assert.All(first, cell => Assert.Null(cell.Snapshot()));
        Assert.Equal(new Item("a", 7), Assert.Single(result!.Lines));

        var large = plan.BeginBuffer();
        for (int i = 0; i < 200; i++) large.NextRow(6);
        large.Dispose();
        using var fresh = plan.BeginBuffer();
        Assert.NotSame(large, fresh);
    }

    [Fact]
    public void Buffered_rejection_snapshots_every_duplicate_in_provider_order()
    {
        var plan = Prepare(Query(), Names)!;
        Row a = [1, "z", "one", "open", true, true];
        Row b = [2, "b", "one", "open", true, true];
        Row c = [3, "c", "one", "open", true, true];
        Row conflict = [4, "c", "one", "open", true, true];
        Row[] original = [a, a, b, c, conflict];
        var buffer = plan.BeginBuffer();
        foreach (var row in original) Fill(buffer.NextRow(row.Length), row);
        Assert.False(buffer.TryProject(default, out _, out var reason));
        Assert.Equal(PostgresProjectionRejection.ConflictingChild, reason);
        var fallback = buffer.Snapshot();
        buffer.Dispose();
        using var next = plan.BeginBuffer();
        Assert.Same(buffer, next);
        Array.Fill(next.NextRow(6), PostgresArrayCell.FromText("overwritten"));
        Assert.Equal(original.Length, fallback.Rows.Length);
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i].ToArray(), fallback.Rows[i].ToArray());
    }

    [Fact]
    public void Rejects_inconsistent_rows_before_construction_and_preserves_canonical_errors()
    {
        var query = Query();
        var plan = Prepare(query, Names)!;
        Row first = [7, "c", "one", "open", true, true];
        Row[] invalid =
        [
            [7, "c", "other", "open", true, true],
            [7, "c", "one", "Closed", true, true],
            [9, "c", "one", "open", true, true],
            [9, " ", "one", "open", true, true],
            [9, "d", "one", "open", true, false],
            [null, "d", "one", "open", true, true]
        ];
        foreach (var row in invalid)
        {
            Assert.False(plan.TryProject([first, row], default, out _));
            Assert.Throws<InvalidOperationException>(() => query.AssembleResult([Observe(first), Observe(row)]));
        }
        Assert.False(plan.TryProject([[1, "a", "one", "bogus", true, true]], default, out _));
        Assert.False(plan.TryProject([[1, "a", " ", "open", true, true]], default, out _));
        Assert.Throws<OperationCanceledException>(() => plan.TryProject([first], new(true), out _));
    }

    [Fact]
    public void Incomplete_or_duplicate_native_slots_cannot_select_a_factory()
    {
        var query = Query();
        Assert.Null(Prepare(query, ["slot_0", "slot_1", "slot_2", "other"]));
        Assert.Null(Prepare(query, ["slot_0", "slot_1", "slot_2", "slot_2"]));
    }

    [Fact]
    public void A_hidden_child_key_keeps_the_buffered_projection_even_with_early_construction_enabled()
    {
        var query = new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<Detail>("hidden", (q, id, output) =>
        {
            var rows = q.Source<Input>().Where(row => row.Id == id.Value);
            return output.From(rows).Key(rows, row => row.Id, d => d.Id)
                .Field(d => d.Status, rows, row => row.Status)
                .Collection(d => d.Lines, rows, row => row.Code,
                    items => items.Field(c => c.Code, rows, row => row.Id)
                        .Field(c => c.Quantity, rows, row => row.Quantity));
        });
        var request = query.CompilationRequest;
        var assembly = request.DefinitionDocument.Definition.Assembly!;
        var graph = request.ShapeDocuments.Single(d => d.Graph.Id == assembly.Shape.GraphId).Graph;
        var plan = PostgresNestedProjection<Detail?>.Prepare(assembly, graph,
            ["slot_0", "slot_1", "slot_2", "slot_3", "slot_4"], [[], [], [], [], []], stream: true);
        Assert.NotNull(plan);
        Assert.False(plan.CanStream);
        Assert.True(plan.TryProject([["one", "open", "b", "one", 2], ["one", "open", "a", "one", 3]], default, out var result));
        Assert.Equal([new Item("one", 3), new Item("one", 2)], result!.Lines);
    }

    [Fact]
    public void Factoring_groups_the_complete_parent_and_keeps_presence_in_child_order()
    {
        var plan = Prepare(Query(), Names, stream: true)!;
        Assert.Equal([2, 3], plan.ParentSlots());
        ImmutableArray<Scalar> types = [Scalar.Int32, Scalar.Text, Scalar.Text, Scalar.Text, Scalar.Boolean, Scalar.Boolean];
        const string bounded = "SELECT quantity, code, id, status, present, available FROM source LIMIT 9";
        var sql = new PostgresFactoredProjection(bounded, types, plan.ParentSlots()).Sql;
        Assert.Contains($"FROM ({bounded}) AS src", sql);
        Assert.Contains("""GROUP BY ((r.n - 1) / 1024), r.c2 COLLATE "C", r.c3 COLLATE "C" ORDER BY min(r.n)""", sql);
        foreach (var i in new[] { 0, 1, 4, 5 }) Assert.Contains($"array_agg(r.c{i} ORDER BY r.n)", sql);
        Assert.Throws<NotSupportedException>(() => new PostgresFactoredProjection(bounded, types, [2, 2]));
        Assert.Throws<NotSupportedException>(() => new PostgresFactoredProjection(bounded, types.SetItem(0, Scalar.Numeric), [2, 3]));
    }

    [Fact]
    public void Factored_children_preserve_admission_sorting_conflicts_and_reconstruction()
    {
        var query = Query();
        var plan = Prepare(query, Names, stream: true)!.PrepareJson(factored: true)!;
        Array[] columns = [
            new int?[] { 7, 4, null, 6, 9, 2 }, new string?[] { "b", "a", "c", "d", " ", "a" },
            null!, null!, new bool?[] { true, true, true, true, true, true },
            new bool?[] { true, true, true, null, true, true }
        ];
        var rows = plan.Begin();
        Assert.False(rows.TryChild(columns, 1));
        rows.Add([7, "b", "one", "open", true, true]);
        Assert.True(rows.TryChild(columns, 1));
        Assert.True(rows.TryChild(columns, 1));
        Assert.False(rows.TryChild(columns, 2));
        Assert.False(rows.TryChild(columns, 3));
        Assert.False(rows.TryChild(columns, 4));
        Assert.True(rows.TryFinish(default, out var result));
        var expected = new Detail("one", State.Open, [new Item("a", 4), new Item("b", 7)]);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web), result!.Value.Bytes.ToArray());

        var conflict = plan.Begin();
        conflict.Add([4, "a", "one", "open", true, true]);
        Assert.True(conflict.TryChild(columns, 5));
        Assert.False(conflict.TryFinish(default, out _));
        Assert.Equal(PostgresProjectionRejection.ConflictingChild, conflict.Rejection);

        var late = plan.Begin();
        late.Add([7, "b", "one", "open", true, true]);
        Assert.True(late.TryChild(columns, 1));
        late.Add([6, "d", "one", "Closed", true, true]);
        Assert.False(late.TryChild(columns, 1));
        Assert.False(late.TryFinish(default, out _));
        Assert.Equal(4, late.FallbackRows[1][0]);
        Assert.Throws<InvalidOperationException>(() => query.AssembleResult([.. late.FallbackRows.Select(Observe)]));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Nested_reader_resumes_after_large_fields_and_charges_each_ordinal_once()
    {
        await using var db = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var plan = Prepare(Query(), Names)!;
        // Cross several provider buffers, then read a null, a typed integer and a
        // second row. The final Boolean must fit exactly after the UTF-8 payloads.
        const int size = 32769;
        const long bytes = size * 2L + 2 * (sizeof(int) + sizeof(bool)) + 3 + 2 * 5;
        var command = new PostgresNpgsqlCommand($"""
            SELECT payload, missing, quantity, 'order'::text, present FROM (VALUES
                (1, repeat('é', {size}), NULL::text, 37, true),
                (2, '終', NULL::text, -1, false)
            ) v(n, payload, missing, quantity, present) ORDER BY n
            """, [], [Scalar.Text, Scalar.Text, Scalar.Int32, Scalar.Text, Scalar.Boolean], bytes, 2);

        async Task<ImmutableArray<Row>> Read(long limit)
        {
            using var buffer = plan.BeginBuffer();
            await PostgresNpgsqlExecution.ProjectNestedAsync<Detail?>(db, null,
                new(command with { MaximumResultBytes = limit }), buffer, default, null, utf8Text: true);
            return buffer.Snapshot().Rows;
        }

        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => Read(size * 2L - 1));
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => Read(bytes - 1));
        var rows = await Read(bytes);
        Assert.Equal(2, rows.Length);
        Assert.Same(rows[0][3], rows[1][3]);
        Assert.Equal(new object?[] { new string('é', size), null, 37, "order", true }, rows[0].ToArray());
        Assert.Equal(new object?[] { "終", null, -1, "order", false }, rows[1].ToArray());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Buffered_nested_integers_preserve_width_nulls_conversions_and_byte_limits()
    {
        await using var db = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var plan = Prepare(Query(), Names)!;
        // Two exact integers, then two provider conversions. Charge the projected
        // widths for non-null values across both rows, including two non-null booleans.
        var command = new PostgresNpgsqlCommand("""
            SELECT a, b, c, d, n = 1, NULL::boolean FROM (VALUES
                (1, '-2147483648'::int, 9223372036854775807::bigint, -37::smallint, NULL::int),
                (2, 2147483647, '-9223372036854775808'::bigint, NULL::smallint, 123456)
            ) v(n, a, b, c, d) ORDER BY n
            """, [], [Scalar.Int32, Scalar.Int64, Scalar.Int32, Scalar.Int64, Scalar.Boolean, Scalar.Boolean], 38, 2);

        async Task<ImmutableArray<Row>> Read(long limit)
        {
            using var buffer = plan.BeginBuffer();
            await PostgresNpgsqlExecution.ProjectNestedAsync<Detail?>(db, null,
                new(command with { MaximumResultBytes = limit }), buffer, default, null);
            return buffer.Snapshot().Rows;
        }

        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => Read(37));
        var rows = await Read(38);
        Assert.Equal(2, rows.Length);
        Assert.Equal(new object?[] { int.MinValue, long.MaxValue, -37, null, true, null }, rows[0].ToArray());
        Assert.Equal(new object?[] { int.MaxValue, long.MinValue, null, 123456L, false, null }, rows[1].ToArray());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Buffered_children_follow_provider_ordinals_and_decline_without_partial_charges()
    {
        // Quantity precedes Code on the wire. The tuple stores Code first.
        var singleton = new PostgresSingletonProjection(null, [false, false, true, true, false, false],
            2, false, [1, 0]);
        var json = Prepare(Query(), Names, stream: true)!.PrepareJson(singleton: singleton)!;
        var stream = json.Begin();
        stream.Add([1, "a", "parent", "open", true, true]);
        await using var db = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var command = db.CreateCommand("""
            SELECT quantity, code, 'parent'::text, 'open'::text
            FROM (VALUES (1, 2, NULL::text), (2, NULL, 'absent'), (3, 4, ' '), (4, 5, 'é')) v(n, quantity, code)
            ORDER BY n
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var budget = new PostgresNpgsqlResultBudget(8);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(await reader.ReadAsync());
            Assert.False(stream.TryBuffered(reader, budget));
            Assert.Equal(0, budget.ConsumedBytes);
        }
        Assert.True(await reader.ReadAsync());
        Assert.True(stream.TryBuffered(reader, budget));
        Assert.Equal(8, budget.ConsumedBytes); // Int32, two UTF-8 bytes and two presence flags.
        Assert.True(stream.TryFinish(default, out var result));
        var expected = new Detail("parent", State.Open, [new Item("a", 1), new Item("é", 5)]);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web), result!.Value.Bytes.ToArray());
    }

    [Fact]
    public void Web_json_matches_ordered_DTO_bytes_and_keeps_validation_before_output()
    {
        var query = Query();
        Assert.Null(Prepare(query, Names)!.PrepareJson());
        var json = Prepare(query, Names, stream: true)!.PrepareJson()!;
        var empty = json.Begin();
        Assert.True(empty.TryFinish(default, out var missing));
        Assert.Null(missing);
        empty = json.Begin();
        empty.Add([0, null, "one", "open", null, null]);
        Assert.True(empty.TryFinish(default, out var noChildren));
        Assert.Equal(0, noChildren!.Value.ChildCount);
        var rows = json.Begin();
        object?[] scratch = [1, "", "<one>", "open", true, true];
        rows.Add(scratch);
        scratch[0] = -2;
        scratch[1] = "𐀀";
        rows.Add(scratch);
        rows.Add(scratch);
        Array.Clear(scratch);
        Assert.True(rows.TryFinish(default, out var actual));
        var expected = new Detail("<one>", State.Open, [new Item("𐀀", -2), new Item("", 1)]);
        Assert.Equal(2, actual!.Value.ChildCount);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web), actual.Value.Bytes.ToArray());
        Assert.Equal(actual.Value.Bytes.ToArray(), json.Fallback(expected)!.Value.Bytes.ToArray());
        var bad = json.Begin();
        bad.Add([1, "x", "one", "open", true, true]);
        bad.Add([2, "x", "one", "open", true, true]);
        Assert.False(bad.TryFinish(default, out _));
        Assert.Equal(PostgresProjectionRejection.ConflictingChild, bad.Rejection);
        var late = json.Begin();
        late.Add([1, "x", "one", "open", true, true]);
        late.Add([2, "y", "one", "open", true, null]);
        Assert.False(late.TryFinish(default, out _));
        Assert.Equal(1, late.FallbackRows[0][0]);
        Assert.Throws<OperationCanceledException>(() => late.TryFinish(new(true), out _));
    }

    [Fact]
    public void Web_json_reuse_preserves_owned_bytes_after_growth_and_reset()
    {
        var plan = Prepare(Query(), Names, stream: true)!.PrepareJson()!;
        string[] codes = ["small", new string('<', 8192), "after", "other"];
        var snapshots = new List<ReadOnlyMemory<byte>>();
        foreach (var code in codes)
        {
            var stream = plan.Begin();
            stream.Add([1, code, "parent", "open", true, true]);
            Assert.True(stream.TryFinish(default, out var result));
            var bytes = result!.Value.Bytes;
            if (code.Length < 10)
            {
                Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out var segment));
                Assert.Equal(bytes.Length, segment.Array!.Length);
            }
            snapshots.Add(bytes);
        }
        for (var i = 0; i < codes.Length; i++)
        {
            var expected = new Detail("parent", State.Open, [new Item(codes[i], 1)]);
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web), snapshots[i].ToArray());
        }
    }

    [Fact]
    public void Web_json_reuse_keeps_overlapping_calls_and_returned_bytes_independent()
    {
        var plan = Prepare(Query(), Names, stream: true)!.PrepareJson()!;
        var snapshots = new PostgresWebJson[64];
        Parallel.For(0, snapshots.Length, i =>
        {
            var stream = plan.Begin();
            stream.Add([i, "child", $"parent-{i}", "open", true, true]);
            Assert.True(stream.TryFinish(default, out var result));
            snapshots[i] = result!.Value;
        });
        for (var i = 0; i < snapshots.Length; i++)
        {
            var expected = new Detail($"parent-{i}", State.Open, [new Item("child", i)]);
            Assert.Equal(1, snapshots[i].ChildCount);
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web), snapshots[i].Bytes.ToArray());
        }
    }

    [Fact]
    public void Streaming_reuses_provider_scratch_and_returns_independent_ordered_children()
    {
        var query = Query();
        var plan = Prepare(query, Names, stream: true)!;
        Assert.True(plan.CanStream);
        Assert.False(Prepare(query, Names)!.CanStream);
        var empty = plan.Begin();
        Assert.True(empty.TryFinish(default, out var missing));
        Assert.Null(missing);
        var left = plan.Begin();
        var right = plan.Begin();
        object?[] scratch = [1, "hidden", "a", "open", null, null];
        left.Add(scratch);
        right.Add(scratch);
        scratch[4] = scratch[5] = true;
        scratch[1] = "";
        left.Add(scratch);
        scratch[1] = "𐀀";
        scratch[0] = 2;
        left.Add(scratch);
        left.Add(scratch);
        Array.Clear(scratch);
        Assert.True(left.TryFinish(default, out var value));
        Assert.Equal("a", value!.Id);
        Assert.Equal([new Item("𐀀", 2), new Item("", 1)], value.Lines);
        Assert.True(right.TryFinish(default, out var absent));
        Assert.Empty(absent!.Lines);
        Assert.Throws<OperationCanceledException>(() => empty.TryFinish(new(true), out _));
    }

    [Fact]
    public void Rejection_preserves_every_duplicate_before_a_later_conflict()
    {
        var plan = Prepare(Query(), Names, stream: true)!;
        var dto = plan.Begin();
        var json = plan.PrepareJson()!.Begin();
        (string Code, int Quantity)[] input = [("A", 1), ("A", 1), ("B", 2), ("C", 3), ("C", 4)];
        foreach (var (code, quantity) in input)
        {
            object?[] row = [quantity, code, "one", "open", true, true];
            dto.Add(row);
            json.Add(row);
        }
        Assert.False(dto.TryFinish(default, out _));
        Assert.False(json.TryFinish(default, out _));
        foreach (var rows in new[] { dto.FallbackRows, json.FallbackRows })
            Assert.Equal(input, rows.Select(r => ((string)r[1]!, (int)r[0]!)).OrderBy(x => x.Item2));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Nondefault_json_constructor_rules_leave_assembly_to_the_canonical_reader(bool nullable, bool required)
    {
        var query = Query();
        var request = query.CompilationRequest;
        var assembly = request.DefinitionDocument.Definition.Assembly!;
        var graph = request.ShapeDocuments.Single(d => d.Graph.Id == assembly.Shape.GraphId).Graph;
        var options = new JsonSerializerOptions
        {
            RespectNullableAnnotations = nullable,
            RespectRequiredConstructorParameters = required
        };
        Assert.Null(PostgresNestedProjection<Detail?>.Prepare(assembly, graph, Names, Dependencies, stream: true,
            serializerOptions: options));
        var result = query.AssembleResult([Observe([4, "line", "one", "open", true, true])]);
        Assert.Equal(new Item("line", 4), Assert.Single(result!.Lines));
    }

    [Fact]
    public void Streaming_rejects_conflicts_and_reconstructs_the_admitted_prefix_only_on_fallback()
    {
        var query = Query();
        var plan = Prepare(query, Names, stream: true)!;
        var conflict = plan.Begin();
        conflict.Add([1, "a", "one", "open", true, true]);
        conflict.Add([2, "a", "one", "open", true, true]);
        Assert.False(conflict.TryFinish(default, out _));
        Assert.Equal(PostgresProjectionRejection.ConflictingChild, conflict.Rejection);
        Assert.Throws<InvalidOperationException>(() => query.AssembleResult([.. conflict.FallbackRows.Select(Observe)]));
        Assert.False(plan.TryProject(conflict.FallbackRows, default, out _, out var reason));
        Assert.Equal(conflict.Rejection, reason);
        var invalid = plan.Begin();
        invalid.Add([null, null, "one", "open", false, false]);
        invalid.Add([3, "b", "one", "open", true, true]);
        invalid.Add([null, "a", "one", "open", true, false]);
        invalid.Add([4, "c", "one", "open", true, true]);
        Assert.False(invalid.TryFinish(default, out _));
        var prefix = invalid.FallbackRows;
        Assert.Equal(3, prefix.Length);
        Assert.Equal(new Item("b", 3), Assert.Single(query.AssembleResult([Observe(prefix[0])])!.Lines));
        Assert.Throws<InvalidOperationException>(() => query.AssembleResult([.. prefix.Select(Observe)]));
        var changed = plan.Begin();
        changed.Add([1, "a", "one", "open", true, true]);
        changed.Add([1, "b", "two", "open", true, true]);
        Assert.False(changed.TryFinish(default, out _));
        Assert.Throws<InvalidOperationException>(() => query.AssembleResult([.. changed.FallbackRows.Select(Observe)]));
    }
}
