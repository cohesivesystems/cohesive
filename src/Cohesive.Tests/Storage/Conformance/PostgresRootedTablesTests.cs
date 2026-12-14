using System.Diagnostics;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Testing;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record ParentRow(string Id, string? Label);
    public sealed record ChildRow(string Id, string ParentId, int Rank);
    public sealed record ChildDto(string Id, int Rank);
    public sealed record ParentDto(string Id, string? Label, IReadOnlyList<ChildDto> Children);

    static RootedRelation<ParentDto> ParentPlan(bool ordered = false)
    {
        var branch = RelationQuery.Expression().Rooted<ParentRow>(p => p.Id);
        var children = branch.Children<ChildRow>(c => c.ParentId);
        return branch.Project<ParentDto>().Identity(d => d.Id)
            .Field(d => d.Label, branch.Root, p => p.Label)
            .Collection(d => d.Children, children, c => c.Id, d => d.Id,
                child =>
                {
                    child.Field(d => d.Rank, children, c => c.Rank);
                    if (ordered) child.OrderBy(d => d.Rank);
                })
            .BuildRelation(new("Parents"));
    }

    [Fact]
    public void RootedViewValidatesTableBindingsBeforeReading()
    {
        using var sql = new NpgsqlConnection();
        Assert.Throws<ArgumentException>(() => PostgresRootedView.For<ParentRow>(sql, "parents",
            x => x.Id.Trim(), new(1, 1, 5)));
        Assert.Throws<ArgumentException>(() => PostgresRootedView.For<ParentRow>(sql, "parents",
            x => x.Id, new(1, 1, 5, ConcurrentReads: 2)));
    }

    [PostgresFact]
    public async Task RootedViewTestFaultsRequireMatchingStateAndRejectNoOps()
    {
        var schema = "faults_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            var view = PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(1, 3, 10), schema)
                .Table<ChildRow>("children", c => c.ParentId).Open("probe", ParentPlan(), d => d.Id);
            await view.InitializeAsync();
            var faults = new RootedViewTestFaults(sql, schema);
            await Execute($"""
                insert into {schema}.cohesive_root_generations(id,name,revision,last_root)
                    values(gen_random_uuid(),'probe','test','a'),(gen_random_uuid(),'probe','test',null);
                insert into {schema}.cohesive_root_documents
                    select id,root,null from {schema}.cohesive_root_generations cross join
                    (values ('a'),('b')) roots(root) where last_root is null;
                insert into {schema}.cohesive_root_dependencies
                    select scope,root,array['4:leafshared','4:leafother'] from {schema}.cohesive_root_documents;
                """);
            Assert.Equal(["b"], await faults.TruncateOwnersAsync("probe", "shared", 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => faults.TruncateOwnersAsync("probe", "shared", 1));
            await faults.AdvanceCursorAsync("probe", "a", "b");
            await Assert.ThrowsAsync<InvalidOperationException>(() => faults.AdvanceCursorAsync("probe", "a", "b"));
            await Execute($"update {schema}.cohesive_root_schema set version=5");
            await Assert.ThrowsAsync<NotSupportedException>(() => faults.AdvanceCursorAsync("probe", "b", "c"));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewTypedTablesOrderWithinBudgetAndRefreshAfterOverflow()
    {
        var schema = "paged_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.parents(label text, id text collate "C" primary key);
                create table {schema}.children(id text primary key, parent_id text, rank int);
                insert into {schema}.parents values(null,'a'),('empty','b');
                insert into {schema}.children values('a','a',9),('z','a',-1),('x','a',-1);
                """);
            var plan = ParentPlan();
            var ordered = ParentPlan(ordered: true);
            PostgresRootedView<ParentRow, ParentDto> Bind(RootedRelation<ParentDto> relation, int limit) =>
                PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(1, limit, 10), schema)
                    .Table<ChildRow>("children", c => c.ParentId).Open("parents", relation, d => d.Id);
            var tooSmall = Bind(ordered, 2);
            await tooSmall.InitializeAsync();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => tooSmall.BackfillAsync());
            Assert.Contains("source row limit", failure.Message);
            var view = Bind(ordered, 3);
            Assert.NotEqual(Bind(plan, 3).Revision, view.Revision);
            await view.BackfillAsync();
            var a = await view.GetAsync("a");
            Assert.Null(a!.Label);
            Assert.Equal(["x", "z", "a"], a.Children.Select(c => c.Id));
            Assert.Empty((await view.GetAsync("b"))!.Children);
            await Execute($"update {schema}.children set rank=-2 where id='a'");
            await view.ApplyAsync(new ChildRow("a", "a", 9), new ChildRow("a", "a", -2));
            Assert.Equal(["a", "x", "z"], (await view.GetAsync("a"))!.Children.Select(c => c.Id));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    public sealed record PairRow(string Id, string? LeftId, string? RightId);
    public sealed record LeftRow(string Id, string Name);
    public sealed record RightRow(string Id, string Name);
    public sealed record PairDto(string Id, string? LeftName, string? RightName, IReadOnlyList<ChildDto> Children);

    public sealed record OptionalDto(string Id, string? LeftName);

    [PostgresFact]
    public async Task RootedViewClearsLastLookupAndTracksLateReattachment()
    {
        var schema = "optional_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var branch = RelationQuery.Expression().Rooted<PairRow>(p => p.Id);
        var left = branch.Optional<LeftRow>(p => p.LeftId);
        var plan = branch.Project<OptionalDto>().Identity(d => d.Id)
            .Field(d => d.LeftName, left, l => l.Name).BuildRelation(new("Optional"));
        var view = PostgresRootedView.For<PairRow>(sql, "pairs", p => p.Id, new(2, 2, 2), schema)
            .Table<LeftRow>("lefts", l => l.Id).Open("optional", plan, d => d.Id);
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.pairs(id text collate "C" primary key, left_id text, right_id text);
                create table {schema}.lefts(id text primary key, name text);
                insert into {schema}.pairs values ('A','é:1',null), ('a',null,null);
                """);
            await view.InitializeAsync();
            Assert.Equal(2, await view.BackfillAsync());
            var attached = new PairRow("A", "é:1", null);
            var detached = attached with { LeftId = null };
            await Execute($"update {schema}.pairs set left_id=null where id='A'");
            await view.ApplyAsync(attached, detached);
            var late = new LeftRow("é:1", "Late");
            await Execute($"insert into {schema}.lefts values ('é:1','Late')");
            Assert.Equal(0, await view.ApplyAsync<LeftRow>(null, late));
            await Execute($"update {schema}.pairs set left_id='é:1' where id='A'");
            await view.ApplyAsync(detached, attached);
            Assert.Equal(1, await view.ApplyAsync<LeftRow>(null, late));
            Assert.Equal("Late", (await view.GetAsync("A"))!.LeftName);
            Assert.Null((await view.GetAsync("a"))!.LeftName);
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewBatchesReadyTablesAndRetainsUnchangedDependencies()
    {
        var schema = "pairs_" + Guid.NewGuid().ToString("N");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        List<string> rootReads = [];
        var batchedReads = false;
        var builder = new NpgsqlDataSourceBuilder(Environment.GetEnvironmentVariable(ConnectionVariable));
        builder.ConnectionStringBuilder.Pooling = false;
        builder.ConnectionStringBuilder.Enlist = false;
        builder.ConfigureTracing(t => t.ConfigureCommandEnrichmentCallback((_, command) =>
        {
            if (command.CommandText.Contains($"from \"{schema}\".\"pairs\"", StringComparison.Ordinal))
                rootReads.Add(command.CommandText);
        }).ConfigureBatchEnrichmentCallback((_, batch) =>
        {
            if (batch.BatchCommands.Cast<NpgsqlBatchCommand>().Count(c => c.CommandText.StartsWith("select ", StringComparison.Ordinal)) > 1)
                batchedReads = true;
        }));
        await using var data = builder.Build();
        await using var sql = await data.OpenConnectionAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var branch = RelationQuery.Expression().Rooted<PairRow>(r => r.Id);
        var left = branch.Optional<LeftRow>(r => r.LeftId);
        var right = branch.Optional<RightRow>(r => r.RightId);
        var children = branch.Children<ChildRow>(c => c.ParentId);
        var plan = branch.Project<PairDto>().Identity(d => d.Id)
            .Field(d => d.LeftName, left, l => l.Name)
            .Field(d => d.RightName, right, r => r.Name)
            .Collection(d => d.Children, children, c => c.Id, c => c.Id,
                item => item.Field(c => c.Rank, children, c => c.Rank))
            .BuildRelation(new("Pairs"));
        var view = PostgresRootedView.For<PairRow>(sql, "pairs", r => r.Id, new(1, 1, 3), schema)
            .Table<LeftRow>("lefts", r => r.Id)
            .Table<RightRow>("rights", r => r.Id)
            .Table<ChildRow>("children", r => r.ParentId)
            .Open("pairs", plan, d => d.Id, data);
        await Execute($"create schema {schema}");
        try
        {
            // No left keys on page one. Page two has a missing right row before the
            // overflowing final result. Neither case may shift later result sets.
            await Execute($"""
                create table {schema}.pairs(left_id text, id text collate "C" primary key, right_id text);
                create table {schema}.lefts(id text primary key, name text);
                create table {schema}.rights(id text primary key, name text);
                create table {schema}.children(id text primary key, parent_id text, rank int);
                insert into {schema}.pairs(id,left_id,right_id) values ('a',null,'x'),('b','x','missing');
                insert into {schema}.lefts values ('x','Left');
                insert into {schema}.rights values ('x','Right');
                insert into {schema}.children values ('1','b',1),('2','b',2);
                """);
            await view.InitializeAsync();
            var overflow = await Assert.ThrowsAsync<InvalidOperationException>(() => view.BackfillAsync());
            Assert.Contains("source row limit", overflow.Message);
            await Execute($"delete from {schema}.children where id='2'");
            Assert.Equal(1, await view.BackfillAsync());
            // The cursor comes from the second physical column. Scans must not
            // reread their own page by key, including after a failed page.
            Assert.NotEmpty(rootReads);
            Assert.All(rootReads, query => Assert.Contains("order by", query));
            rootReads.Clear();
            var a = await view.GetAsync("a");
            Assert.Null(a!.LeftName);
            Assert.Equal("Right", a.RightName);
            var b = await view.GetAsync("b");
            Assert.Equal("Left", b!.LeftName);
            Assert.Null(b.RightName);
            Assert.Equal("1", Assert.Single(b.Children).Id);

            await Execute($"""
                create table {schema}.changes(op text);
                create function {schema}.observe() returns trigger language plpgsql as $$
                begin
                    insert into {schema}.changes values (tg_op);
                    return null;
                end $$;
                create trigger observe after insert or update or delete on {schema}.cohesive_root_dependencies
                    for each row execute function {schema}.observe();
                update {schema}.lefts set name='New' where id='x';
                """);
            Assert.Equal(1, await view.ApplyAsync(new LeftRow("x", "Left"), new LeftRow("x", "New")));
            Assert.True(batchedReads);
            Assert.Contains(rootReads, query => query.Contains("any($1)", StringComparison.Ordinal));
            Assert.Equal("New", (await view.GetAsync("b"))!.LeftName);
            Assert.Equal(0L, await new NpgsqlCommand($"select count(*) from {schema}.changes", sql).ExecuteScalarAsync());

            var old = new PairRow("b", "x", "missing");
            await Execute($"update {schema}.pairs set right_id='x' where id='b'");
            await view.ApplyAsync(old, old with { RightId = "x" });
            Assert.Equal("Right", (await view.GetAsync("b"))!.RightName);
            Assert.Equal("UPDATE", await new NpgsqlCommand(
                $"select string_agg(op, ',') from {schema}.changes", sql).ExecuteScalarAsync());
            Assert.Equal(0, await view.ApplyAsync<RightRow>(null, new("missing", "Late")));
            Assert.Equal(2, await view.ApplyAsync<RightRow>(null, new("x", "Right")));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
