using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Npgsql;
using System.Text.Json.Serialization;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Load(string Id);
    public sealed record Stop(string Id, [property: JsonPropertyName("load_id")] string LoadId,
        string Name, [property: JsonPropertyName("owner_code")] string Code);
    public sealed record Item(string Id, string Label);
    public sealed record Route(string Id, IReadOnlyList<Item> Stops);

    static RootedRelation<Route> Routes(bool useCode, bool byCode = false)
    {
        var author = RelationQuery.Expression();
        var loads = author.Source<Load>();
        var stops = author.TraverseInverse(loads.Node, loads.Binding,
            byCode ? author.Relationship<Stop, Load>(s => s.Code, id: new("Stop.Code"))
                : author.Relationship<Stop, Load>(s => s.LoadId, id: new("Stop.Load")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        return author.SingleOrDefault<Route>().From(stops, loads, l => l.Id)
            .Identity(r => r.Id)
            .Collection(r => r.Stops, stops, s => s.Id, i => i.Id, child =>
            {
                if (useCode)
                    child.Field(i => i.Label, stops, s => s.Code);
                else
                    child.Field(i => i.Label, stops, s => s.Name);
            }).BuildRelation(new("Route"));
    }

    [Fact]
    public void RootedViewOwnerMovesUseSerializedFieldNamesForBothRevisions()
    {
        var live = Routes(false);
        var alternate = Routes(false, byCode: true);
        var candidatePath = alternate.Plan.InputContract.Traversals.Single().Definition.SourceReference;
        Assert.True(candidatePath.TryGetDirectFieldName(out var field));
        Assert.Equal("owner_code", field);
        var before = new Stop("1", "a", "Dock", "x");
        var after = before with { LoadId = "b", Code = "y" };
        Assert.Equal(["a", "b"], live.ChangeKeys(before, after));
        Assert.Equal(["x", "y"], live.LookupKeys(before, after, candidatePath));
        Assert.Equal(["x", "y"], alternate.ChangeKeys(before, after));
    }

    [Fact]
    public void RootedViewDependencyFingerprintSeparatesRoutesAndRootKeysFromProjectionChanges()
    {
        using var sql = new NpgsqlConnection();
        PostgresRootedView<Load, Route> Bind(RootedRelation<Route> relation, string key = "id") =>
            new(sql, "routes", relation, new RootedPageSources(), "loads", key, row => new(row.GetString(0)),
                route => route.Id, new(1, 3, 5));

        var baseline = Bind(Routes(false));
        var projection = Bind(Routes(true));
        Assert.NotEqual(baseline.Revision, projection.Revision);
        Assert.Equal(baseline.DependencyFingerprint, projection.DependencyFingerprint);
        Assert.NotEqual(baseline.DependencyFingerprint, Bind(Routes(false, byCode: true)).DependencyFingerprint);
        Assert.NotEqual(baseline.DependencyFingerprint, Bind(Routes(false), key: "alternate_id").DependencyFingerprint);
    }

    [Fact]
    public void RootedViewDeclaresOneDeliveryContractBeforeOpening()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RootedChangeSource.Ordered(0));
        using var sql = new NpgsqlConnection();
        var tables = PostgresRootedView.For<Load>(sql, "loads", l => l.Id, new(4, 10, 20))
            .ChangesFrom(RootedChangeSource.Ordered(2));
        Assert.Throws<InvalidOperationException>(() => tables.ChangesFrom(RootedChangeSource.Invalidations));
    }

    [PostgresFact]
    public async Task RootedViewEvictsOnlyCommittedLeastRecentlyUsedRoots()
    {
        var schema = "lru_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        var rows = new[] { "a", "b", "c" }.ToDictionary(id => id, id => new Stop(id, id, "Initial", "D"));
        var reads = new List<string>();
        var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
        {
            reads.AddRange(keys);
            return Task.FromResult(keys.Select(k => rows[k]).ToArray());
        });
        var view = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), sources,
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(3, 10, 10), schema)
            { ChangeSource = RootedChangeSource.Ordered(2) };
        async Task Exec(string statement)
        {
            await using var command = new NpgsqlCommand(statement, sql);
            await command.ExecuteNonQueryAsync();
        }
        async Task Rename(string id, string name)
        {
            var old = rows[id];
            var updated = rows[id] = old with { Name = name };
            Assert.Equal(1, await view.ApplyAsync(old, updated));
            Assert.Equal(name, Assert.Single((await view.GetAsync(id))!.Stops).Label);
            Assert.InRange(view.CacheStatistics.Roots, 1, 2);
        }

        await Exec($"""
            create schema {schema};
            create table {schema}.loads(id text collate "C" primary key);
            insert into {schema}.loads values ('a'), ('b'), ('c');
            """);
        try
        {
            await view.InitializeAsync();
            await view.BackfillAsync();
            reads.Clear();
            await Rename("a", "A1");
            await Rename("b", "B1");
            await Rename("a", "A2");
            Assert.Equal(["a", "b"], reads);
            var stats = view.CacheStatistics;
            await Exec($"alter table {schema}.cohesive_root_documents add constraint guard check (body::text not like '%Bad%')");
            var before = rows["b"];
            await Assert.ThrowsAsync<PostgresException>(() => Rename("b", "Bad"));
            Assert.Equal(stats, view.CacheStatistics);
            rows["b"] = before;
            await Rename("c", "C1");
            await Rename("a", "A3");
            await Rename("b", "B2");
            Assert.Equal(["a", "b", "c", "b"], reads);
            Assert.Equal(new RootedCacheStatistics(2, 2, 4, 2), view.CacheStatistics);
            await view.BackfillAsync();
            await Rename("a", "A4");
            Assert.Equal(new RootedCacheStatistics(1, 2, 5, 2), view.CacheStatistics);
        }
        finally
        {
            await Exec($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task OrderedRootedEditsReacquireAfterRollbackCompetingWritesRestartAndCutover()
    {
        var schema = "ordered_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await using var other = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await other.OpenAsync();
        var current = new Stop("1", "a", "Origin", "D");
        var sibling = new Stop("2", "a", "Other", "E");
        int reads = 0;
        PostgresRootedView<Load, Route> Bind(NpgsqlConnection connection) =>
            new(connection, "routes", Routes(false), new RootedPageSources().Bind<Stop>((_, _) =>
            {
                reads++;
                return Task.FromResult(new[] { current, sibling });
            }), "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema);

        async Task Exec(string text)
        {
            await using var command = new NpgsqlCommand(text, sql);
            await command.ExecuteNonQueryAsync();
        }
        await Exec($"""
            create schema {schema};
            create table {schema}.loads(id text collate "C" primary key);
            insert into {schema}.loads values ('a');
            """);
        try
        {
            var view = Bind(sql);
            var peer = Bind(other);
            await view.InitializeAsync();
            await view.BackfillAsync();
            async Task Rename(string name, bool warm)
            {
                var previous = current;
                current = previous with { Name = name };
                int prior = reads;
                Assert.Equal(1, await view.ApplyOrderedAsync(previous, current));
                Assert.Equal(warm, reads == prior);
                var row = await peer.GetAsync("a");
                Assert.Equal([name, sibling.Name], row!.Stops.Select(s => s.Label).ToArray());
            }

            await Rename("Cold", false);
            await Rename("Warm", true);
            await Exec($"alter table {schema}.cohesive_root_documents add constraint guard check (body::text not like '%Rejected%')");
            var old = current;
            current = old with { Name = "Rejected" };
            await Assert.ThrowsAsync<PostgresException>(() => view.ApplyOrderedAsync(old, current));
            Assert.Equal("Warm", (await peer.GetAsync("a"))!.Stops[0].Label);
            await Exec($"alter table {schema}.cohesive_root_documents drop constraint guard");
            int prior = reads;
            await view.ApplyOrderedAsync(old, current);
            Assert.Equal(prior, reads);
            Assert.Equal("Rejected", (await peer.GetAsync("a"))!.Stops[0].Label);

            var previousSibling = sibling;
            sibling = sibling with { Name = "Concurrent" };
            await peer.ApplyAsync(previousSibling, sibling);
            await Rename("After peer", false);
            await Rename("Same generation", true);
            await peer.BackfillAsync();
            await Rename("New generation", false);
            view = Bind(sql);
            await Rename("Restarted", false);
            await Rename("Final", true);
        }
        finally
        {
            await Exec($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewRefreshParticipatesInCallerRollbackAndCommit()
    {
        var schema = "rooted_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        var original = new Stop("1", "a", "Dock", "D");
        var current = original;
        var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
            Task.FromResult(keys.Contains(current.LoadId) ? new[] { current } : Array.Empty<Stop>()));
        var view = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), sources,
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema);
        await using var setup = new NpgsqlCommand($"""
            create schema {schema};
            create table {schema}.loads(id text collate "C" primary key);
            insert into {schema}.loads values ('a');
            """, sql);
        await setup.ExecuteNonQueryAsync();
        try
        {
            await view.InitializeAsync();
            await view.BackfillAsync();
            current = original with { Name = "Renamed" };
            await using (var tx = await sql.BeginTransactionAsync())
            {
                Assert.Equal(1, await view.ApplyInTransactionAsync(tx, original, current));
                Assert.Equal("Renamed", await Label());
                await tx.RollbackAsync();
            }
            Assert.Equal("Dock", await Label());
            await using (var tx = await sql.BeginTransactionAsync())
            {
                Assert.Equal(1, await view.ApplyInTransactionAsync(tx, original, current));
                await tx.CommitAsync();
            }
            Assert.Equal("Renamed", await Label());
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"drop schema {schema} cascade", sql);
            await cleanup.ExecuteNonQueryAsync();
        }

        async Task<string> Label() => Assert.Single((await view.GetAsync("a"))!.Stops).Label;
    }

    [PostgresFact]
    public async Task RootedViewBatchValidatesEachPairAndRollsBackEarlierPages()
    {
        var schema = "batch_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var first = new Stop("1", "a", "First", "x");
        var second = new Stop("2", "b", "Second", "y");
        Stop[] rows = [first, second];
        var fail = false;
        var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
        {
            if (fail && keys.Contains("b")) throw new InvalidDataException("Second page");
            return Task.FromResult(rows.Where(s => keys.Contains(s.LoadId)).ToArray());
        });
        var view = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), sources,
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema);
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.loads(id text collate "C" primary key);
                insert into {schema}.loads values ('a'),('b'),('c');
                """);
            await view.InitializeAsync();
            await view.BackfillAsync();
            var via = first with { LoadId = "b" };
            var last = first with { LoadId = "c" };
            rows = [last, second with { Name = "Updated" }];
            (Stop? Before, Stop? After)[] batch = [(first, via), (via, last), (second, rows[1])];
            await Assert.ThrowsAsync<ArgumentException>(() => view.ApplyBatchAsync<Stop>([]));
            await Assert.ThrowsAsync<ArgumentException>(() => view.ApplyBatchAsync<Stop>([(first, via), (null, null)]));
            // Duplicated owner keys cannot short-circuit validation of a later image.
            await Assert.ThrowsAsync<ArgumentException>(() => view.ApplyBatchAsync<Stop>(
                [(first, first), (first, first with { LoadId = " " })]));
            await Assert.ThrowsAsync<ArgumentException>(() => view.ApplyBatchAsync<Stop>(
                [(first, first), (first, first with { Name = null! })]));
            fail = true;
            await Assert.ThrowsAsync<InvalidDataException>(() => view.ApplyBatchAsync(batch));
            fail = false;
            Assert.Equal("First", Assert.Single((await view.GetAsync("a"))!.Stops).Label);
            await using (var tx = await sql.BeginTransactionAsync())
            {
                Assert.Equal(3, await view.ApplyBatchInTransactionAsync(tx, batch));
                Assert.Empty((await view.GetAsync("a"))!.Stops);
                await tx.RollbackAsync();
            }
            Assert.Equal("First", Assert.Single((await view.GetAsync("a"))!.Stops).Label);
            Assert.Equal(3, await view.ApplyBatchAsync(batch));
            Assert.Empty((await view.GetAsync("a"))!.Stops);
            Assert.Equal("Updated", Assert.Single((await view.GetAsync("b"))!.Stops).Label);
            Assert.Equal("First", Assert.Single((await view.GetAsync("c"))!.Stops).Label);

            await Execute($"delete from {schema}.loads where id in ('b','c')");
            Assert.Equal(2, await view.ApplyBatchAsync<Load>([(new("b"), null), (new("c"), null), (new("b"), null)]));
            Assert.Null(await view.GetAsync("b"));
            Assert.Null(await view.GetAsync("c"));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewRejectsForeignOrSnapshotTransactionsBeforeReading()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        await using var sql = new NpgsqlConnection(connectionString);
        await using var other = new NpgsqlConnection(connectionString);
        await sql.OpenAsync();
        await other.OpenAsync();
        var view = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), new RootedPageSources(),
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5));
        await using var foreign = await other.BeginTransactionAsync();
        await using var snapshot = await sql.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        foreach (var tx in new[] { foreign, snapshot })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                view.ApplyInTransactionAsync(tx, null, new Load("a")));
            Assert.Equal("transaction", error.ParamName);
            await tx.RollbackAsync();
        }
    }

    [PostgresFact]
    public async Task RootedViewPublishesOnlyCompleteRevisionsAndResumesAfterRollback()
    {
        var schema = "rooted_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        var stop = new Stop("1", "a", "Dock", "D");
        var legacyWriter = false;
        var sources = new RootedPageSources().Bind<Stop>(async (keys, _) =>
        {
            if (legacyWriter && keys.Contains("a"))
                await Execute($"update {schema}.cohesive_root_pending set receipt=default");
            return keys.Contains(stop.LoadId) ? [stop] : [];
        });
        PostgresRootedView<Load, Route> Bind(RootedRelation<Route> relation) =>
            new(sql, "routes", relation, sources, "loads", "id", row => new Load(row.GetString(0)),
                route => route.Id, new(1, 3, 5), schema, maxReplayRounds: 1);
        async Task Execute(string text)
        {
            await using var command = new NpgsqlCommand(text, sql);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string text)
        {
            await using var command = new NpgsqlCommand(text, sql);
            return await command.ExecuteScalarAsync();
        }

        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.loads(id text collate "C" primary key);
                insert into {schema}.loads values ('a'),('b');
                """);
            var old = Bind(Routes(false));
            await old.InitializeAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.ApplyAsync(null, stop));
            Assert.Equal(2, await old.BackfillAsync());
            Assert.Null(await old.GetAsync("absent"));
            // Simulate a stopped v1 installation with a published generation.
            await Execute($"""
                drop table {schema}.cohesive_root_pending;
                alter table {schema}.cohesive_root_generations drop column lookup_routes;
                update {schema}.cohesive_root_schema set version=1
                """);
            var next = Routes(true);
            var current = Bind(next);
            await current.InitializeAsync();
            Assert.Equal(3, await Scalar($"select version from {schema}.cohesive_root_schema"));
            Assert.NotNull(await old.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.GetAsync("a"));
            await Assert.ThrowsAsync<RootedViewRevisionChangedException>(() => current.ApplyAsync(null, stop));

            // Reject the second page after its document insert. Only the first checkpoint may survive.
            await Execute($"""
                alter table {schema}.cohesive_root_dependencies
                add constraint fail_page check (root <> 'b') not valid
                """);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => current.BackfillAsync());
            Assert.Equal("fail_page", failure.ConstraintName);
            Assert.Equal("a", await Scalar($"select last_root from {schema}.cohesive_root_generations where last_root is not null"));
            Assert.Equal(3L, await Scalar($"select count(*) from {schema}.cohesive_root_documents"));
            Assert.Equal("Dock", Assert.Single((await old.GetAsync("a"))!.Stops).Label);
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.GetAsync("a"));
            stop = stop with { Name = "Updated", Code = "U" };
            Assert.Equal(1, await old.ApplyAsync(null, stop));
            Assert.Equal("Updated", Assert.Single((await old.GetAsync("a"))!.Stops).Label);
            Assert.Equal(1L, await Scalar($"select count(*) from {schema}.cohesive_root_pending"));
            // A legacy receipt cannot be translated without the original change images.
            // Force the unlocked repair path to pick up the already-scanned root.
            await Execute($"update {schema}.cohesive_root_pending set route='legacy-owner'");
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.BackfillAsync());
            await sql.CloseAsync();
            await sql.OpenAsync();
            await Execute($"alter table {schema}.cohesive_root_dependencies drop constraint fail_page");
            current = Bind(Routes(true));
            // A v2 writer replaces the legacy receipt during the unlocked repair scan.
            legacyWriter = true;
            var blocked = await Assert.ThrowsAsync<RootedViewLegacyWriterException>(() => current.BackfillAsync());
            Assert.Equal("routes", blocked.ViewName);
            Assert.Equal(blocked.Generation, await current.PendingBackfillAsync());
            Assert.Equal("Updated", Assert.Single((await old.GetAsync("a"))!.Stops).Label);
            legacyWriter = false;
            Assert.Equal(0, await current.BackfillAsync());
            Assert.Equal("U", Assert.Single((await current.GetAsync("a"))!.Stops).Label);
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.GetAsync("a"));
            Assert.Equal(1L, await Scalar($"select count(*) from {schema}.cohesive_root_generations"));
            Assert.Equal(0L, await Scalar($"select count(*) from {schema}.cohesive_root_pending"));
            Assert.Equal(2L, await Scalar($"select count(*) from {schema}.cohesive_root_dependencies"));
            Assert.Equal(next.Plan.InputContract.Traversals.Single().Input.Id.Value,
                await Scalar($"select distinct input_id from {schema}.cohesive_root_dependencies"));

            var before = stop;
            stop = stop with { LoadId = "b" };
            Assert.Equal(2, await current.ApplyAsync(before, stop));
            Assert.Empty((await current.GetAsync("a"))!.Stops);
            Assert.Equal("U", Assert.Single((await current.GetAsync("b"))!.Stops).Label);
            await Execute($"delete from {schema}.loads where id='b'");
            Assert.Equal(1, await current.ApplyAsync(new Load("b"), null));
            Assert.Null(await current.GetAsync("b"));
            Assert.Equal(0, await current.ApplyAsync(stop, null));
            await Execute($"delete from {schema}.loads");
            Assert.Equal(0, await current.BackfillAsync());
            Assert.Null(await current.GetAsync("a"));
            Assert.Equal(0L, await Scalar($"select count(*) from {schema}.cohesive_root_documents"));
            await Execute($"update {schema}.cohesive_root_schema set version=999");
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.InitializeAsync());
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public Task RootedViewFencesConcurrentWorkersAndCatchesChangesDuringScanAndReplay() =>
        VerifyConcurrentRefresh(ordered: false);

    [PostgresFact]
    public Task RootedViewReplaysWarmOrderedPatchesAtCutover() =>
        VerifyConcurrentRefresh(ordered: true);

    static async Task VerifyConcurrentRefresh(bool ordered)
    {
        var schema = "rooted_" + Guid.NewGuid().ToString("N");
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
        await using var sql = new NpgsqlConnection(connection);
        await using var worker = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await worker.OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new Stop("1", "a", "Dock", "D");
        var pause = false;
        bool requirePatch = false;

        PostgresRootedView<Load, Route> Bind(NpgsqlConnection session, bool building)
        {
            var sources = new RootedPageSources().Bind<Stop>(async (keys, token) =>
            {
                if (!building && requirePatch)
                    throw new InvalidOperationException("Warm ordered update unexpectedly reacquired stops.");
                var snapshot = stop;
                if (pause && building && keys.Contains("b"))
                {
                    scan.TrySetResult();
                    await scanned.Task.WaitAsync(token);
                }
                if (pause && building && keys.Contains("a") && scanned.Task.IsCompleted && !replay.Task.IsCompleted)
                {
                    replay.TrySetResult();
                    await replayed.Task.WaitAsync(token);
                }
                return keys.Contains(snapshot.LoadId) ? [snapshot] : [];
            });
            return new(session, "routes", Routes(building), sources, "loads", "id", row => new Load(row.GetString(0)),
                route => route.Id, new(1, 3, 5), schema);
        }
        async Task Execute(string text)
        {
            await using var command = new NpgsqlCommand(text, sql);
            await command.ExecuteNonQueryAsync();
        }

        await Execute($"create schema {schema}");
        Task<long>? rebuild = null;
        try
        {
            await Execute($"""
                create table {schema}.loads(id text collate "C" primary key);
                insert into {schema}.loads values ('a'),('b');
                """);
            var live = Bind(sql, false);
            var candidate = Bind(worker, true);
            await live.InitializeAsync(ct);
            await live.BackfillAsync(ct);

            // Leave an interrupted build of another revision, then recover via the rolled-back binding.
            await Execute($"alter table {schema}.cohesive_root_dependencies add constraint reject_page check(root <> 'b') not valid");
            await Assert.ThrowsAsync<PostgresException>(() => candidate.BackfillAsync(ct));
            var stale = Assert.IsType<Guid>(await live.PendingBackfillAsync(ct));
            await Execute($"alter table {schema}.cohesive_root_dependencies drop constraint reject_page");
            Assert.True(await live.AbortBackfillAsync(stale, ct));
            Assert.False(await live.AbortBackfillAsync(stale, ct));
            Assert.Null(await live.PendingBackfillAsync(ct));
            Assert.NotNull(await live.GetAsync("a", ct));

            pause = true;
            rebuild = candidate.BackfillAsync(ct);
            await scan.Task.WaitAsync(ct);
            var active = Assert.IsType<Guid>(await live.PendingBackfillAsync(ct));
            Assert.NotEqual(stale, active);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.BackfillAsync(ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Bind(sql, true).BackfillAsync(ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => live.AbortBackfillAsync(active, ct));

            var before = stop;
            stop = stop with { Name = "Changed", Code = "C" };
            Assert.Equal(1, ordered ? await live.ApplyOrderedAsync(before, stop, ct)
                : await live.ApplyAsync(before, stop, ct));
            Assert.Equal("Changed", Assert.Single((await live.GetAsync("a", ct))!.Stops).Label);
            // A root behind the cursor would never appear in the remaining scan.
            await Execute($"insert into {schema}.loads values ('0')");
            Assert.Equal(1, await live.ApplyAsync(null, new Load("0"), ct));
            scanned.SetResult();
            await replay.Task.WaitAsync(ct);
            // The private build has already captured its replay input. A second
            // receipt must survive even when the published view needs no read.
            requirePatch = ordered;
            before = stop;
            stop = stop with { Name = "Latest", Code = "L" };
            Assert.Equal(1, ordered ? await live.ApplyOrderedAsync(before, stop, ct)
                : await live.ApplyAsync(before, stop, ct));
            Assert.Equal("Latest", Assert.Single((await live.GetAsync("a", ct))!.Stops).Label);
            replayed.SetResult();
            Assert.Equal(2, await rebuild);
            Assert.Equal("L", Assert.Single((await candidate.GetAsync("a", ct))!.Stops).Label);
            Assert.NotNull(await candidate.GetAsync("0", ct));
            Assert.False(await live.AbortBackfillAsync(active, ct));
            Assert.Null(await candidate.PendingBackfillAsync(ct));
        }
        finally
        {
            await timeout.CancelAsync();
            if (rebuild is not null)
                await Task.WhenAny(rebuild, Task.Delay(TimeSpan.FromSeconds(5)));
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task RootedViewDrainsChangedRoutesAtCutoverWhileWritersWait()
    {
        var schema = "replay_" + Guid.NewGuid().ToString("N");
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
        await using var sql = new NpgsqlConnection(connection);
        await using var worker = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await worker.OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var setup = new NpgsqlCommand($"""
            create schema {schema};
            create table {schema}.loads(id text collate "C" primary key);
            insert into {schema}.loads values ('a'),('b'),('unrelated');
            """, sql);
        await setup.ExecuteNonQueryAsync(ct);
        try
        {
            Stop[] stops = [new("1", "a", "First", "b"), new("2", "a", "Second", "a")];
            var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
                Task.FromResult(stops.Where(s => keys.Contains(s.LoadId)).ToArray()));
            var live = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), sources,
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema);
            await live.InitializeAsync(ct);
            await live.BackfillAsync(ct);

            // The candidate groups stops by Code instead of LoadId. Write both old lookup
            // keys during the scan, then replace a receipt during optimistic replay.
            var logged = false;
            var replaced = false;
            Task<long>? queued = null;
            var writerPid = sql.ProcessID;
            var changed = new RootedPageSources().Bind<Stop>(async (keys, token) =>
            {
                if (logged && keys.Contains("unrelated"))
                    Assert.False(replaced, "The final drain must not rescan unrelated roots.");
                var captured = stops.Where(s => keys.Contains(s.Code)).ToArray();
                if (!logged && keys.Contains("b"))
                {
                    logged = true;
                    // One live owner, but two separate candidate keys. Both must survive.
                    Assert.Equal(1, await live.ApplyBatchAsync<Stop>(
                        [(null, stops[0]), (null, stops[1]), (null, stops[0])], token));
                    await using var pending = new NpgsqlCommand(
                        $"select array_agg(lookup order by lookup) from {schema}.cohesive_root_pending", sql);
                    Assert.Equal(["a", "b"], (string[])(await pending.ExecuteScalarAsync(token))!);
                }
                else if (logged && !replaced && keys.Contains("a"))
                {
                    replaced = true;
                    var old = stops[1];
                    // Code is absent from the live query. Only the candidate sees a move.
                    stops[1] = old with { Name = "Updated", Code = "b" };
                    await live.ApplyAsync(old, stops[1], token);
                }
                else if (replaced && queued is null && keys.Contains("a"))
                {
                    // The final drain holds the publication gate. Verify a real competing
                    // delivery is blocked before allowing the new revision to publish.
                    queued = live.ApplyAsync(null, stops[0], token);
                    await using var blockers = new NpgsqlCommand("select cardinality(pg_blocking_pids($1))", worker);
                    blockers.Parameters.AddWithValue(writerPid);
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(token);
                    poll.CancelAfter(TimeSpan.FromSeconds(2));
                    try
                    {
                        while (await blockers.ExecuteScalarAsync(poll.Token) is 0)
                        {
                            Assert.False(queued.IsCompleted, "Writer completed before publication released the gate.");
                            await Task.Delay(10, poll.Token);
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        Assert.Fail("Writer did not wait on the publication gate within two seconds.");
                    }
                }
                return captured;
            });
            var candidate = new PostgresRootedView<Load, Route>(worker, "routes", Routes(false, byCode: true), changed,
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema, maxReplayRounds: 1);
            await candidate.BackfillAsync(ct);
            Assert.NotNull(queued);
            // The old writer must retry against the new revision after cutover.
            var stale = await Assert.ThrowsAsync<RootedViewRevisionChangedException>(() => queued);
            Assert.Equal(live.Revision, stale.RequestedRevision);
            Assert.Equal(candidate.Revision, stale.PublishedRevision);
            Assert.Equal("routes", stale.ViewName);
            Assert.Empty((await candidate.GetAsync("a", ct))!.Stops);
            Assert.Contains((await candidate.GetAsync("b", ct))!.Stops, item => item.Label == "Updated");
            Assert.Equal(1, await candidate.ApplyAsync(null, stops[0], ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => live.GetAsync("b", ct));
            Assert.Null(await candidate.PendingBackfillAsync(ct));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"drop schema {schema} cascade", sql);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task RootedViewUsesConfiguredUnpooledOperatorDataSource()
    {
        var schema = "configured_" + Guid.NewGuid().ToString("N");
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable));
        var password = options.Password;
        options.Password = null;
        options.Enlist = false;
        options.Pooling = false;
        var builder = new NpgsqlDataSourceBuilder(options.ConnectionString);
        var initialized = new HashSet<int>();
        builder.UsePasswordProvider(_ => throw new InvalidOperationException("Async credentials required."),
            (_, _) => ValueTask.FromResult(password!));
        builder.UsePhysicalConnectionInitializer(_ => throw new InvalidOperationException("Async initialization required."),
            connection =>
            {
                initialized.Add(connection.ProcessID);
                return Task.CompletedTask;
            });
        await using var database = builder.Build();
        await using var sql = await database.OpenConnectionAsync();
        await using var setup = new NpgsqlCommand($"""
            create schema {schema};
            create table {schema}.loads(id text collate "C" primary key);
            insert into {schema}.loads values ('a');
            """, sql);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var sawInitializedLease = false;
            var sources = new RootedPageSources().Bind<Stop>(async (_, token) =>
            {
                await using var check = new NpgsqlCommand("""
                    select exists(select from pg_locks where locktype='advisory' and granted
                        and pid <> pg_backend_pid() and pid = any($1))
                    """, sql);
                check.Parameters.AddWithValue(initialized.ToArray());
                sawInitializedLease = await check.ExecuteScalarAsync(token) is true;
                return [];
            });
            var view = new PostgresRootedView<Load, Route>(sql, "configured", Routes(false), sources,
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema,
                operatorDataSource: database);
            await view.InitializeAsync();
            await view.BackfillAsync();
            Assert.False(await view.AbortBackfillAsync(Guid.NewGuid()));
            await view.BackfillAsync();
            Assert.NotNull(await view.GetAsync("a"));
            Assert.NotEmpty(initialized);
            Assert.True(sawInitializedLease);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"drop schema {schema} cascade", sql);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void RootedViewRejectsPooledOperatorSourceAtBinding()
    {
        using var sql = new NpgsqlConnection();
        using var pooled = NpgsqlDataSource.Create("Host=localhost;Pooling=true");
        var error = Assert.Throws<ArgumentException>(() => new PostgresRootedView<Load, Route>(
            sql, "configured", Routes(false), new RootedPageSources(), "loads", "id",
            row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), operatorDataSource: pooled));
        Assert.Equal("operatorDataSource", error.ParamName);
    }

    [Theory]
    [InlineData("Pooling=true;Enlist=false")]
    [InlineData("Pooling=false;Enlist=true")]
    public async Task Operator_lease_rejects_shared_sessions_before_opening(string settings)
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;" + settings);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PostgresSessionLease.AcquireAsync(source, 1));
        Assert.Equal("database", error.ParamName);
    }

    [PostgresFact]
    public async Task RootedViewReportsFailedLiveTransactionAndLeavesRollbackToCaller()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
            { Pooling = false, Enlist = false };
        await using var operators = NpgsqlDataSource.Create(options.ConnectionString);
        await using var sql = await operators.OpenConnectionAsync();
        var view = new PostgresRootedView<Load, Route>(sql, "configured", Routes(false), new RootedPageSources(),
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5),
            operatorDataSource: operators);
        await using var caller = await sql.BeginTransactionAsync();
        await using var fail = new NpgsqlCommand("select 1 / 0", sql, caller);
        await Assert.ThrowsAsync<PostgresException>(() => fail.ExecuteScalarAsync());
        var error = await Assert.ThrowsAsync<PostgresException>(() => view.BackfillAsync());
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, error.SqlState);
        await caller.RollbackAsync();
    }

    [PostgresFact(requiresOwner: true)]
    public async Task RootedViewRequiresMatchingEffectiveRolesOnOneInstance()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
            { Pooling = false, Enlist = false };
        await using var sql = new NpgsqlConnection(options.ConnectionString);
        await sql.OpenAsync();
        var schema = "roles_" + Guid.NewGuid().ToString("N");
        await using var setup = new NpgsqlCommand($"create schema {schema} authorization pg_database_owner", sql);
        await setup.ExecuteNonQueryAsync();
        try
        {
            await using var changeRole = new NpgsqlCommand("set role pg_database_owner", sql);
            await changeRole.ExecuteNonQueryAsync();
            await using var operators = NpgsqlDataSource.Create(options.ConnectionString);
            var view = new PostgresRootedView<Load, Route>(sql, "configured", Routes(false), new RootedPageSources(),
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema,
                operatorDataSource: operators);
            await Assert.ThrowsAsync<RootedViewOperatorMismatchException>(() => view.InitializeAsync());
            await Assert.ThrowsAsync<RootedViewOperatorMismatchException>(() => view.BackfillAsync());
            await Assert.ThrowsAsync<RootedViewOperatorMismatchException>(() => view.AbortBackfillAsync(Guid.NewGuid()));

            // The login role's statistics need not be visible under the shared effective role.
            options.Options = "-c role=pg_database_owner";
            await using var matching = NpgsqlDataSource.Create(options.ConnectionString);
            var aligned = new PostgresRootedView<Load, Route>(sql, "configured", Routes(false), new RootedPageSources(),
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema,
                operatorDataSource: matching);
            await aligned.InitializeAsync();
            Assert.False(await aligned.AbortBackfillAsync(Guid.NewGuid()));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"reset role; drop schema {schema} cascade", sql);
            await drop.ExecuteNonQueryAsync();
        }
    }

    const string OtherInstance = "COHESIVE_POSTGRES_OTHER_CONNECTION_STRING";

    [PostgresFact(OtherInstance)]
    public async Task RootedViewRejectsAnotherInstanceWithIdenticalDatabaseAndRoleBeforeStoreAccess()
    {
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(OtherInstance))
            { Pooling = false, Enlist = false };
        await using var other = NpgsqlDataSource.Create(options.ConnectionString);
        await using (var check = other.CreateCommand("select current_database(), current_user"))
        await using (var reader = await check.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(sql.Database, reader.GetString(0));
            Assert.Equal(sql.UserName, reader.GetString(1));
        }
        var view = new PostgresRootedView<Load, Route>(sql, "configured", Routes(false), new RootedPageSources(),
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), "missing_schema",
            operatorDataSource: other);
        await using var caller = await sql.BeginTransactionAsync();
        await Assert.ThrowsAsync<RootedViewOperatorMismatchException>(() => view.InitializeAsync());
        await Assert.ThrowsAsync<RootedViewOperatorMismatchException>(() => view.BackfillAsync());
        await Assert.ThrowsAsync<RootedViewOperatorMismatchException>(() => view.AbortBackfillAsync(Guid.NewGuid()));
        await using var locks = new NpgsqlCommand("""
            select count(*) from pg_locks where pid = pg_backend_pid() and locktype = 'advisory'
            """, sql, caller);
        Assert.Equal(0L, await locks.ExecuteScalarAsync());
        await caller.CommitAsync();
    }

    [PostgresFact]
    public async Task SessionLeaseClosesActiveReaderReleasesLockAndPreservesOriginalFailure()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
            { Pooling = false, Enlist = false };
        await using var database = NpgsqlDataSource.Create(options.ConnectionString);
        await using var observer = new NpgsqlConnection(options.ConnectionString);
        await observer.OpenAsync();
        long key = Random.Shared.NextInt64();
        var original = new ApplicationException("provider failure");
        var failure = await Assert.ThrowsAsync<ApplicationException>(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var lease = await PostgresSessionLease.AcquireAsync(database, key, timeout.Token);
            Assert.False(new NpgsqlConnectionStringBuilder(lease.Connection.ConnectionString).Pooling);
            await using var command = new NpgsqlCommand("select generate_series(1, 100)", lease.Connection);
            _ = await command.ExecuteReaderAsync();
            throw original;
        });
        Assert.Same(original, failure);
        await using var retry = await PostgresSessionLease.AcquireIsolatedAsync(observer, key, default);
    }

    [PostgresFact]
    public async Task RootedViewLeaseCancellationAndBusyCleanupPreserveCallerAndOriginalFailure()
    {
        var channel = "lease_" + Guid.NewGuid().ToString("N");
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
            { ApplicationName = channel, MaxPoolSize = 2 };
        await using var database = NpgsqlDataSource.Create(options.ConnectionString);
        await using var borrowed = await database.OpenConnectionAsync();
        var session = borrowed.ProcessID;
        long key = Random.Shared.NextInt64();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PostgresSessionLease.AcquireIsolatedAsync(borrowed, key, new CancellationToken(true)));

        // A notification cancels while reading the grant response, after dispatch.
        using var cancellation = new CancellationTokenSource();
        var isolated = borrowed.CloneWith(new NpgsqlConnectionStringBuilder(options.ConnectionString)
            { Pooling = false }.ConnectionString);
        await isolated.OpenAsync();
        isolated.Notification += (_, e) => { if (e.Channel == channel) cancellation.Cancel(); };
        await using var listen = new NpgsqlCommand($"listen {channel}", isolated);
        await listen.ExecuteNonQueryAsync();
        int peer;
        await using (var sender = await database.OpenConnectionAsync())
        {
            peer = sender.ProcessID;
            await using var notify = new NpgsqlCommand($"notify {channel}", sender);
            await notify.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PostgresSessionLease.AcquireOwnedAsync(isolated, key, cancellation.Token));

        var original = new ApplicationException("provider failure");
        var failure = await Assert.ThrowsAsync<ApplicationException>(async () =>
        {
            await using var lease = await PostgresSessionLease.AcquireIsolatedAsync(borrowed, key, default);
            // Leave a reader active. Issuing an explicit unlock here would fail as busy.
            await using var command = new NpgsqlCommand("select generate_series(1, 100)", lease.Connection);
            _ = await command.ExecuteReaderAsync();
            throw original;
        });
        Assert.Same(original, failure);
        Assert.Equal(session, borrowed.ProcessID);
        await using var other = await database.OpenConnectionAsync();
        Assert.Equal(peer, other.ProcessID);
        await using var retry = await PostgresSessionLease.AcquireIsolatedAsync(other, key, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresSessionLease.AcquireIsolatedAsync(borrowed, key, default));
    }

    [Fact]
    public void RootedViewRejectsAmbiguousRoutesAtBinding()
    {
        var edge = Routes(false).Plan.InputContract.Traversals.Single();
        var error = Assert.Throws<ArgumentException>(() =>
            PostgresRootedView<Load, Route>.CompileRoutes([edge, edge]));
        Assert.Contains("Ambiguous replay route", error.Message);
        Assert.Contains(edge.Input.Id.Value, error.Message);
    }

    [PostgresFact]
    public async Task RootedViewResumesOverReplayedRowsEvenWithAnEmptyCursor()
    {
        var schema = "resumed_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var sources = new RootedPageSources().Bind<Stop>((_, _) => Task.FromResult(Array.Empty<Stop>()));
        var view = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), sources,
            "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 1, 1), schema);
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"create table {schema}.loads(id text collate \"C\" primary key)");
            await view.InitializeAsync();
            await Execute($"insert into {schema}.loads values ('a')");
            Assert.Equal(1, await view.BackfillAsync());

            // Model an interrupted replay after an initially empty scan. Its private
            // document and stale dependency exist even though the cursor never moved.
            await Execute($"""
                insert into {schema}.cohesive_root_generations(id,name,revision,last_root)
                select gen_random_uuid(),name,revision,'' from {schema}.cohesive_root_generations;
                insert into {schema}.cohesive_root_documents(scope,root,body)
                select id,'a',null from {schema}.cohesive_root_generations where last_root='';
                insert into {schema}.cohesive_root_dependencies(scope,input_id,lookup,root)
                select id,'stale','old','a' from {schema}.cohesive_root_generations where last_root='';
                """);
            var pending = await view.PendingBackfillAsync();
            Assert.NotNull(pending);
            Assert.Equal(1, await view.BackfillAsync());
            Assert.Equal("a", (await view.GetAsync("a"))!.Id);
            await using var keys = new NpgsqlCommand(
                $"select lookup from {schema}.cohesive_root_dependencies where scope=$1", sql);
            keys.Parameters.AddWithValue(pending.Value);
            await using var reader = await keys.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("a", reader.GetString(0));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
