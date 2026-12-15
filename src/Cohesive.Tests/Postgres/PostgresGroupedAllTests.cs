using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresGroupedAllTests
{
    record Item(int Id, int ZoneId, int Rank, bool Ready);
    record Row(int Id, int Rank);
    record Decision(bool Accepted);
    record Zone(int Id);

    static PostgresPersistenceBindings Mappings(string schema) =>
        PostgresPersistenceBindings.Define(new("test"), db =>
            db.ReadTable<Item>("items", t => t.Identity(r => r.Id, new(ordering: PostgresRelationQueryOrderingCapability.Exact |
                    PostgresRelationQueryOrderingCapability.StableUnique))
                .Column(r => r.Rank, new(ordering: PostgresRelationQueryOrderingCapability.Exact))
                .Column(r => r.Ready, column: "can_ship"), schema));

    sealed record Confirmation(int Id,DateTimeOffset EffectiveAt);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ExactTimestampRowsDistinguishRepeatedCivilTimeAndRejectInfinity()
    {
        var q=RelationQuery.Expression();
        var rows=q.Source<Confirmation>().OrderBy(r=>r.Id).AsOrdered().BuildArrayQuery(new("events"),new("Events"));
        await using var source=NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema="confirmations_"+Guid.NewGuid().ToString("N");
        await using var create=source.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.confirmations(id integer PRIMARY KEY,effective_at timestamptz NOT NULL CONSTRAINT finite_time CHECK (isfinite(effective_at)));
            INSERT INTO {schema}.confirmations VALUES(1,'2026-11-01 01:30:00.123456-07'),(2,'2026-11-01 01:30:00.123456-08');
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            var mappings=PostgresPersistenceBindings.Define(new("test"),db=>db.ReadTable<Confirmation>("confirmations",
                t=>t.Identity(x=>x.Id,new(ordering:PostgresRelationQueryOrderingCapability.Exact |
                    PostgresRelationQueryOrderingCapability.StableUnique))
                    .Column(x=>x.EffectiveAt,new(temporalDomain:new("finite_time","confirmations DDL"))),schema));
            var store=mappings.Bind(source,"test");
            Assert.Throws<NotSupportedException>(()=>store.Query(rows,4,100));
            var reader=store.Query(rows,4,100,PostgresNpgsqlTemporalSemantics.InfinityConversionsDisabledBeforeInitialization);
            var result=await reader.ReadAsync();
            Assert.Equal([DateTimeOffset.Parse("2026-11-01T08:30:00.123456Z"),DateTimeOffset.Parse("2026-11-01T09:30:00.123456Z")],
                result.Select(x=>x.EffectiveAt));
            await store.InTransactionAsync(System.Data.IsolationLevel.RepeatableRead, async tx =>
            {
                var before = await reader.ReadAsync(tx, default);
                await using var advance=source.CreateCommand($"UPDATE {schema}.confirmations SET effective_at = effective_at + interval '1 hour' WHERE id=1");
                await advance.ExecuteNonQueryAsync();
                Assert.Equal(before,await reader.ReadAsync(tx,default));
                return true;
            });
            Assert.Equal(result[0].EffectiveAt.AddHours(1),(await reader.ReadAsync())[0].EffectiveAt);
            await using var invalid=source.CreateCommand($"ALTER TABLE {schema}.confirmations DROP CONSTRAINT finite_time; INSERT INTO {schema}.confirmations VALUES(3,'infinity')");
            await invalid.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidCastException>(()=>reader.ReadAsync());
        }
        finally
        {
            await using var cleanup=source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void RejectsUnsupportedGroupingFunctionsAndMissingSourceMappings()
    {
        var q = RelationQuery.Expression();
        var rows = q.Source<Item>();
        var grouped = rows.GroupBy(r => r.ZoneId);
        Assert.Throws<ArgumentException>(() => grouped.Where(g => g.Any(i => i.Ready)));
        var parameter = q.Parameter<int>("zone");
        var request = rows.Where(r => r.ZoneId == parameter.Value)
            .Select(r => new Row(r.Id, r.Rank)).BuildArrayQuery(new("items"), new("Items"), parameter);
        var empty = PostgresPersistenceBindings.Define(new("test"), _ => { });
        Assert.Throws<InvalidOperationException>(() => empty.Prepare(request));
        var catalog = Mappings("public");
        Assert.Same(catalog.Prepare(request), catalog.Prepare(request));
        Assert.Throws<InvalidOperationException>(() => catalog.ReadTable<Row>("late", t => t.Identity(r => r.Id)));
    }

    [Fact]
    public void ParameterlessCaptureRejectsAnInputDependentQuery()
    {
        var q = RelationQuery.Expression();
        var minimum = q.Parameter<int>("minimum");
        var rows = q.Source<Item>().Where(i => i.Id >= minimum.Value);
        Assert.Throws<ArgumentException>(() => rows.BuildArrayQuery(new("all"), new("All")));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ReadsOrderedRowsWithoutAnInvocationParameter()
    {
        await using var source = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "no_input_" + Guid.NewGuid().ToString("N");
        await using var setup = source.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.items (id int PRIMARY KEY, zone_id int, rank int, can_ship boolean);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var q = RelationQuery.Expression();
            var request = q.Source<Item>().Select(i => new Row(i.Id, i.Rank))
                .OrderBy(i => i.Id).AsOrdered().BuildArrayQuery(new("all"), new("All"));
            Assert.Null(request.InvocationParameter);
            var reader = Mappings(schema).Bind(source, "test").Query(request, 2, 16);
            Assert.Empty(await reader.ReadAsync());
            await using var insert = source.CreateCommand($"INSERT INTO {schema}.items VALUES (7,1,9,true),(2,1,3,false)");
            await insert.ExecuteNonQueryAsync();
            Assert.Equal([new Row(2, 3), new Row(7, 9)], await reader.ReadAsync(CancellationToken.None));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LeftFocusPreservesMatchMultiplicityAndUnmatchedRows()
    {
        await using var source = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "join_focus_" + Guid.NewGuid().ToString("N");
        await using var setup = source.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.items (id int PRIMARY KEY, zone_id int, rank int, can_ship boolean);
            INSERT INTO {schema}.items VALUES (1,1,7,true),(2,1,7,false),(3,2,4,false);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var q = RelationQuery.Expression();
            var minimum = q.Parameter<int>("minimum");
            var left = q.Source<Item>().Where(i => i.Id >= minimum.Value);
            var right = q.Source<Item>().Where(i => i.ZoneId == 1);
            var inner = left.Join(right, (l,r) => l.ZoneId == r.ZoneId).Left;
            var outer = left.LeftJoin(right, (l,r) => l.ZoneId == r.ZoneId).Left;
            var bindings = Mappings(schema).Bind(source, "test");
            var innerRows = bindings.Query(inner.Select(i => new Row(i.Id,i.Rank))
                .BuildArrayQuery(new("inner"), new("Inner"), minimum), 10, 100);
            var outerRows = bindings.Query(outer.Select(i => new Row(i.Id,i.Rank))
                .BuildArrayQuery(new("outer"), new("Outer"), minimum), 10, 100);
            Assert.Equal([2,2], (await innerRows.ReadAsync(2)).Select(i => i.Id).Order());
            Assert.Equal([2,2,3], (await outerRows.ReadAsync(2)).Select(i => i.Id).Order());
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task TypedReaderBindsGroupedOrderedPageAndEnforcesBothBudgets()
    {
        await using var source = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "typed_page_" + Guid.NewGuid().ToString("N");
        await using var setup = source.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.items (id int PRIMARY KEY, zone_id int, rank int, can_ship boolean);
            INSERT INTO {schema}.items VALUES (4,1,2,true),(3,1,2,true),(2,1,8,false),(1,1,9,true);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var q = RelationQuery.Expression();
            var minimum = q.Parameter<int>("minimum");
            var rows = q.Source<Item>().Where(r => r.Id >= minimum.Value)
                .GroupBy(r => new { r.Id, r.Rank }).Where(g => g.All(r => r.Ready))
                .Select(g => new Row(g.Key.Id, g.Key.Rank));
            var page = rows.OrderByDescending(r => r.Rank).ThenBy(r => r.Id).Take(2)
                .BuildArrayQuery(new("ranked"), new("Ranked"), minimum);
            var persistence = Mappings(schema).Bind(source, "test");
            var reader = persistence.Query(page, maximumRows: 2, maximumBytes: 16);
            Assert.Equal([new Row(1, 9), new Row(3, 2)], await reader.ReadAsync(1));
            Assert.Equal([new Row(3, 2), new Row(4, 2)], await reader.ReadAsync(2));
            Assert.Empty(await reader.ReadAsync(5));
            await Assert.ThrowsAsync<PostgresNpgsqlResultRowLimitExceededException>(() => persistence.Query(page, 1, 16).ReadAsync(1));
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => persistence.Query(page, 2, 15).ReadAsync(1));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task MixedGroupsEmptyInputAndOrderedTiesUseTheSameFrozenMapping()
    {
        var schema = "group_all_" + Guid.NewGuid().ToString("N");
        var mappings = Mappings(schema);
        var q = RelationQuery.Expression();
        var limit = q.Parameter<int>("threshold");
        var items = q.Source<Item>().Where(r => r.Id >= limit.Value);
        var page = items.GroupBy(r => new { r.Id, r.Rank })
            .Where(g => g.All(r => r.Ready))
            .Select(g => new Row(g.Key.Id, g.Key.Rank))
            .OrderByDescending(r => r.Rank).ThenBy(r => r.Id).Take(2)
            .BuildArrayQuery(new("by-zone"), new("Zones"), limit);
        var zones = items.GroupBy(r => r.ZoneId)
            .Where(g => g.All(r => r.Ready)).Select(g => new Zone(g.Key))
            .BuildArrayQuery(new("zones"), new("Zones"), limit);
        var all = items.Aggregate<Decision>(g => g.All(r => r.Accepted, r => r.Ready))
            .BuildArrayQuery(new("overall"), new("Overall"), limit);

        await using var db = new NpgsqlConnection(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"));
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await using var setup = db.CreateCommand();
        setup.CommandText = $"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.items (id int PRIMARY KEY, zone_id int, rank int, can_ship boolean);
            INSERT INTO {schema}.items VALUES (1,1,9,true),(2,1,9,false),(3,4,2,true),(4,3,2,true),(5,5,1,true);
            """;
        await setup.ExecuteNonQueryAsync();

        NpgsqlCommand Command(PostgresRelationQueryCompiledArtifact artifact, int threshold)
        {
            var sql = artifact.Bind(new Dictionary<QueryParameterId, ObservationValue>
                { [limit.Id] = ObservationValue.FromInt64(threshold) });
            var cmd = db.CreateCommand();
            cmd.CommandText = sql.Text;
            foreach (var p in sql.Parameters) cmd.Parameters.AddWithValue(p.Value!);
            return cmd;
        }

        await using (var cmd = Command(mappings.Prepare(page), 0))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            var ids = new List<int>();
            while (await reader.ReadAsync()) ids.Add(reader.GetInt32(reader.GetOrdinal("Id")));
            Assert.Equal([1, 3], ids);
        }
        await using (var cmd = Command(mappings.Prepare(zones), 0))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            var ids = new List<int>();
            while (await reader.ReadAsync()) ids.Add(reader.GetInt32(0));
            Assert.Equal([3, 4, 5], ids.Order());
        }
        foreach (var (threshold, expected) in new[] { (0, false), (3, true), (100, true) })
        {
            await using var cmd = Command(mappings.Prepare(all), threshold);
            Assert.Equal(expected, await cmd.ExecuteScalarAsync());
        }
    }
}
