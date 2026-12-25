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
    public void RootedInputsInferRootAndInverseColumnWithoutChangingStorage()
    {
        using var sql = new NpgsqlConnection();
        var relation = ParentPlan();
        var original = PostgresRootedView.ForIndexedSources<ParentRow>(sql, "parents", p => p.Id, 2)
            .Table<ChildRow>("children", c => c.ParentId).Open("test", relation, d => d.Id);
        var inferred = PostgresRootedView.ForIndexedSources<ParentRow>(sql, "parents", 2)
            .Input<ChildRow>("children").Open("test", relation, d => d.Id);
        Assert.Equal(original.Revision, inferred.Revision);
        Assert.Equal(original.DependencyFingerprint, inferred.DependencyFingerprint);
        Assert.Equal(original.SourceLookupInputs, inferred.SourceLookupInputs);
    }

    [Fact]
    public void RootedRegistrationsShareOneNamespaceAndValidateSingleKeys()
    {
        using var sql = new NpgsqlConnection();
        var tables = PostgresRootedView.ForIndexedSources<ParentRow>(sql, "parents", 2)
            .Table<ChildRow>("children", c => c.Id);
        Assert.Throws<ArgumentException>(() => tables.Input<ChildRow>("other"));
        Assert.Throws<ArgumentException>(() => tables.Bind<ChildRow>((_, _, _) => Task.FromResult<ChildRow[]>([])));
        var mismatch = Assert.Throws<ArgumentException>(() => tables.Open("test", ParentPlan(), d => d.Id));
        Assert.Contains("parent_id", mismatch.Message);
    }

    [Fact]
    public void RootedInputProviderReceivesTheRenamedOwnerPropertyAtOpen()
    {
        using var sql = new NpgsqlConnection();
        string? owner = null;
        var tables = PostgresRootedView.ForIndexedSources<Load>(sql, "loads", 2)
            .Input<Stop>("stops", (name, key) =>
            {
                Assert.Equal("stops", name);
                owner = key.Compile()(new Stop("1", "a", "dock", "code"));
                return (_, _, _) => throw new InvalidOperationException("Unexpected read during Open.");
            });
        Assert.Null(owner);
        tables.Open("test", Routes(false, byCode: true), d => d.Id);
        Assert.Equal("code", owner);
    }

    [Fact]
    public void RootedInputsRejectCompetingAndUnusedRegistrationsBeforeReading()
    {
        using var sql = new NpgsqlConnection();
        var tables = PostgresRootedView.ForIndexedSources<ParentRow>(sql, "parents", 2);
        Assert.Throws<ArgumentException>(() => tables.Open("missing", ParentPlan(), d => d.Id));
        tables.Input<ChildRow>("children");
        Assert.Throws<ArgumentException>(() => tables.Table<ChildRow>("duplicate"));
        tables.Input<Stop>("unused");
        Assert.Throws<ArgumentException>(() => tables.Open("bad", ParentPlan(), d => d.Id));
    }

    [Fact]
    public void RootedViewValidatesTableBindingsBeforeReading()
    {
        using var sql = new NpgsqlConnection();
        Assert.Throws<ArgumentException>(() => PostgresRootedView.For<ParentRow>(sql, "parents", new(1, 1, 5))
            .Table<LeftRow>("unused").Open("probe", ParentPlan(), d => d.Id));
        Assert.Throws<ArgumentException>(() => PostgresRootedView.For<ParentRow>(sql, "parents",
            x => x.Id.Trim(), new(1, 1, 5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PostgresRootedView.For<ParentRow>(sql, "parents",
            x => x.Id, new(1, 1, 5, ConcurrentReads: 0)));
    }

    [Fact]
    public void RootedDocumentSlicesSurviveGrowthAndExcludeOversizedBuffersFromReuse()
    {
        var buffer = new PostgresRootedView<ParentRow, ParentDto>.DocumentBuffer();
        var first = new ParentDto("a", "quote \" and Ω", []);
        var large = new ParentDto("b", new string('x', 150_000), []);
        Dictionary<string, ParentDto> bodies = new() { ["a"] = first, ["b"] = large };
        var values = buffer.Encode(["a", "missing", "b", "a"], bodies);
        Assert.False(buffer.CanReuse);
        Assert.Null(values[1]);
        foreach (var index in new[] { 0, 2, 3 })
        {
            var expected = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(index == 2 ? large : first);
            Assert.Equal(expected, values[index]!.Value.ToArray());
        }
    }

    [PostgresFact]
    public async Task RootedDocumentArraysKeepFilteredAnchorsAndAlignedBodies()
    {
        var schema = "aligned_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await using var transaction = await sql.BeginTransactionAsync();
        await new NpgsqlCommand($"create schema {schema}", sql).ExecuteNonQueryAsync();
        var view = PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(3, 3, 10), schema)
            .Table<ChildRow>("children", c => c.ParentId).Open("test", ParentPlan(), d => d.Id);
        var generation = Guid.NewGuid();
        await new NpgsqlCommand($"""
            create table {schema}.cohesive_root_documents(
                scope uuid, root text, body jsonb, primary key(scope, root))
            """, sql).ExecuteNonQueryAsync();
        await using var batch = new NpgsqlBatch(sql);
        var first = view.AddDocuments(batch, generation, ["c", "b", "a"], new()
        {
            ["a"] = new("a", "quoted, Ω", []),
            ["c"] = new("c", null, [])
        }, freshScan: true);
        Assert.NotNull(first);
        Assert.True(first.CanReuse);
        var second = view.AddDocuments(batch, generation, ["c"], new(), freshScan: false);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        view.AddDocuments(batch, generation, [], new(), freshScan: false);
        await batch.ExecuteNonQueryAsync();
        await new NpgsqlCommand("set local client_encoding = 'LATIN1'", sql).ExecuteNonQueryAsync();
        await using var fallback = new NpgsqlBatch(sql);
        Assert.Null(view.AddDocuments(fallback, generation, ["d"], new()
        {
            ["d"] = new("d", "fallback", [])
        }, freshScan: false));
        await fallback.ExecuteNonQueryAsync();
        await new NpgsqlCommand("set local client_encoding = 'UTF8'", sql).ExecuteNonQueryAsync();
        await using var query = new NpgsqlCommand($"""
            select root, body is null, body->>'Label'
            from {schema}.cohesive_root_documents order by root
            """, sql);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("a", reader.GetString(0));
        Assert.Equal("quoted, Ω", reader.GetString(2));
        foreach (var id in new[] { "b", "c" })
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(id, reader.GetString(0));
            Assert.True(reader.GetBoolean(1));
        }
        Assert.True(await reader.ReadAsync());
        Assert.Equal("d", reader.GetString(0));
        Assert.Equal("fallback", reader.GetString(2));
        Assert.False(await reader.ReadAsync());
    }

    [PostgresFact]
    public async Task RootedViewRetriesAfterCancellingAnInFlightDocumentWrite()
    {
        var schema = "cancel_" + Guid.NewGuid().ToString("N");
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
        await using var sql = new NpgsqlConnection(connection);
        await using var blocker = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await blocker.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.parents(label text, id text collate "C" primary key);
                create table {schema}.children(id text primary key, parent_id text, rank int);
                insert into {schema}.parents values('before','a');
                """);
            var view = PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(1, 3, 10), schema)
                .Table<ChildRow>("children", c => c.ParentId).Open("test", ParentPlan(), d => d.Id);
            await view.InitializeAsync();
            await view.BackfillAsync();
            var before = new ParentRow("a", "before");
            var after = new ParentRow("a", "after");
            await view.ApplyAsync(before, before);
            await Execute($"update {schema}.parents set label='after'");
            await using (var transaction = await blocker.BeginTransactionAsync())
            {
                // SHARE permits reads, but holds the document insert after its parameters are bound.
                await new NpgsqlCommand($"lock table {schema}.cohesive_root_documents in share mode", blocker)
                    .ExecuteNonQueryAsync();
                await using var blocked = new NpgsqlCommand("select pg_backend_pid() = any(pg_blocking_pids($1))", blocker);
                blocked.Parameters.AddWithValue(sql.ProcessID);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var write = view.ApplyAsync(before, after, stop.Token);
                while (await blocked.ExecuteScalarAsync(stop.Token) is false)
                {
                    Assert.False(write.IsCompleted);
                    await Task.Delay(10, stop.Token);
                }
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            }
            Assert.Equal("before", (await view.GetAsync("a"))!.Label);
            await view.ApplyAsync(before, after);
            Assert.Equal("after", (await view.GetAsync("a"))!.Label);
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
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
                    select scope,'leaf','shared',root from {schema}.cohesive_root_documents;
                """);
            Assert.Equal(["b"], await faults.TruncateOwnersAsync("probe", "shared", 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => faults.TruncateOwnersAsync("probe", "shared", 1));
            await faults.AdvanceCursorAsync("probe", "a", "b");
            await Assert.ThrowsAsync<InvalidOperationException>(() => faults.AdvanceCursorAsync("probe", "a", "b"));
            await Execute($"update {schema}.cohesive_root_schema set version=4");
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
            PostgresRootedView<ParentRow, ParentDto> Bind(RootedRelation<ParentDto> relation, int limit, string name = "parents") =>
                PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(1, limit, 10), schema)
                    .Table<ChildRow>("children", c => c.ParentId).Open(name, relation, d => d.Id);
            var byId = Bind(plan, 3, "identity_order");
            await byId.InitializeAsync();
            await byId.BackfillAsync();
            Assert.Equal(["a", "x", "z"], (await byId.GetAsync("a"))!.Children.Select(c => c.Id));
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
            await Execute($"update {schema}.children set parent_id='b' where id='x'");
            await view.ApplyAsync(new ChildRow("x", "a", -1), new ChildRow("x", "b", -1));
            Assert.Equal(["a", "z"], (await view.GetAsync("a"))!.Children.Select(c => c.Id));
            Assert.Equal(["x"], (await view.GetAsync("b"))!.Children.Select(c => c.Id));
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

    [PostgresFact]
    public async Task RootedViewOverlapsIndependentBoundReadersWhenRequested()
    {
        var schema = "overlap_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await CreatePairs(sql, schema);
        try
        {
            var roots = RelationQuery.Expression().Rooted<PairRow>(r => r.Id);
            var left = roots.Optional<LeftRow>(r => r.LeftId);
            var right = roots.Optional<RightRow>(r => r.RightId);
            var plan = roots.Project<GroupedPair>().Identity(d => d.Id)
                .Field(d => d.Left, left, t => t.Name)
                .Field(d => d.Right, right, t => t.Name)
                .BuildRelation(new("ParallelPairs"));
            var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            async Task Meet(CancellationToken token)
            {
                if (Interlocked.Increment(ref started) == 2) both.SetResult();
                await both.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            var view = PostgresRootedView.For<PairRow>(sql, "pairs", r => r.Id,
                    new(5, 5, 10, ConcurrentReads: 2), schema)
                .Bind<LeftRow>(async (keys, _, ct) =>
                {
                    await Meet(ct);
                    return [new(keys.Single(), "Left")];
                })
                .Bind<RightRow>(async (keys, _, ct) =>
                {
                    await Meet(ct);
                    return [new(keys.Single(), "Right")];
                })
                .Open("parallel", plan, d => d.Id);
            await view.InitializeAsync();
            Assert.Equal(5, await view.BackfillAsync());
            Assert.Equal(new GroupedPair("a", "Left", "Right"), await view.GetAsync("a"));
        }
        finally
        {
            await new NpgsqlCommand($"drop schema {schema} cascade", sql).ExecuteNonQueryAsync();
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
        var batchedGate = false;
        var builder = new NpgsqlDataSourceBuilder(Environment.GetEnvironmentVariable(ConnectionVariable));
        builder.ConnectionStringBuilder.Pooling = false;
        builder.ConnectionStringBuilder.Enlist = false;
        builder.ConfigureTracing(t => t.ConfigureCommandEnrichmentCallback((_, command) =>
        {
            if (command.CommandText.Contains($"from \"{schema}\".\"pairs\"", StringComparison.Ordinal))
                rootReads.Add(command.CommandText);
        }).ConfigureBatchEnrichmentCallback((_, batch) =>
        {
            var commands = batch.BatchCommands.Cast<NpgsqlBatchCommand>().Select(c => c.CommandText).ToArray();
            if (commands.Length == 2 && commands[0].Contains("pg_advisory_xact_lock")
                && commands[1].Contains("cohesive_root_generations"))
                batchedGate = true;
            else if (commands.Count(c => c.StartsWith("select ", StringComparison.Ordinal)) > 1)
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
        var view = PostgresRootedView.For<PairRow>(sql, "pairs", r => r.Id, new(1, 1, 3, ConcurrentReads: 3), schema)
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
                create table {schema}.changes(op text, lookup text);
                create function {schema}.observe() returns trigger language plpgsql as $$
                begin
                    insert into {schema}.changes values (tg_op,coalesce(new.lookup,old.lookup));
                    return null;
                end $$;
                create trigger observe after insert or delete on {schema}.cohesive_root_dependencies
                    for each row execute function {schema}.observe();
                update {schema}.lefts set name='New' where id='x';
                """);
            Assert.Equal(1, await view.ApplyAsync(new LeftRow("x", "Left"), new LeftRow("x", "New")));
            Assert.True(batchedReads);
            Assert.True(batchedGate);
            Assert.Contains(rootReads, query => query.Contains("any($1)", StringComparison.Ordinal));
            Assert.Equal("New", (await view.GetAsync("b"))!.LeftName);
            Assert.Equal(0L, await new NpgsqlCommand($"select count(*) from {schema}.changes", sql).ExecuteScalarAsync());

            var old = new PairRow("b", "x", "missing");
            await Execute($"update {schema}.pairs set right_id='x' where id='b'");
            await view.ApplyAsync(old, old with { RightId = "x" });
            Assert.Equal("Right", (await view.GetAsync("b"))!.RightName);
            Assert.Equal("DELETE missing,INSERT x", await new NpgsqlCommand(
                $"select string_agg(op || ' ' || lookup, ',' order by op) from {schema}.changes", sql).ExecuteScalarAsync());
            Assert.Equal(0, await view.ApplyAsync<RightRow>(null, new("missing", "Late")));
            Assert.Equal(2, await view.ApplyAsync<RightRow>(null, new("x", "Right")));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
