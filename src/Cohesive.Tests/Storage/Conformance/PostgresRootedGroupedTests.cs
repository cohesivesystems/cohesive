using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record GroupedPair(string Id, string? Left, string? Right);

    static PostgresRootedView<PairRow, GroupedPair> Pairs(NpgsqlConnection sql, string schema, bool grouped, int size = 2, bool sourceOnly = false)
    {
        var roots = RelationQuery.Expression().Rooted<PairRow>(r => r.Id);
        var left = roots.Optional<LeftRow>(r => r.LeftId);
        var right = roots.Optional<RightRow>(r => r.RightId);
        var plan = roots.Project<GroupedPair>().Identity(d => d.Id)
            .Field(d => d.Left, left, t => t.Name)
            .Field(d => d.Right, right, t => t.Name)
            .BuildRelation(new("GroupedPairs"));
        var tables = PostgresRootedView.For<PairRow>(sql, "pairs", p => p.Id, new(size, size, size * 2), schema)
            .Table<LeftRow>("lefts", p => p.Id)
            .Table<RightRow>("rights", p => p.Id);
        if (grouped) tables.GroupDependenciesByRoot();
        if (sourceOnly) tables.UseSourceLookups(separateDocuments: true);
        return tables.Open("pairs", plan, d => d.Id);
    }

    static Task CreatePairs(NpgsqlConnection sql, string schema) => new NpgsqlCommand($"""
        create schema {schema};
        create table {schema}.pairs(id text collate "C" primary key, left_id text, right_id text);
        create table {schema}.lefts(id text primary key, name text);
        create table {schema}.rights(id text primary key, name text);
        insert into {schema}.pairs values ('a','é:x','é:x'),('b','é:x',null),('c','é:x',null),
            ('d','é:x',null),('e','é:x',null);
        insert into {schema}.lefts values ('é:x','Left');
        """, sql).ExecuteNonQueryAsync();

    [PostgresFact]
    public async Task RootedViewGroupedPublicationCanSkipContendedAnalysis()
    {
        var schema = "busy_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await CreatePairs(sql, schema);
        try
        {
            var view = Pairs(sql, schema, true);
            await view.InitializeAsync();
            // This lock allows page writes but conflicts with ANALYZE.
            await using var blocker = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
            await blocker.OpenAsync();
            await using var tx = await blocker.BeginTransactionAsync();
            await new NpgsqlCommand($"lock table {schema}.cohesive_root_dependencies in share update exclusive mode",
                blocker, tx).ExecuteNonQueryAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.Equal(5, await view.BackfillAsync(timeout.Token));
            Assert.False(timeout.IsCancellationRequested);
            Assert.Null(await view.PendingBackfillAsync());
            Assert.Equal("Left", (await view.GetAsync("a"))!.Left);
        }
        finally
        {
            await new NpgsqlCommand($"drop schema {schema} cascade", sql).ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task RootedViewGroupedPublicationRefreshesScopeAndUnchangedKeysAvoidTupleLocks()
    {
        var schema = "stats_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task<object?> Scalar(string text) => new NpgsqlCommand(text, sql).ExecuteScalarAsync();
        await CreatePairs(sql, schema);
        try
        {
            var view = Pairs(sql, schema, true);
            await view.InitializeAsync();
            for (var build = 0; build < 2; build++)
            {
                Assert.Equal(5, await view.BackfillAsync());
                // The sole published UUID replaces the prior most common scope.
                Assert.Equal(true, await Scalar($"""
                    select id::text = (most_common_vals::text::uuid[])[1]::text
                    from {schema}.cohesive_root_generations, pg_stats
                    where schemaname='{schema}' and tablename='cohesive_root_dependencies' and attname='scope'
                    """));
            }
            // A missing array must still be inserted. An identical one must not
            // even acquire a row lock (PostgreSQL would set xmax on conflict).
            await Scalar($"delete from {schema}.cohesive_root_dependencies where root='a'");
            await Scalar($"update {schema}.lefts set name='Renamed'");
            Assert.Equal(1, await view.ApplyAsync<PairRow>(null, new("a", "é:x", "é:x")));
            Assert.Equal(5, await view.ApplyAsync<LeftRow>(new("é:x", "Left"), new("é:x", "Renamed")));
            Assert.Equal(5L, await Scalar($"select count(*) from {schema}.cohesive_root_dependencies where xmax='0'"));
            Assert.Equal("Renamed", (await view.GetAsync("e"))!.Left);
        }
        finally
        {
            await Scalar($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewGroupedKeysRespectInputScopeAndLastKeyRemoval()
    {
        var schema = "grouped_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await CreatePairs(sql, schema);
        try
        {
            var view = Pairs(sql, schema, true);
            await view.InitializeAsync();
            Assert.Equal(5, await view.BackfillAsync());
            await Execute($"insert into {schema}.rights values ('é:x','Right')");
            Assert.Equal(1, await view.ApplyAsync<RightRow>(null, new("é:x", "Right")));
            Assert.Equal("Right", (await view.GetAsync("a"))!.Right);
            await Execute($"update {schema}.lefts set name='Moved'");
            Assert.Equal(5, await view.ApplyAsync<LeftRow>(new("é:x", "Left"), new("é:x", "Moved")));
            Assert.Equal("Moved", (await view.GetAsync("e"))!.Left);
            var before = new PairRow("b", "é:x", null);
            var after = before with { LeftId = null };
            await Execute($"update {schema}.pairs set left_id=null where id='b'");
            Assert.Equal(1, await view.ApplyAsync(before, after));
            Assert.Null((await view.GetAsync("b"))!.Left);
            Assert.Equal(4, await view.ApplyAsync<LeftRow>(null, new("é:x", "Moved")));
            await Execute($"delete from {schema}.pairs where id='a'");
            Assert.Equal(1, await view.ApplyAsync<PairRow>(new("a", "é:x", "é:x"), null));
            Assert.Equal(0, await view.ApplyAsync<RightRow>(null, new("é:x", "Right")));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewGroupedReverseLookupPagesSharedKeysWithoutRepeatingRoots()
    {
        var schema = "fanout_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await CreatePairs(sql, schema);
        try
        {
            await Execute($"""
                insert into {schema}.pairs select i::text,'é:x',null from generate_series(1,507) i;
                """);
            var view = Pairs(sql, schema, true, 20);
            await view.InitializeAsync();
            Assert.Equal(512, await view.BackfillAsync());
            await Execute($"update {schema}.lefts set name='Changed'");
            Assert.Equal(512, await view.ApplyAsync<LeftRow>(new("é:x", "Left"), new("é:x", "Changed")));
            await using var count = new NpgsqlCommand($"""
                select count(*) from {schema}.cohesive_root_documents where body->>'Left'='Changed'
                """, sql);
            Assert.Equal(512L, await count.ExecuteScalarAsync());

            // A key change must still refresh both sets, including the previously missing target.
            await Execute($"insert into {schema}.pairs values ('z','new',null)");
            Assert.Equal(1, await view.ApplyAsync<PairRow>(null, new("z", "new", null)));
            await Execute($"update {schema}.lefts set id='new'");
            Assert.Equal(513, await view.ApplyAsync<LeftRow>(new("é:x", "Changed"), new("new", "Changed")));
            Assert.Null((await view.GetAsync("a"))!.Left);
            Assert.Equal("Changed", (await view.GetAsync("z"))!.Left);
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewGroupedMigrationRollsBackAndResumesPendingGeneration()
    {
        var schema = "upgrade_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        Task<object?> Scalar(string text) => new NpgsqlCommand(text, sql).ExecuteScalarAsync();
        await CreatePairs(sql, schema);
        try
        {
            var old = Pairs(sql, schema, false);
            var grouped = Pairs(sql, schema, true);
            await old.InitializeAsync();
            Assert.Equal(5, await old.BackfillAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => grouped.InitializeAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.MigrateDependenciesByRootAsync());
            // Fail the final index creation, after rewriting rows, then verify v3 is still usable.
            await Execute($"create table {schema}.cohesive_root_dependencies_by_key (x int)");
            var failure = await Assert.ThrowsAsync<PostgresException>(() => grouped.MigrateDependenciesByRootAsync());
            Assert.Equal(PostgresErrorCodes.DuplicateTable, failure.SqlState);
            Assert.Equal(3, await Scalar($"select version from {schema}.cohesive_root_schema"));
            Assert.Equal(5, await old.ApplyAsync<LeftRow>(null, new("é:x", "Left")));
            await Execute($"""
                drop table {schema}.cohesive_root_dependencies_by_key;
                alter table {schema}.cohesive_root_dependencies add constraint reject_page check(root <> 'c') not valid;
                """);
            var error = await Assert.ThrowsAsync<PostgresException>(() => old.BackfillAsync());
            Assert.Equal("reject_page", error.ConstraintName);
            var pending = Assert.IsType<Guid>(await old.PendingBackfillAsync());
            await Execute($"""
                alter table {schema}.cohesive_root_dependencies drop constraint reject_page;
                insert into {schema}.rights values ('é:x','Recovered');
                """);
            Assert.Equal(1, await old.ApplyAsync<RightRow>(null, new("é:x", "Recovered")));
            await grouped.MigrateDependenciesByRootAsync();
            await sql.CloseAsync();
            await sql.OpenAsync();
            grouped = Pairs(sql, schema, true);
            await grouped.InitializeAsync();
            await grouped.MigrateDependenciesByRootAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.InitializeAsync());
            Assert.Equal(4, await Scalar($"select version from {schema}.cohesive_root_schema"));
            Assert.Equal(pending, await grouped.PendingBackfillAsync());
            Assert.Equal(1, await grouped.ApplyAsync<RightRow>(null, new("é:x", "Recovered")));
            Assert.Equal(3, await grouped.BackfillAsync());
            Assert.Equal("Recovered", (await grouped.GetAsync("a"))!.Right);
            Assert.Equal(5L, await Scalar($"select count(*) from {schema}.cohesive_root_dependencies"));
            Assert.Equal(0L, await Scalar($"select count(*) from {schema}.cohesive_root_pending"));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
