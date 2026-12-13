using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Load(string Id);
    public sealed record Stop(string Id, string LoadId, string Name, string Code);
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

    [PostgresFact]
    public async Task RootedViewPublishesOnlyCompleteRevisionsAndResumesAfterRollback()
    {
        var schema = "rooted_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        var stop = new Stop("1", "a", "Dock", "D");
        var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
            Task.FromResult<Stop[]>(keys.Contains(stop.LoadId) ? [stop] : []));
        PostgresRootedView<Load, Route> Bind(RootedRelation<Route> relation) =>
            new(sql, "routes", relation, sources, "loads", "id", row => new Load(row.GetString(0)),
                route => route.Id, new(1, 3, 5), schema);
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
                update {schema}.cohesive_root_schema set version=1
                """);
            var next = Routes(true);
            var current = Bind(next);
            await current.InitializeAsync();
            Assert.Equal(2, await Scalar($"select version from {schema}.cohesive_root_schema"));
            Assert.NotNull(await old.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.ApplyAsync(null, stop));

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
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.BackfillAsync());
            await sql.CloseAsync();
            await sql.OpenAsync();
            await Execute($"alter table {schema}.cohesive_root_dependencies drop constraint fail_page");
            current = Bind(Routes(true));
            Assert.Equal(1, await current.BackfillAsync());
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
    public async Task RootedViewFencesConcurrentWorkersAndCatchesChangesDuringScanAndReplay()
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
        var captures = 0;
        var pause = false;

        PostgresRootedView<Load, Route> Bind(NpgsqlConnection session, bool building)
        {
            var sources = new RootedPageSources().Bind<Stop>(async (keys, token) =>
            {
                var snapshot = stop;
                if (pause && building && keys.Contains("b"))
                {
                    scan.TrySetResult();
                    await scanned.Task.WaitAsync(token);
                }
                if (pause && building && keys.Contains("a") && ++captures == 2)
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
            Assert.Equal(1, await live.ApplyAsync(before, stop, ct));
            Assert.Equal("Changed", Assert.Single((await live.GetAsync("a", ct))!.Stops).Label);
            // A root behind the cursor would never appear in the remaining scan.
            await Execute($"insert into {schema}.loads values ('0')");
            Assert.Equal(1, await live.ApplyAsync(null, new Load("0"), ct));
            scanned.SetResult();
            await replay.Task.WaitAsync(ct);
            before = stop;
            stop = stop with { Name = "Latest", Code = "L" };
            Assert.Equal(1, await live.ApplyAsync(before, stop, ct));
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
    public async Task RootedViewMergesIncompatibleLookupsAndResumesAfterReplayLimit()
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
            insert into {schema}.loads values ('a'),('b');
            """, sql);
        await setup.ExecuteNonQueryAsync(ct);
        try
        {
            Stop[] stops = [new("1", "a", "First", "b"), new("2", "b", "Second", "a")];
            var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
                Task.FromResult(stops.Where(s => keys.Contains(s.LoadId)).ToArray()));
            var live = new PostgresRootedView<Load, Route>(sql, "routes", Routes(false), sources,
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema);
            await live.InitializeAsync(ct);
            await live.BackfillAsync(ct);

            // The candidate groups stops by Code instead of LoadId. Write both old lookup
            // keys during the scan, then replace one receipt during the fallback pass.
            var reads = 0;
            var changed = new RootedPageSources().Bind<Stop>(async (keys, token) =>
            {
                var captured = stops.Where(s => keys.Contains(s.Code)).ToArray();
                reads++;
                if (reads == 2)
                {
                    await live.ApplyAsync(null, stops[0], token);
                    await live.ApplyAsync(null, stops[1], token);
                }
                if (reads == 3)
                {
                    var old = stops[1];
                    stops[1] = old with { Name = "Updated" };
                    await live.ApplyAsync(old, stops[1], token);
                }
                return captured;
            });
            var candidate = new PostgresRootedView<Load, Route>(worker, "routes", Routes(false, byCode: true), changed,
                "loads", "id", row => new(row.GetString(0)), route => route.Id, new(1, 3, 5), schema, maxReplayRounds: 1);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.BackfillAsync(ct));
            Assert.Contains("replay", error.Message);
            Assert.Equal(4, reads);
            Assert.NotNull(await candidate.PendingBackfillAsync(ct));
            Assert.Equal("Updated", Assert.Single((await live.GetAsync("b", ct))!.Stops).Label);
            await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.GetAsync("a", ct));
            Assert.Equal(0, await candidate.BackfillAsync(ct));
            Assert.Equal(6, reads);
            Assert.Equal("Updated", Assert.Single((await candidate.GetAsync("a", ct))!.Stops).Label);
            Assert.Null(await candidate.PendingBackfillAsync(ct));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"drop schema {schema} cascade", sql);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task RootedViewBorrowedLeaseCancellationPreservesSessionAndPool()
    {
        var channel = "lease_" + Guid.NewGuid().ToString("N");
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
            { ApplicationName = channel, MaxPoolSize = 2 };
        await using var database = NpgsqlDataSource.Create(options.ConnectionString);
        await using var borrowed = await database.OpenConnectionAsync();
        var session = borrowed.ProcessID;
        long key = Random.Shared.NextInt64();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PostgresSessionLease.AcquireAsync(borrowed, key, false, new CancellationToken(true)));

        // PostgreSQL notifications are consumed on the next round trip. Cancel while reading
        // the grant response, after dispatch, without relying on a timer or a sleeping backend.
        using var cancellation = new CancellationTokenSource();
        borrowed.Notification += (_, e) => { if (e.Channel == channel) cancellation.Cancel(); };
        await using var listen = new NpgsqlCommand($"listen {channel}", borrowed);
        await listen.ExecuteNonQueryAsync();
        int peer;
        await using (var sender = await database.OpenConnectionAsync())
        {
            peer = sender.ProcessID;
            await using var notify = new NpgsqlCommand($"notify {channel}", sender);
            await notify.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PostgresSessionLease.AcquireAsync(borrowed, key, false, cancellation.Token));
        Assert.Equal(session, borrowed.ProcessID);
        await using (var other = await database.OpenConnectionAsync())
        {
            Assert.Equal(peer, other.ProcessID);
            await using var check = await PostgresSessionLease.AcquireAsync(other, key, false, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PostgresSessionLease.AcquireAsync(borrowed, key, false, default));
        }
        await using var retry = await PostgresSessionLease.AcquireAsync(borrowed, key, false, default);
    }
}
