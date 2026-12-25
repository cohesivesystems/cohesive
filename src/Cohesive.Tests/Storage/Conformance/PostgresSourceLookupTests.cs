using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    [PostgresFact]
    public async Task SharedTargetInsertRefreshesEitherPathOncePerRoot()
    {
        var schema = "shared_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await CreatePairs(sql, schema);
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        try
        {
            await Execute($"""
                update {schema}.pairs set left_id='x' where id in ('a','b');
                update {schema}.pairs set right_id='x' where id in ('b','c');
                """);
            var roots = RelationQuery.Expression().Rooted<PairRow>(r => r.Id);
            var left = roots.Optional<LeftRow>(r => r.LeftId);
            var right = roots.Optional<LeftRow>(r => r.RightId);
            var plan = roots.Project<GroupedPair>().Identity(d => d.Id)
                .Field(d => d.Left, left, t => t.Name)
                .Field(d => d.Right, right, t => t.Name)
                .BuildRelation(new("SharedPairs"));
            var view = PostgresRootedView.For<PairRow>(sql, "pairs", p => p.Id, new(5, 2, 7), schema)
                .Table<LeftRow>("lefts").GroupDependenciesByRoot().UseSourceLookups()
                .Open("shared", plan, d => d.Id);
            Assert.Empty(view.SourceLookupInputs);
            await view.InitializeAsync();
            await view.BackfillAsync();
            Assert.Equal(new GroupedPair("b", null, null), await view.GetAsync("b"));
            await Execute($"insert into {schema}.lefts values ('x','New')");
            Assert.Equal(3, await view.ApplyAsync(null, new LeftRow("x", "New")));
            Assert.Equal(new GroupedPair("a", "New", "Left"), await view.GetAsync("a"));
            Assert.Equal(new GroupedPair("b", "New", "New"), await view.GetAsync("b"));
            Assert.Equal(new GroupedPair("c", "Left", "New"), await view.GetAsync("c"));
            await Execute($"update {schema}.lefts set name='Updated' where id='x'");
            Assert.Equal(3, await view.ApplyOrderedAsync(new LeftRow("x", "New"), new LeftRow("x", "Updated")));
            Assert.Equal(new GroupedPair("b", "Updated", "Updated"), await view.GetAsync("b"));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task OrderedSourceLookupPatchesTheIsolatedDocumentAfterWarmingTheOwner()
    {
        var schema = "ordered_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.parents(id text collate "C" primary key, label text);
                create table {schema}.children(id text primary key, parent_id text, rank integer);
                insert into {schema}.parents values ('p', 'parent');
                insert into {schema}.children values ('c', 'p', 1);
                """);
            var view = PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(2, 4, 8), schema)
                .Table<ChildRow>("children", c => c.ParentId)
                .UseSourceLookups(separateDocuments: true)
                .ChangesFrom(RootedChangeSource.Ordered(2))
                .Open("ordered", ParentPlan(ordered: true), d => d.Id);
            await view.InitializeAsync();
            await view.BackfillAsync();
            var child = new ChildRow("c", "p", 1);
            await Execute($"update {schema}.children set rank=2");
            Assert.Equal(1, await view.ApplyAsync(child, child with { Rank = 2 }));
            Assert.Equal(1, view.CacheStatistics.Roots);
            await Execute($"update {schema}.children set rank=3");
            Assert.Equal(1, await view.ApplyOrderedAsync(child with { Rank = 2 }, child with { Rank = 3 }));
            Assert.Equal(1, view.CacheStatistics.Patched);
            Assert.Equal(3, Assert.Single((await view.GetAsync("p"))!.Children).Rank);
            Assert.Equal(0, await view.ApplyAsync(child with { ParentId = "missing" }, null));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task SourceOnlyScanResumesWithRowsBeyondItsCheckpoint()
    {
        var schema = "resume_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await CreatePairs(sql, schema);
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        try
        {
            var view = Pairs(sql, schema, grouped: false, sourceOnly: true);
            await view.InitializeAsync();
            await Execute($"""
                create index on {schema}.pairs(left_id,id);
                create index on {schema}.pairs(right_id,id);
                alter table {schema}.cohesive_root_source_documents add constraint fail_second check (root <> 'c');
                """);
            var error = await Assert.ThrowsAsync<PostgresException>(() => view.BackfillAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            // A replay before interruption can leave a row beyond the last scan key.
            await Execute($"alter table {schema}.cohesive_root_source_documents drop constraint fail_second");
            await using var seed = new NpgsqlCommand($"""
                insert into {schema}.cohesive_root_source_documents(scope,root,body)
                select id,'d',null from {schema}.cohesive_root_generations where last_root='b'
                """, sql);
            Assert.Equal(1, await seed.ExecuteNonQueryAsync());
            Assert.Equal(3, await view.BackfillAsync());
            Assert.Equal("Left", (await view.GetAsync("d"))!.Left);
            // Retry after a successful publication whose acknowledgement was lost.
            Assert.Equal(5, await view.BackfillAsync());
            Assert.Equal("Left", (await view.GetAsync("d"))!.Left);
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task SourceLookupRebuildReplaysOldWriterAndKeepsOpaquePathsStored()
    {
        var schema = "routes_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await CreatePairs(sql, schema);
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        try
        {
            var roots = RelationQuery.Expression().Rooted<PairRow>(r => r.Id);
            var left = roots.Optional<LeftRow>(r => r.LeftId);
            var right = roots.Optional<LeftRow, RightRow>(left, r => r.Id);
            var plan = roots.Project<GroupedPair>().Identity(d => d.Id)
                .Field(d => d.Left, left, t => t.Name)
                .Field(d => d.Right, right, t => t.Name)
                .BuildRelation(new("Mixed"));
            var label = "Before";
            Func<Task>? duringScan = null;
            PostgresRootedView<PairRow, GroupedPair> Open(bool direct)
            {
                var tables = PostgresRootedView.For<PairRow>(sql, "pairs", r => r.Id, new(2, 2, 4), schema)
                    .GroupDependenciesByRoot()
                    .Bind<LeftRow>(async (keys, _, _) =>
                    {
                        if (direct && duringScan != null) await duringScan();
                        return keys.Select(id => new LeftRow(id, label)).ToArray();
                    })
                    .Table<RightRow>("rights", r => r.Id);
                if (direct) tables.UseSourceLookups(separateDocuments: true);
                return tables.Open("mixed", plan, d => d.Id);
            }
            await Execute($"create index on {schema}.pairs(left_id,id)");
            var stored = Open(false);
            var mixed = Open(true);
            Assert.NotEqual(stored.Revision, mixed.Revision);
            Assert.Equal(plan.TraversalInput<LeftRow>().Value, Assert.Single(mixed.SourceLookupInputs));
            await stored.InitializeAsync();
            Assert.Equal(5, await stored.BackfillAsync());
            var reads = 0;
            duringScan = async () =>
            {
                if (++reads != 2) return;
                label = "After";
                Assert.Equal(5, await stored.ApplyAsync<LeftRow>(new("é:x", "Before"), new("é:x", label)));
            };
            Assert.Equal(5, await mixed.BackfillAsync());
            Assert.Equal("After", (await mixed.GetAsync("a"))!.Left);
            await Assert.ThrowsAsync<RootedViewRevisionChangedException>(() =>
                stored.ApplyAsync<LeftRow>(null, new("é:x", label)));
            await using var count = new NpgsqlCommand($"""
                select sum(cardinality(keys))::int from {schema}.cohesive_root_dependencies
                """, sql);
            Assert.Equal(5, await count.ExecuteScalarAsync());
            await Execute($"insert into {schema}.rights values ('é:x','Late')");
            Assert.Equal(5, await mixed.ApplyAsync<RightRow>(null, new("é:x", "Late")));
            Assert.Equal("Late", (await mixed.GetAsync("e"))!.Right);
            Assert.Equal(5, await stored.BackfillAsync());
            Assert.Equal(10, await count.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    [PostgresFact]
    public async Task SourceLookupUsesBothChangeKeysWithoutStoringMemberships()
    {
        var schema = "lookup_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        await CreatePairs(sql, schema);
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        try
        {
            var roots = RelationQuery.Expression().Rooted<PairRow>(r => r.Id);
            var left = roots.Optional<LeftRow>(r => r.LeftId);
            var right = roots.Optional<RightRow>(r => r.RightId);
            var plan = roots.Project<GroupedPair>().Identity(d => d.Id)
                .Field(d => d.Left, left, t => t.Name)
                .Field(d => d.Right, right, t => t.Name)
                .BuildRelation(new("Direct"));
            PostgresRootedTables<PairRow> Tables() => PostgresRootedView.For<PairRow>(sql, "pairs", r => r.Id, new(2, 2, 4), schema)
                .Table<LeftRow>("lefts", r => r.Id)
                .Table<RightRow>("rights", r => r.Id);
            var partialView = Tables().UseSourceLookup<LeftRow>().Open("direct", plan, d => d.Id);
            var legacy = Tables().UseSourceLookups().Open("direct", plan, d => d.Id);
            var view = Tables().UseSourceLookups(separateDocuments: true).Open("direct", plan, d => d.Id);
            Assert.NotEqual(legacy.Revision, view.Revision);
            Assert.NotEqual(partialView.Revision, view.Revision);
            Assert.Equal(plan.TraversalInput<LeftRow>().Value, Assert.Single(partialView.SourceLookupInputs));
            await Execute($"""
                create index on {schema}.pairs(left_id,id);
                create index on {schema}.pairs(right_id,id);
                update {schema}.pairs set left_id='new' where id='b';
                """);
            await partialView.InitializeAsync();
            Assert.Equal(5, await partialView.BackfillAsync());
            await Execute($"insert into {schema}.rights values ('é:x','Stored')");
            Assert.Equal(1, await partialView.ApplyAsync<RightRow>(null, new("é:x", "Stored")));
            Assert.Equal("Stored", (await partialView.GetAsync("a"))!.Right);
            Assert.Equal(5, await legacy.BackfillAsync());
            await view.InitializeAsync();
            Assert.Equal("Stored", (await legacy.GetAsync("a"))!.Right);
            Assert.Equal(5, await view.BackfillAsync());
            Assert.Equal(5, await view.BackfillAsync());
            await using var documents = new NpgsqlCommand($"select count(*) from {schema}.cohesive_root_source_documents", sql);
            Assert.Equal(5L, await documents.ExecuteScalarAsync());
            var orphan = await Assert.ThrowsAsync<PostgresException>(() => Execute($"""
                insert into {schema}.cohesive_root_dependencies
                select scope,'input','lookup',root from {schema}.cohesive_root_source_documents limit 1
                """));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphan.SqlState);
            await Execute($"update {schema}.lefts set id='new'");
            Assert.Equal(5, await view.ApplyAsync<LeftRow>(new("é:x", "Left"), new("new", "Left")));
            Assert.Null((await view.GetAsync("a"))!.Left);
            Assert.Equal("Left", (await view.GetAsync("b"))!.Left);
            await Execute($"delete from {schema}.lefts");
            Assert.Equal(1, await view.ApplyAsync<LeftRow>(new("new", "Left"), null));
            Assert.Null((await view.GetAsync("b"))!.Left);
            await using var count = new NpgsqlCommand($"select count(*) from {schema}.cohesive_root_dependencies", sql);
            Assert.Equal(0L, await count.ExecuteScalarAsync());
            Assert.Equal(5, await partialView.BackfillAsync());
            Assert.Equal(0L, await documents.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }

    public sealed record RoutedStop(string Id, string LoadId, string FacilityId);
    public sealed record RoutedVisit(string Id, string? Name);
    public sealed record RoutedLoad(string Id, IReadOnlyList<RoutedVisit> Visits);

    [Fact]
    public void SourceLookupDirectOwnerHintPreservesRevisionPayload()
    {
        var query = new SourceQuery("one", "many") { DirectOwner = true };
        Assert.Equal("""{"Single":"one","Multiple":"many"}""", System.Text.Json.JsonSerializer.Serialize(query));
    }

    [PostgresFact]
    public async Task SourceLookupDeduplicatesCurrentOwnersAndConvergesAfterDelayedMove()
    {
        var schema = "visits_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.loads(id text collate "C" primary key, label text);
                create table {schema}.stops(id text primary key, load_id text collate "C", facility_id text);
                create index on {schema}.stops(facility_id,load_id);
                insert into {schema}.loads values ('A'),('B'),('Z');
                insert into {schema}.stops values ('a','A','f'),('b','B','f'),('c','B','f'),('d','gone','f');
                """);
            var roots = RelationQuery.Expression().Rooted<ParentRow>(r => r.Id);
            var stops = roots.Children<RoutedStop>(s => s.LoadId);
            var facility = roots.Optional<RoutedStop, LeftRow>(stops, s => s.FacilityId);
            var plan = roots.Project<RoutedLoad>().Identity(d => d.Id)
                .Collection(d => d.Visits, stops, s => s.Id, v => v.Id,
                    child => child.Field(v => v.Name, facility, f => f.Name))
                .BuildRelation(new("Visits"));
            var name = "Old";
            Func<Task>? duringScan = null;
            var view = PostgresRootedView.For<ParentRow>(sql, "loads", r => r.Id, new(1, 2, 4), schema)
                .Table<RoutedStop>("stops", s => s.LoadId)
                .Bind<LeftRow>(async (keys, _, _) =>
                {
                    if (duringScan != null && keys.Contains("last")) await duringScan();
                    return keys.Select(id => new LeftRow(id, name)).ToArray();
                })
                .UseSourceLookups().Open("visits", plan, d => d.Id);
            Assert.Equal(2, view.SourceLookupInputs.Count());
            await view.InitializeAsync();
            await view.BackfillAsync();
            await Execute($"update {schema}.stops set load_id='Z' where id='a'");
            name = "New";
            Assert.Equal(2, await view.ApplyAsync<LeftRow>(new("f", "Old"), new("f", name)));
            Assert.Equal("Old", Assert.Single((await view.GetAsync("A"))!.Visits).Name);
            Assert.Equal("New", Assert.Single((await view.GetAsync("Z"))!.Visits).Name);
            Assert.All((await view.GetAsync("B"))!.Visits, visit => Assert.Equal("New", visit.Name));
            Assert.Equal(2, await view.ApplyAsync<RoutedStop>(new("a", "A", "f"), new("a", "Z", "f")));
            Assert.Empty((await view.GetAsync("A"))!.Visits);

            name = "Latest";
            Assert.Equal(1, await view.ApplyAsync<RoutedStop>(new("a", "Z", "f"), new("a", "Z", "f")));
            Assert.Equal(name, Assert.Single((await view.GetAsync("Z"))!.Visits).Name);
            // B is already on disk when the next non-empty page (Z) is read.
            await Execute($"update {schema}.stops set facility_id='last' where id='a'");
            duringScan = async () =>
            {
                duringScan = null;
                name = "Replayed";
                Assert.Equal(1, await view.ApplyAsync<RoutedStop>(new("b", "B", "f"), new("b", "B", "f")));
            };
            await view.BackfillAsync();
            Assert.Equal("Replayed", (await view.GetAsync("B"))!.Visits.First().Name);

            await Execute($"delete from {schema}.loads where id='Z'");
            Assert.Equal(0, await view.ApplyAsync<RoutedStop>(new("a", "Z", "last"), null));
            Assert.NotNull(await view.GetAsync("Z"));

            // The first page includes a missing owner. A second page must still run.
            var batched = PostgresRootedView.For<ParentRow>(sql, "loads", r => r.Id, new(2, 4, 8), schema)
                .Table<RoutedStop>("stops", s => s.LoadId)
                .Bind<LeftRow>((keys, _, _) => Task.FromResult(keys.Select(id => new LeftRow(id, "Batch")).ToArray()))
                .UseSourceLookups().Open("visits", plan, d => d.Id);
            var moved = new RoutedStop("b", "B", "f");
            var missing = new RoutedStop("a", "Z", "last");
            Assert.Equal(2, await batched.ApplyBatchAsync<RoutedStop>(
                [(missing, moved), (moved, moved with { LoadId = "A" }), (missing, null)]));
            Assert.All((await batched.GetAsync("B"))!.Visits, visit => Assert.Equal("Batch", visit.Name));
            Assert.Empty((await batched.GetAsync("A"))!.Visits);
            Assert.NotNull(await batched.GetAsync("Z"));
            Assert.Equal(0, await batched.ApplyBatchAsync<RoutedStop>(
                [(missing, null), (null, missing with { LoadId = "gone" })]));
            Assert.NotNull(await batched.GetAsync("Z"));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
