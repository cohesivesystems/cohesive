using Cohesive.Relations.Diagnostics;
using Cohesive.Model;
using Cohesive.Model.Expressions;
using Cohesive.Relations.Authoring;
using V = Cohesive.Model.ObservationValue;

namespace Cohesive.Tests.Model;

public sealed class RootedDifferentialTests
{
    public sealed record Load(string Id, string CarrierId, string Market, long Amount);
    public sealed record Carrier(string Id, string Name);
    public sealed record Stop(string Id, string LoadId, int Rank);
    public sealed record Item(string Id, int Rank);
    public sealed record Document(string Id, string? Carrier, string Market, long Amount, Item[] Stops);

    static RootedRelation<Document> Search()
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var carrier = branch.Optional<Carrier>(l => l.CarrierId);
        var stops = branch.Children<Stop>(s => s.LoadId);
        return branch.Project<Document>().Identity(d => d.Id)
            .Field(d => d.Carrier, carrier, c => c.Name)
            .Field(d => d.Market, branch.Root, l => l.Market)
            .Field(d => d.Amount, branch.Root, l => l.Amount)
            .Collection(d => d.Stops, stops, s => s.Id, i => i.Id, item =>
            {
                item.Field(i => i.Rank, stops, s => s.Rank);
                item.OrderBy(i => i.Rank);
            }).BuildRelation(new("Search"));
    }

    readonly List<Carrier> carriers = [];
    readonly List<Stop> stops = [];
    readonly List<Load> loads = [];
    readonly List<string> requested = [];
    readonly List<string> carrierRequests = [];

    RootedPageSources Sources() => new RootedPageSources()
        .Bind<Carrier>((ids, _) =>
        {
            carrierRequests.AddRange(ids);
            return Task.FromResult(carriers.Where(c => ids.Contains(c.Id)).ToArray());
        })
        .Bind<Stop>((ids, _) =>
        {
            requested.AddRange(ids);
            return Task.FromResult(stops.Where(s => ids.Contains(s.LoadId)).ToArray());
        });

    public sealed record Visit(string Id, string LoadId, string FacilityId);
    public sealed record Facility(string Id, string Name);
    public sealed record VisitItem(string Id, string? Name);
    public sealed record Route(string Id, VisitItem[] Visits);

    sealed record Terminal(string Id, string Name, string AreaId);
    sealed record Leg(string Id, string LoadId, int Rank, string AreaId);
    sealed record Segment(string Id, int Rank, string? Area);
    sealed record Itinerary(string Id, string? Terminal, string? Area, Segment[] Legs);
    sealed record Zone(string Id, string Name);

    [Fact]
    public async Task StableLookupKeysPreserveSiblingsAndMissesButRetargetingRebinds()
    {
        var root = new Load("a", "t", "US", 1);
        var terminal = new Terminal("t", "T", "east");
        var first = new Leg("1", "a", 1, "missing");
        var second = new Leg("2", "a", 2, "east");
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var terminals = branch.Optional<Terminal>(l => l.CarrierId);
        var areas = branch.Optional<Terminal, Facility>(terminals, t => t.AreaId);
        var legs = branch.Children<Leg>(l => l.LoadId);
        var zones = branch.Optional<Leg, Zone>(legs, l => l.AreaId);
        var plan = branch.Project<Itinerary>().Identity(i => i.Id)
            .Field(i => i.Terminal, terminals, t => t.Name)
            .Field(i => i.Area, areas, a => a.Name)
            .Collection(i => i.Legs, legs, l => l.Id, s => s.Id, item =>
            {
                item.Field(s => s.Rank, legs, l => l.Rank).OrderBy(s => s.Rank);
                item.Field(s => s.Area, zones, z => z.Name);
            }).BuildRelation(new("Itinerary"));

        var sources = new RootedPageSources()
            .Bind<Terminal>((_, _) => Task.FromResult(new[] { terminal }))
            .Bind<Leg>((_, _) => Task.FromResult(new[] { first, second }))
            .Bind<Facility>((keys, _) => Task.FromResult(keys.Select(k => new Facility(k, k)).ToArray()))
            .Bind<Zone>((keys, _) => Task.FromResult(keys.Where(k => k != "missing")
                .Select(k => new Zone(k, k)).ToArray()));
        var state = (await plan.Differentiate<Load>(new(1, 10, 15)).ApplyAsync(null, root, sources)).Next;
        var original = state.Documents["a"].GetProperty("Legs").Array;
        var renamed = terminal with { Name = "Changed" };
        var rename = await state.ApplyAsync(terminal, renamed, sources);
        Assert.Equal(2, rename.ReusedChildProjections);
        Assert.Equal("east", rename.Next.Documents["a"].GetProperty("Area").GetString());
        Assert.Equal("Changed", rename.Next.Documents["a"].GetProperty("Terminal").GetString());

        var moved = first with { Rank = 3 };
        var change = await rename.Next.ApplyAsync(first, moved, sources);
        Assert.Equal(1, change.ReusedChildProjections);
        var sorted = change.Next.Documents["a"].GetProperty("Legs").Array;
        Assert.Same(original[1].Fields, sorted[0].Fields);
        Assert.Equal(ObservationValueKind.Null, sorted[1].GetProperty("Area").Kind);

        var late = new Zone("missing", "Late");
        var arrived = await change.Next.ApplyAsync(null, late, sources);
        var back = await arrived.Next.ApplyAsync(moved, first, sources);
        Assert.Equal("Late", back.Next.Documents["a"].GetProperty("Legs").Array[0].GetProperty("Area").GetString());
        var retarget = await back.Next.ApplyAsync(first, first with { AreaId = "west" }, sources);
        Assert.Equal("west", retarget.Next.Documents["a"].GetProperty("Legs").Array[0].GetProperty("Area").GetString());
        Assert.Empty((await retarget.Next.ApplyAsync(late, null, sources)).AffectedRoots);
        var reroute = await retarget.Next.ApplyAsync(renamed, renamed with { AreaId = "north" }, sources);
        Assert.Equal("north", reroute.Next.Documents["a"].GetProperty("Area").GetString());
    }

    [Fact]
    public async Task HiddenChildEditsSurviveOwnerMoveDeletionAndLaterFullProjection()
    {
        var root = new Load("a", "x", "US", 0);
        var other = new Load("b", "x", "US", 1);
        stops.AddRange([new("1", "a", 3), new("2", "a", 2), new("3", "a", 1)]);
        var state = Search().Differentiate<Load>(new(1, 3, 10), Expr.Gt(Expr.Field("Amount"), Expr.Const(0)));
        state = (await state.ApplyAsync(null, root, Sources())).Next;
        state = (await state.ApplyAsync(null, other, Sources())).Next;
        var opening = state;
        var moved = stops[0] with { LoadId = "b" };
        var transfer = await state.ApplyAsync(stops[0], moved, Sources());
        Assert.Single(transfer.Next.Documents);
        Assert.IsType<ObservationChange.Replace>(Assert.Single(Children(transfer, "b").Edits).Change);
        stops[0] = moved;
        var last = stops[2];
        stops[2] = last with { Rank = 2 };
        var rerank = await transfer.Next.ApplyAsync(last, stops[2], Sources());
        Assert.IsType<ObservationChange.Unchanged>(rerank.Documents);
        await Assert.ThrowsAsync<ArgumentException>(() => rerank.Next.ApplyAsync(last, null, Sources()));
        var activated = await rerank.Next.ApplyAsync(root, root with { Amount = 2 }, Sources());
        var items = activated.Next.Documents["a"].GetProperty("Stops").Array;
        Assert.Equal(["2", "3"], items.Select(i => i.GetProperty("Id").GetRequiredString()).ToArray());
        Assert.All(items, i => Assert.Equal(2, i.GetProperty("Rank").GetInt64()));

        var fork = await opening.ApplyAsync(root, root with { Amount = 2 }, Sources());
        Assert.Equal(3, fork.Next.Documents["a"].GetProperty("Stops").Array.Length);
        Assert.Empty(fork.Next.Documents["b"].GetProperty("Stops").Array);
    }

    public sealed class AbsoluteItem(string id, int rank)
    {
        public string Id { get; init; } = id;
        public int Rank { get; init; } = Math.Abs(rank);
    }

    public sealed record AbsoluteDocument(string Id, AbsoluteItem[] Stops);

    [Fact]
    public async Task ChildChangesRespectCustomItemConstruction()
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var children = branch.Children<Stop>(s => s.LoadId);
        var plan = branch.Project<AbsoluteDocument>().Identity(d => d.Id)
            .Collection(d => d.Stops, children, s => s.Id, i => i.Id,
                item => item.Field(i => i.Rank, children, s => s.Rank)).BuildRelation(new("Absolute"));
        var bindings = new RootedPageSources().Bind<Stop>((_, _) => Task.FromResult(stops.ToArray()));
        var old = new Stop("1", "a", 2);
        stops.Add(old);
        var initial = await plan.Differentiate<Load>(new(1, 3, 10))
            .ApplyAsync(null, new Load("a", "x", "US", 1), bindings);
        stops[0] = old with { Rank = -5 };
        var changed = await initial.Next.ApplyAsync(old, stops[0], bindings);
        Assert.Equal(5, Assert.Single(changed.Next.Documents["a"].GetProperty("Stops").Array).GetProperty("Rank").GetInt64());
    }

    [Fact]
    public async Task RenamePreservesChildStorageAndAdvancesFilteredStateAndEvidence()
    {
        var root = new Load("a", "x", "US", 5);
        var initial = new Carrier("x", "Before");
        carriers.Add(initial);
        stops.Add(new("1", "a", 2));
        var empty = Search().Differentiate<Load>(new(1, 5, 10),
            Expr.Ne(Expr.Field("Carrier"), Expr.Const("Hidden")), Expr.Field("Carrier"), Expr.Field("Amount"));
        var state = (await empty.ApplyAsync(null, root, Sources())).Next;
        var original = state.Documents["a"].GetProperty("Stops").Array;
        var hidden = new Carrier("x", "Hidden");
        carriers[0] = hidden;
        var off = await state.ApplyAsync(initial, hidden, Sources());
        Assert.Empty(off.Next.Documents);
        Assert.Empty(off.Next.Groups);
        var renamed = new Carrier("x", "After");
        carriers[0] = renamed;
        var on = await off.Next.ApplyAsync(hidden, renamed, Sources());
        Assert.Equal(5, on.Next.Groups["After"].GetProperty("Sum").GetInt64());
        Assert.True(original == on.Next.Documents["a"].GetProperty("Stops").Array);
        Assert.Equal(V.FromObject(on.Next.Documents), V.Changes.Apply(V.FromObject(off.Next.Documents), on.Documents));
        await Assert.ThrowsAsync<ArgumentException>(() => on.Next.ApplyAsync(initial, renamed, Sources()));
        await Assert.ThrowsAsync<ArgumentException>(() => state.ApplyAsync(initial, renamed, new RootedPageSources()));
        var fork = await state.ApplyAsync(initial, renamed, Sources());
        Assert.Equal("Carrier", Assert.Single(Assert.IsType<ObservationChange.Record>(
            Assert.IsType<ObservationChange.Record>(fork.Documents).Fields["a"]).Fields).Key);
        stops.Add(new("2", "a", 1));
        var child = await on.Next.ApplyAsync(null, stops[1], Sources());
        Assert.Equal("After", child.Next.Documents["a"].GetProperty("Carrier").GetString());
        Assert.Equal(2, child.Next.Documents["a"].GetProperty("Stops").Array.Length);
        Assert.Single(original);
    }

    public sealed class Normalized(string id, string carrier, Item[] stops)
    {
        public string Id { get; init; } = id;
        public string Carrier { get; init; } = carrier.ToUpperInvariant();
        public Item[] Stops { get; init; } = stops;
    }

    [Fact]
    public async Task RenameHonorsCustomConstructor()
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var carrier = branch.Optional<Carrier>(l => l.CarrierId);
        var children = branch.Children<Stop>(s => s.LoadId);
        var plan = branch.Project<Normalized>().Identity(d => d.Id)
            .Field(d => d.Carrier, carrier, c => c.Name)
            .Collection(d => d.Stops, children, s => s.Id, i => i.Id,
                item => item.Field(i => i.Rank, children, s => s.Rank)).BuildRelation(new("Normalized"));
        var first = new Carrier("x", "FIRST");
        carriers.Add(first);
        var state = (await plan.Differentiate<Load>(new(1, 5, 10))
            .ApplyAsync(null, new Load("a", "x", "US", 1), Sources())).Next;
        carriers[0] = new("x", "second");
        var update = await state.ApplyAsync(first, carriers[0], Sources());
        Assert.Equal("SECOND", update.Next.Documents["a"].GetProperty("Carrier").GetString());
    }

    [Fact]
    public async Task NestedTraversalFetchesOnlyNewKeysAndDropsUnreachableEvidence()
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var visits = branch.Children<Visit>(v => v.LoadId);
        var facilities = branch.Optional<Visit, Facility>(visits, v => v.FacilityId);
        var plan = branch.Project<Route>().Identity(d => d.Id)
            .Collection(d => d.Visits, visits, v => v.Id, i => i.Id,
                child => child.Field(i => i.Name, facilities, f => f.Name))
            .BuildRelation(new("Route"));
        var root = new Load("a", "x", "US", 1);
        var first = new Visit("1", root.Id, "east");
        var second = new Visit("2", root.Id, "east");
        var east = new Facility("east", "East");
        var west = new Facility("west", "West");
        var current = new Dictionary<string, Facility> { [east.Id] = east, [west.Id] = west };
        int reads = 0;
        var provider = new RootedPageSources()
            .Bind<Visit>((ids, _) =>
            {
                Assert.Equal(1, ++reads);
                return Task.FromResult(new[] { first, second });
            })
            .Bind<Facility>((ids, _) =>
            {
                requested.Add(Assert.Single(ids));
                return Task.FromResult(ids.Where(current.ContainsKey).Select(id => current[id]).ToArray());
            });
        var state = (await plan.Differentiate<Load>(new(1, 3, 5)).ApplyAsync(null, root, provider)).Next;
        Assert.Equal(["east"], requested);
        requested.Clear();

        var moved = first with { FacilityId = "west" };
        var failing = new RootedPageSources()
            .Bind<Visit>((_, _) => throw new InvalidOperationException("Unexpected visit read."))
            .Bind<Facility>((_, _) => throw new IOException("Offline"));
        await Assert.ThrowsAsync<IOException>(() => state.ApplyAsync(first, moved, failing));
        var invalid = new RootedPageSources()
            .Bind<Visit>((_, _) => throw new IOException("Unexpected visit read."))
            .Bind<Facility>((_, _) => Task.FromResult(new[] { east }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.ApplyAsync(first, moved, invalid));
        state = (await state.ApplyAsync(first, moved, provider)).Next;
        Assert.Equal(["west"], requested);
        requested.Clear();
        Assert.Equal(["West", "East"], Names());
        state = (await state.ApplyAsync(second, null, provider)).Next;
        current[east.Id] = east with { Name = "Renamed" };
        var detached = await state.ApplyAsync(east, current[east.Id], provider);
        Assert.Empty(detached.AffectedRoots);
        Assert.Empty(requested);
        state = (await detached.Next.ApplyAsync(null, second, provider)).Next;
        Assert.Equal(["east"], requested);
        Assert.Equal(["West", "Renamed"], Names());
        Assert.Equal(1, reads);

        string[] Names() => state.Documents[root.Id].GetProperty("Visits").Array
            .Select(item => item.GetProperty("Name").GetRequiredString()).ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    public async Task IncrementalOrderingMatchesFreshRankAndIdentitySort(int initial)
    {
        var random = new Random(400);
        var root = new Load("a", "x", "US", 1);
        for (var i = 0; i < initial; i++)
            stops.Add(new($"item.{i}", "a", i));
        var state = (await Search().Differentiate<Load>(new(1, 150, 10, ExecutionRows: 300))
            .ApplyAsync(null, root, Sources())).Next;
        for (var i = 0; i < 100; i++)
        {
            var id = $"item.{random.Next(initial + 20)}";
            var old = stops.SingleOrDefault(s => s.Id == id);
            if (old is not null) stops.Remove(old);
            var row = old is not null && random.Next(3) == 0 ? null : new Stop(id, "a", random.Next(-2, 3));
            if (row is not null) stops.Add(row);
            var update = await state.ApplyAsync(old, row, Sources());
            var expected = stops.OrderBy(s => s.Rank).ThenBy(s => s.Id, StringComparer.Ordinal)
                .Select(s => V.FromObject(new Item(s.Id, s.Rank))).ToArray();
            Assert.Equal(V.FromArray(expected), update.Next.Documents["a"].GetProperty("Stops"));
            Assert.Equal(V.FromObject(update.Next.Documents), V.Changes.Apply(V.FromObject(state.Documents), update.Documents));
            state = update.Next;
        }
    }

    [Fact]
    public async Task LargeEditsPreserveUnmaterializedForksAndStableArrayViews()
    {
        var root = new Load("a", "x", "US", 1);
        for (var i = 0; i < 64; i++) stops.Add(new($"s{i}", "a", i));
        var state = (await Search().Differentiate<Load>(new(1, 100, 10, ExecutionRows: 200))
            .ApplyAsync(null, root, Sources())).Next;
        var first = stops[0] with { Rank = 100 };
        var moved = (await state.ApplyAsync(stops[0], first, Sources())).Next;
        var items = moved.Documents["a"].GetProperty("Stops");
        Assert.Equal(64, items.GetArrayLength());
        var removed = (await moved.ApplyAsync(first, null, Sources())).Next;
        var restored = (await moved.ApplyAsync(first, stops[0], Sources())).Next;
        Assert.Equal(state.Documents["a"], restored.Documents["a"]);
        Assert.Equal(63, removed.Documents["a"].GetProperty("Stops").GetArrayLength());
        var views = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => items.Array)));
        Assert.All(views, view => Assert.True(view == items.EnumerateArray()));
        Assert.Equal(100, items.Array[^1].GetProperty("Rank").GetInt64());
        Assert.Same(state.Documents["a"].GetProperty("Stops").Array[1].Fields, items.Array[0].Fields);
    }

    [Fact]
    public async Task RankEditMovesOnlyOneChildAndPreservesItsSibling()
    {
        var root = new Load("a", "x", "US", 1);
        stops.AddRange([new("one", "a", 1), new("two", "a", 2)]);
        var state = (await Search().Differentiate<Load>(new(1, 10, 10))
            .ApplyAsync(null, root, Sources())).Next;
        var initial = state.Documents["a"].GetProperty("Stops").Array;
        var before = stops[1];
        stops[1] = before with { Rank = 0 };
        var update = await state.ApplyAsync(before, stops[1], Sources());
        var edit = Assert.Single(Children(update, "a").Edits);
        Assert.Equal(("two", 1, 0), (edit.Key, edit.From!.Value, edit.To!.Value));
        Assert.Equal("Rank", Assert.Single(Assert.IsType<ObservationChange.Record>(edit.Change).Fields).Key);
        Assert.Same(initial[0].Fields, update.Next.Documents["a"].GetProperty("Stops").Array[1].Fields);
        Assert.Equal(1, update.ReusedChildProjections);
        Assert.Equal(2, initial[1].GetProperty("Rank").GetInt64());

        var first = new Carrier("x", "New");
        carriers.Add(first);
        var joined = await update.Next.ApplyAsync(null, first, Sources());
        Assert.Equal(2, joined.ReusedChildProjections);
        var unchanged = joined.Next.Documents["a"].GetProperty("Stops").Array;
        Assert.True(unchanged == update.Next.Documents["a"].GetProperty("Stops").Array);
        Assert.Single(Assert.IsType<ObservationChange.Record>(
            Assert.IsType<ObservationChange.Record>(joined.Documents).Fields["a"]).Fields);
    }

    static ObservationChange.Collection Children(RootedUpdate<Load, Document> update, string owner)
    {
        var docs = Assert.IsType<ObservationChange.Record>(update.Documents);
        var doc = Assert.IsType<ObservationChange.Record>(docs.Fields[owner]);
        return Assert.IsType<ObservationChange.Collection>(doc.Fields["Stops"]);
    }

    [Fact]
    public void KeyedArrayEditsRoundTripMixedMovesAndRejectAmbiguousIdentities()
    {
        var random = new Random(311);
        V Rows() => V.FromArray(Enumerable.Range(0, 14).Where(_ => random.Next(3) > 0)
            .OrderBy(_ => random.Next()).Select(i => V.FromObject(new { Code = $"x.{i}", Score = random.Next(2) })).ToArray());
        var before = Rows();
        for (int i = 0; i < 200; i++)
        {
            var after = Rows();
            var edit = ObservationChange.DiffCollection(before, after, "Code");
            Assert.IsType<ObservationChange.Unchanged>(V.Changes.Diff(after, V.Changes.Apply(before, edit)));
            before = after;
        }
        var child = V.FromObject(new { Code = "x" });
        var duplicate = V.FromArray([child, child]);
        Assert.Throws<ArgumentException>(() => ObservationChange.DiffCollection(before, duplicate, "Code"));
        Assert.Throws<ArgumentException>(() => ObservationChange.DiffCollection(duplicate, before, "Code"));
        var removal = ObservationChange.DiffCollection(V.FromArray([child]), V.FromArray([]), "Code");
        Assert.Throws<ArgumentException>(() => V.Changes.Apply(V.FromArray([V.FromObject(new { Code = "y" })]), removal));
    }

    [Fact]
    public async Task SharedLookupControlsVisibilityAndMovesTheEntireGroup()
    {
        var state = Search().Differentiate<Load>(new(1, 5, 10),
            Expr.Ne(Expr.Field("Carrier"), Expr.Const(V.Null)), Expr.Field("Carrier"));
        foreach (var id in new[] { "a", "b" })
            state = (await state.ApplyAsync(null, new Load(id, "x", "US", 2), Sources())).Next;
        Assert.Empty(state.Documents);

        var first = new Carrier("x", "Old");
        carriers.Add(first);
        state = (await state.ApplyAsync(null, first, Sources())).Next;
        Assert.Equal(2, state.Groups["Old"].Fields!["Count"].GetInt64());
        carriers[0] = first with { Name = "New" };
        var move = await state.ApplyAsync(first, carriers[0], Sources());
        Assert.Equal("New", Assert.Single(move.Next.Groups).Key);
        Assert.Equal(V.FromObject(move.Next.Groups), V.Changes.Apply(V.FromObject(state.Groups), move.Groups));
        var last = carriers[0];
        carriers.Clear();
        var removal = await move.Next.ApplyAsync(last, null, Sources());
        Assert.Empty(removal.Next.Documents);
        Assert.Empty(removal.Next.Groups);
    }

    [Fact]
    public async Task EveryEditMatchesFullJoinsSortedCollectionsFilterAndGrouping()
    {
        var plan = Search();
        var state = plan.Differentiate<Load>(new(1, 10, 20),
            Expr.Gt(Expr.Field("Amount"), Expr.Const(0)), Expr.Field("Market"), Expr.Field("Amount"));

        async Task<RootedUpdate<Load, Document>> Change<T>(List<T> table, T? before, T? after,
            params string[] expected) where T : class
        {
            if (before is not null) Assert.True(table.Remove(before));
            if (after is not null) table.Add(after);
            requested.Clear();
            carrierRequests.Clear();
            var update = await state.ApplyAsync(before, after, Sources());
            Assert.Equal(expected, update.AffectedRoots.ToArray());
            if (after is Load load && before is null)
                Assert.Equal([load.Id], requested);
            else
                Assert.Empty(requested);
            if (after is Load current && (before as Load)?.CarrierId != current.CarrierId)
                Assert.Equal([current.CarrierId], carrierRequests);
            else
                Assert.Empty(carrierRequests);

            var fresh = await plan.MapInMemoryAsync(loads, sources => sources.WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull).Bind(carriers).Bind(stops));
            Assert.True(fresh.IsSuccessful);
            var visible = fresh.Rows.Where(d => d.Amount > 0).ToArray();
            var docs = visible.ToDictionary(d => d.Id, d => V.FromClrPropertyBag(d));
            var groups = visible.GroupBy(d => d.Market).ToDictionary(g => g.Key,
                g => V.FromObject(new { Count = g.LongCount(), Sum = g.Sum(d => d.Amount) }));
            Assert.Equal(V.FromObject(docs), V.FromObject(update.Next.Documents));
            Assert.Equal(V.FromObject(groups), V.FromObject(update.Next.Groups));
            Assert.Equal(V.FromObject(docs), V.Changes.Apply(V.FromObject(state.Documents), update.Documents));
            Assert.Equal(V.FromObject(groups), V.Changes.Apply(V.FromObject(state.Groups), update.Groups));
            state = update.Next;
            return update;
        }

        var a = new Load("a.1", "x", "US.W", 10);
        var b = new Load("b", "x", "US.W", 0);
        var c = new Load("c", "y", "US.W", 8);
        await Change(loads, null, a, "a.1");
        await Change(loads, null, b, "b");
        await Change(loads, null, c, "c");
        var x = new Carrier("x", "First");
        var joined = await Change(carriers, null, x, "a.1", "b");
        Assert.IsType<ObservationChange.Unchanged>(joined.Groups);
        var one = new Stop("1", a.Id, 2);
        var two = new Stop("2", a.Id, 1);
        await Change(stops, null, one, a.Id);
        await Change(stops, null, two, a.Id);
        await Change(stops, one, one = one with { Rank = 0 }, a.Id);
        var transfer = await Change(stops, two, two = two with { LoadId = b.Id }, a.Id, b.Id);
        Assert.IsType<ObservationChange.Remove>(Assert.Single(Children(transfer, a.Id).Edits).Change);
        await Change(stops, one, null, a.Id);
        await Change(loads, b, b = b with { Amount = 6 }, b.Id);
        await Change(loads, a, a = a with { Market = "EU", Amount = 7 }, a.Id);
        await Change(carriers, x, null, a.Id, b.Id);
        var silent = await Change(loads, b, b = b with { CarrierId = "z" }, b.Id);
        Assert.IsType<ObservationChange.Unchanged>(silent.Documents);
        await Change(carriers, null, x, a.Id);
        await Change(carriers, null, new Carrier("z", "Second"), b.Id);
        await Change(loads, a, a = a with { Amount = -1 }, a.Id);
        await Change(loads, b, null, b.Id);
        await Change(stops, two, null);
        await Change(loads, c, null, c.Id);
        Assert.Empty(state.Groups);
    }

    [Fact]
    public async Task FailedRefreshAndOverflowPreserveOriginalSnapshot()
    {
        var empty = Search().Differentiate<Load>(new(1, 1, 10),
            groupBy: Expr.Field("Market"), sum: Expr.Field("Amount"));
        var root = new Load("a", "x", "west", long.MaxValue);
        var state = (await empty.ApplyAsync(null, root, Sources())).Next;
        Assert.Empty(empty.Documents);
        await Assert.ThrowsAsync<OverflowException>(() =>
            state.ApplyAsync(null, new Load("b", "y", "west", 1), Sources()));
        await Assert.ThrowsAsync<ArgumentException>(() => state.ApplyAsync(null, root, Sources()));
        stops.Add(new("1", "a", 2));
        var first = (await state.ApplyAsync(null, stops[0], Sources())).Next;
        stops.Add(new("2", "a", 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.ApplyAsync(null, stops[1], Sources()));
        stops.RemoveAt(1);
        await Assert.ThrowsAsync<ArgumentException>(() => first.ApplyAsync(null, stops[0], Sources()));
        await Assert.ThrowsAsync<ArgumentException>(() => first.ApplyAsync(stops[0] with { Rank = 9 }, null, Sources()));
        var removed = stops[0];
        stops.Clear();
        var retry = await first.ApplyAsync(removed, null, Sources());
        Assert.IsType<ObservationChange.Record>(retry.Documents);
        Assert.IsType<ObservationChange.Unchanged>(retry.Groups);
        Assert.Single(state.Documents);
        var moved = await state.ApplyAsync(root, root with { Id = "b" }, Sources());
        Assert.Equal(["a", "b"], moved.AffectedRoots.ToArray());
        Assert.IsType<ObservationChange.Unchanged>(moved.Groups);
    }
}
