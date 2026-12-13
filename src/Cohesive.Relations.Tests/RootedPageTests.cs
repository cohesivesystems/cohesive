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

    [Fact]
    public void ChangeKeysFollowLookupDirectionAndDeduplicateUnchangedOwners()
    {
        var routes = Routes();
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
        var page = await Routes().ReadPageAsync<Load>([new("c"), new("a"), new("b")], sources, 100);
        Assert.Equal(["a", "b", "c"], page.Rows.Select(r => r.Id));
        Assert.Equal([new Item("1", "Dock"), new Item("3", null)], page.Rows[0].Stops);
        Assert.Equal(new Item("2", "Dock"), Assert.Single(page.Rows[1].Stops));
        Assert.Empty(page.Rows[2].Stops);
        Assert.Equal(6, page.Dependencies.Count);
        Assert.Contains(new("c", typeof(Stop), "c"), page.Dependencies);
        Assert.Contains(new("a", typeof(Facility), "missing"), page.Dependencies);
        Assert.Equal(["a", "b"], page.Dependencies.Where(d => d.Key == "f").Select(d => d.Root).Order());
    }

    [Fact]
    public async Task PageLimitsFailClosedAndEmptyBranchesSkipReaders()
    {
        var routes = Routes();
        var sources = new RootedPageSources()
            .Bind<Stop>((keys, _) => Task.FromResult<Stop[]>(keys.Contains("a") ? [new("1", "a", "f")] : []))
            .Bind<Facility>((_, _) => throw new Exception("Unexpected leaf read"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            routes.ReadPageAsync<Load>([new("a")], sources, 1));
        var page = await routes.ReadPageAsync<Load>([new("b")], sources, 10);
        Assert.Empty(Assert.Single(page.Rows).Stops);
        Assert.Equal(new RootDependency("b", typeof(Stop), "b"), Assert.Single(page.Dependencies));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            routes.ReadPageAsync<Load>([new("a"), new("b")], sources, 1));
    }

    [Fact]
    public async Task InvalidPagesFailBeforePublication()
    {
        var routes = Routes();
        var sources = new RootedPageSources()
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([new("1", "outside", "f")]))
            .Bind<Facility>((_, _) => throw new Exception("Unexpected leaf read"));
        Load[] roots = [new("a")];
        await Assert.ThrowsAsync<InvalidOperationException>(() => routes.ReadPageAsync(roots, sources, 10));
        await Assert.ThrowsAsync<ArgumentException>(() => routes.ReadPageAsync(roots.Concat(roots), sources, 10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => routes.ReadPageAsync(roots, sources, 10, new(true)));
        Assert.Empty((await routes.ReadPageAsync(Array.Empty<Load>(), sources, 10)).Rows);
    }
}
