using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Tests;

public sealed class RootedPageTests
{
    public sealed record Load(string Id);
    public sealed record Stop(string Id, string LoadId, string FacilityId);
    public sealed record Facility(string Id, string Name);
    public sealed record Item(string Id, string? Name);
    public sealed record Route(string Id, IReadOnlyList<Item> Stops);

    static RootedRelation<Route> Routes()
    {
        var author = RelationQuery.Expression();
        var loads = author.Source<Load>();
        var stops = author.TraverseInverse(loads.Node, loads.Binding,
            author.Relationship<Stop, Load>(s => s.LoadId, id: new("Stop.Load")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var facilities = author.Traverse(stops, stops.Binding,
            author.Relationship<Stop, Facility>(s => s.FacilityId, id: new("Stop.Facility")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        return author.SingleOrDefault<Route>().From(facilities, loads, l => l.Id)
            .Identity(r => r.Id)
            .Collection(r => r.Stops, stops, s => s.Id, i => i.Id,
                child => child.Field(i => i.Name, facilities, f => f.Name))
            .BuildRelation(new("Route"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadersReceiveIndependentOrdinalKeysWithoutReorderingRoots(bool retain)
    {
        Load[] roots = [new("Ω"), new("a"), new("Z")];
        var requests = new List<IReadOnlyList<string>>();
        var sources = new RootedPageSources()
            .Bind<Stop>((keys, _) =>
            {
                requests.Add(keys);
                return Task.FromResult<Stop[]>([
                    new("1", "Ω", "a"), new("2", "a", "Ω"),
                    new("3", "Z", "a"), new("4", "Z", "Z")]);
            })
            .Bind<Facility>((keys, _) =>
            {
                requests.Add(keys);
                return Task.FromResult<Facility[]>([]);
            });

        var page = await Routes().ReadPageAsync(roots, sources, new RootedPageLimits(3, 4, 7), _ => retain, default);

        Assert.Equal(2, requests.Count);
        Assert.NotSame(requests[0], requests[1]);
        Assert.All(requests, keys => Assert.Equal(["Z", "a", "Ω"], keys));
        Assert.Equal(["Ω", "a", "Z"], roots.Select(root => root.Id));
        Assert.Equal(["Z", "a", "Ω"], page.Rows.Select(row => row.Id));
    }

    [Fact]
    public void ChangeKeysFollowLookupDirectionAndDeduplicateUnchangedOwners()
    {
        var routes = Routes();
        Assert.Contains(nameof(Load), Assert.Throws<ArgumentException>(() => routes.TraversalInput<Load>()).Message);
        Assert.Contains(nameof(Item), Assert.Throws<ArgumentException>(() => routes.TraversalInput<Item>()).Message);
        var stop = new Stop("s", "a", "f");
        Assert.Equal(["a", "b"], routes.ChangeKeys(stop, stop with { LoadId = "b" }));
        Assert.Equal(["a"], routes.ChangeKeys(stop, stop with { FacilityId = "g" }));
        Assert.Equal(["f"], routes.ChangeKeys(null, new Facility("f", "New")));
        Assert.Equal(["a"], routes.ChangeKeys(new Load("a"), null));
        Assert.Throws<ArgumentException>(() => routes.ChangeKeys<Stop>(null, null));
        Assert.Throws<ArgumentException>(() => routes.ChangeKeys(null, new Item("x", null)));
    }

    [Fact]
    public async Task SharedLeavesMissingLeavesAndEmptyOwnersRetainLookupDependencies()
    {
        var sources = new RootedPageSources()
            .Bind<Facility>((keys, _) =>
            {
                Assert.Equal(["f", "missing"], keys);
                return Task.FromResult<Facility[]>([new("f", "Dock")]);
            })
            .Bind<Stop>((keys, _) =>
            {
                Assert.Equal(["a", "b", "c"], keys);
                return Task.FromResult<Stop[]>([new("1", "a", "f"), new("2", "b", "f"), new("3", "a", "missing")]);
            });
        var routes = Routes();
        var page = await routes.ReadPageAsync<Load>([new("c"), new("a"), new("b")], sources, new(100, 100, 100));
        Assert.Equal(["a", "b", "c"], page.Rows.Select(r => r.Id));
        Assert.Equal([new Item("1", "Dock"), new Item("3", null)], page.Rows[0].Stops);
        Assert.Equal(new Item("2", "Dock"), Assert.Single(page.Rows[1].Stops));
        Assert.Empty(page.Rows[2].Stops);
        Assert.Equal(6, page.Dependencies.Count);
        Assert.Contains(new("c", routes.TraversalInput<Stop>(), "c"), page.Dependencies);
        Assert.Contains(new("a", routes.TraversalInput<Facility>(), "missing"), page.Dependencies);
        Assert.Equal(["a", "b"], page.Dependencies.Where(d => d.Key == "f").Select(d => d.Root).Order());
    }

    [Fact]
    public async Task LargePagesRetainDistinctRootsAndSharedMissingTargets()
    {
        var routes = Routes();
        var roots = Enumerable.Range(0, 257).Select(i => new Load($"r{i:D3}")).ToArray();
        var sources = new RootedPageSources()
            .Bind<Stop>((keys, _) =>
            {
                Assert.Equal(roots.Select(r => r.Id), keys);
                return Task.FromResult(keys.Select(id => new Stop("s" + id, id, "shared")).ToArray());
            })
            .Bind<Facility>((keys, _) =>
            {
                Assert.Equal(["shared"], keys);
                return Task.FromResult<Facility[]>([]);
            });
        var limits = new RootedPageLimits(roots.Length, roots.Length, 2 * roots.Length);
        var page = await routes.ReadPageAsync(roots, sources, limits);
        Assert.Equal(roots.Length, page.Rows.Count);
        Assert.All(page.Rows, row => Assert.Null(Assert.Single(row.Stops).Name));
        Assert.Equal(roots.Select(r => r.Id),
            page.Dependencies.Where(d => d.Key == "shared").Select(d => d.Root).Order(StringComparer.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync(roots, sources, limits with { Dependencies = limits.Dependencies - 1 }));
    }

    [Fact]
    public async Task RepeatedVisitsAndSharedMissingTargetsCountOncePerRoot()
    {
        var routes = Routes();
        Load[] roots = [new("a"), new("b"), new("c")];
        var sources = new RootedPageSources()
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([
                new("1", "a", "missing"), new("2", "a", "missing"), new("3", "b", "missing"),
                new("4", "c", "missing"), new("5", "b", "missing")]))
            .Bind<Facility>((keys, _) =>
            {
                Assert.Equal(["missing"], keys);
                return Task.FromResult<Facility[]>([]);
            });
        var page = await routes.ReadPageAsync(roots, sources, new(3, 5, 6));
        Assert.Equal(6, page.Dependencies.Count);
        Assert.Equal(["a", "b", "c"], page.Dependencies.Where(d => d.Key == "missing").Select(d => d.Root).Order());
        Assert.Equal([2, 2, 1], page.Rows.Select(row => row.Stops.Count));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync(roots, sources, new(3, 5, 5)));
    }

    [Fact]
    public async Task SourceLookupsRetainOnlyStoredEdgesButCountEveryDistinctOwner()
    {
        var routes = Routes();
        Load[] roots = [new("a"), new("b"), new("c")];
        var sources = new RootedPageSources()
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([
                new("1", "a", "missing"), new("2", "b", "missing"), new("3", "b", "missing"),
                new("4", "a", "missing"), new("5", "c", "missing")]))
            .Bind<Facility>((_, _) => Task.FromResult<Facility[]>([]));
        var limits = new RootedPageLimits(3, 5, 6);
        var facility = routes.TraversalInput<Facility>();
        var mixed = await routes.ReadPageAsync(roots, sources, limits, id => id == facility, default);
        Assert.Equal(["a", "b", "c"], mixed.Dependencies.Select(d => d.Root).Order());
        Assert.All(mixed.Dependencies, d => Assert.Equal(facility, d.Input));

        var direct = await routes.ReadPageAsync(roots, sources, limits, _ => false, default);
        Assert.Empty(direct.Dependencies);
        Assert.Equal([2, 2, 1], direct.Rows.Select(row => row.Stops.Count));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync(roots, sources, limits with { Dependencies = 5 }, _ => false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync(roots, sources, limits with { Dependencies = 5 }, id => id == facility, default));
    }

    [Fact]
    public async Task PageLimitsFailClosedAndEmptyBranchesSkipReaders()
    {
        var routes = Routes();
        var sources = new RootedPageSources()
            .Bind<Stop>((keys, _) => Task.FromResult<Stop[]>(keys.Contains("a") ? [new("1", "a", "f")] : []))
            .Bind<Facility>((_, _) => throw new Exception("Unexpected leaf read"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync<Load>([new("a")], sources, new(1, 1, 1)));
        var page = await routes.ReadPageAsync<Load>([new("b")], sources, new(10, 10, 10));
        Assert.Empty(Assert.Single(page.Rows).Stops);
        Assert.Equal(new RootDependency("b", routes.TraversalInput<Stop>(), "b"), Assert.Single(page.Dependencies));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            routes.ReadPageAsync<Load>([new("a"), new("b")], sources, new(1, 1, 1)));
    }

    [Fact]
    public async Task OneRootCanHaveMultipleRowsAndDependenciesWithIndependentLimits()
    {
        var routes = Routes();
        var sources = new RootedPageSources()
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([new("1", "a", "f"), new("2", "a", "g")]))
            .Bind<Facility>((_, _) => Task.FromResult<Facility[]>([]));
        Load[] roots = [new("a")];
        var limits = new RootedPageLimits(Roots: 1, SourceRows: 2, Dependencies: 3);
        var page = await routes.ReadPageAsync(roots, sources, limits);
        Assert.Equal(3, page.Dependencies.Count);
        Assert.Equal(2, Assert.Single(page.Rows).Stops.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync(roots, sources, limits with { SourceRows = 1 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync(roots, sources, limits with { Dependencies = 2 }));
    }

    [Fact]
    public async Task CanonicalEvaluationDoesNotEnumerateRootsAgainForEvidence()
    {
        var reads = 0;
        IEnumerable<Load> Roots()
        {
            Assert.Equal(1, ++reads);
            yield return new("a");
        }

        var sources = new RootedPageSources()
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([new("1", "a", "f")]))
            .Bind<Facility>((_, _) => Task.FromResult<Facility[]>([new("f", "Dock")]));
        var page = await Routes().ReadPageAsync(Roots(), sources, new(1, 1, 2));
        Assert.Equal(new Item("1", "Dock"), Assert.Single(Assert.Single(page.Rows).Stops));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task InvalidPagesFailBeforePublication()
    {
        var routes = Routes();
        var sources = new RootedPageSources()
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([new("1", "outside", "f")]))
            .Bind<Facility>((_, _) => throw new Exception("Unexpected leaf read"));
        Load[] roots = [new("a")];
        await Assert.ThrowsAsync<InvalidOperationException>(() => routes.ReadPageAsync(roots, sources, new(10, 10, 10)));
        await Assert.ThrowsAsync<ArgumentException>(() => routes.ReadPageAsync(roots.Concat(roots), sources, new(10, 10, 10)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => routes.ReadPageAsync(roots, sources, new(10, 10, 10), new(true)));
        Assert.Empty((await routes.ReadPageAsync(Array.Empty<Load>(), sources, new(10, 10, 10))).Rows);
    }
}
