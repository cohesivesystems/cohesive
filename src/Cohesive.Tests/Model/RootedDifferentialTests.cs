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

    RootedPageSources Sources() => new RootedPageSources()
        .Bind<Carrier>((ids, _) => Task.FromResult(carriers.Where(c => ids.Contains(c.Id)).ToArray()))
        .Bind<Stop>((ids, _) =>
        {
            requested.AddRange(ids);
            return Task.FromResult(stops.Where(s => ids.Contains(s.LoadId)).ToArray());
        });

    [Fact]
    public async Task IncrementalOrderingMatchesFreshRankAndIdentitySort()
    {
        var random = new Random(400);
        var root = new Load("a", "x", "US", 1);
        var state = (await Search().Differentiate<Load>(new(1, 50, 10))
            .ApplyAsync(null, root, Sources())).Next;
        for (var i = 0; i < 100; i++)
        {
            var id = $"item.{random.Next(20)}";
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
            var update = await state.ApplyAsync(before, after, Sources());
            Assert.Equal(expected, update.AffectedRoots.ToArray());
            Assert.Equal(expected.Where(id => loads.Any(l => l.Id == id)), requested);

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
        stops.AddRange([new("1", "a", 2), new("2", "a", 1)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.ApplyAsync(null, stops[0], Sources()));
        stops.RemoveAt(1);
        var retry = await state.ApplyAsync(null, stops[0], Sources());
        Assert.IsType<ObservationChange.Record>(retry.Documents);
        Assert.IsType<ObservationChange.Unchanged>(retry.Groups);
        Assert.Single(state.Documents);
        var moved = await state.ApplyAsync(root, root with { Id = "b" }, Sources());
        Assert.Equal(["a", "b"], moved.AffectedRoots.ToArray());
        Assert.IsType<ObservationChange.Unchanged>(moved.Groups);
    }
}
