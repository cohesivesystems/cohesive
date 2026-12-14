using System.Text.Json;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Diagnostics;

namespace Cohesive.Relations.Tests;

public sealed class IndependentCollectionPageTests
{
    public sealed record Root(string Id);
    public sealed record Visit(string Id, string Owner, int Position, string Place);
    public sealed record Place(string Id, string Name);
    public sealed record Note(string Id, string Owner, string Name);
    public sealed record Entry(string Id, int Position, string? Name);
    public sealed record Label(string Id, string Name);
    public sealed record Document(string Id, IReadOnlyList<Entry> Visits, IReadOnlyList<Label> Notes);

    static RootedRelation<Document> Plan(bool useNameAsKey = false, bool crossBranch = false)
    {
        var roots = RelationQuery.Expression().Rooted<Root>(r => r.Id);
        var visits = roots.Children<Visit>(v => v.Owner);
        var places = roots.Optional<Visit, Place>(visits, v => v.Place);
        var notes = roots.Children<Note>(n => n.Owner);
        var mapping = roots.Project<Document>().Identity(d => d.Id)
            .Collection(d => d.Visits, visits, v => v.Id, e => e.Id, child =>
            {
                child.Field(e => e.Position, visits, v => v.Position).OrderBy(e => e.Position);
                child.Field(e => e.Name, places, p => p.Name);
            });
        if (crossBranch)
            mapping.Collection(d => d.Notes, notes, n => n.Id, l => l.Id,
                child => child.Field(l => l.Name, visits, v => v.Id));
        else if (useNameAsKey)
            mapping.Collection(d => d.Notes, notes, n => n.Name, l => l.Id,
                child => child.Field(l => l.Name, notes, n => n.Id));
        else
            mapping.Collection(d => d.Notes, notes, n => n.Id, l => l.Id,
                child => child.Field(l => l.Name, notes, n => n.Name));
        return mapping.BuildRelation(new("Independent"));
    }

    [Theory]
    [InlineData(0, 3, false)]
    [InlineData(3, 0, false)]
    [InlineData(3, 5, false)]
    [InlineData(8, 7, true)]
    public async Task PageMatchesFlatEvaluation(int visitCount, int noteCount, bool missing)
    {
        Root[] roots = [new("z"), new("a")];
        var visits = Enumerable.Range(0, visitCount)
            .Select(i => new Visit(i.ToString(), "a", i % 2, missing && i == 1 ? "missing" : "p")).Reverse().ToArray();
        var notes = Enumerable.Range(0, noteCount)
            .Select(i => new Note(i.ToString(), "a", $"text {i}")).Reverse().ToArray();
        Place[] places = visitCount == 0 ? [] : [new("p", "Shared")];
        var reads = 0;
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => { reads++; return Task.FromResult(visits); })
            .Bind<Place>((_, _) => { reads++; return Task.FromResult(places); })
            .Bind<Note>((_, _) => { reads++; return Task.FromResult(notes); });
        var plan = Plan();
        var page = await plan.ReadPageAsync(roots, sources, new(2, 10, 10));
        var canonical = await plan.EvaluateInMemoryAsync(roots, s => s
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
            .Bind(visits).Bind(places).Bind(notes));
        Assert.Equal(JsonSerializer.Serialize(plan.Materialize(canonical)), JsonSerializer.Serialize(page.Rows));
        Assert.Equal(visitCount == 0 ? 2 : 3, reads);
        Assert.Contains(new("z", plan.TraversalInput<Note>(), "z"), page.Dependencies);
        if (missing) Assert.Contains(new("a", plan.TraversalInput<Place>(), "missing"), page.Dependencies);
    }

    [Fact]
    public async Task MissingOptionalTargetDoesNotMultiplyIndependentCollections()
    {
        Root[] roots = [new("a")];
        var visits = Enumerable.Range(0, 10)
            .Select(i => new Visit($"v{i}", "a", i, i == 1 ? "missing" : "p")).ToArray();
        var notes = Enumerable.Range(0, 10).Select(i => new Note($"n{i}", "a", "text")).ToArray();
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult(visits))
            .Bind<Place>((_, _) => Task.FromResult<Place[]>([new("p", "Shared")]))
            .Bind<Note>((_, _) => Task.FromResult(notes));
        var plan = Plan();
        // 1 root + 10 visits + 10 lookup occurrences + 10 notes. A product would exceed the bound.
        var page = await plan.ReadPageAsync(roots, sources, new(1, 10, 10, ExecutionRows: 31));
        var doc = Assert.Single(page.Rows);
        Assert.Equal(10, doc.Notes.Count);
        Assert.Equal(10, doc.Visits.Count);
        Assert.Equal("Shared", doc.Visits[0].Name);
        Assert.Null(doc.Visits[1].Name);
        Assert.Equal("Shared", doc.Visits[2].Name);
        Assert.Contains(new("a", plan.TraversalInput<Place>(), "missing"), page.Dependencies);
    }

    public sealed record Catalog(string Id, string? Publisher);
    public sealed record Publisher(string Id, string Country);
    public sealed record Country(string Id, string Name);
    public sealed record Card(string Id, string? Country, IReadOnlyList<Label> Notes, IReadOnlyList<Label> Places);

    [Fact]
    public async Task AbsentIntermediateClearsDescendantsWithoutLosingOtherBranches()
    {
        var catalogs = RelationQuery.Expression().Rooted<Catalog>(c => c.Id);
        var publishers = catalogs.Optional<Publisher>(c => c.Publisher);
        var countries = catalogs.Optional<Publisher, Country>(publishers, p => p.Country);
        var notes = catalogs.Children<Note>(n => n.Owner);
        var places = catalogs.Children<Visit>(v => v.Owner);
        var plan = catalogs.Project<Card>().Identity(c => c.Id)
            .Field(c => c.Country, countries, c => c.Name)
            .Collection(c => c.Notes, notes, n => n.Id, l => l.Id, b => b.Field(l => l.Name, notes, n => n.Name))
            .Collection(c => c.Places, places, v => v.Id, l => l.Id, b => b.Field(l => l.Name, places, v => v.Place))
            .BuildRelation(new("Catalog"));
        Catalog[] roots = [new("a", "p"), new("b", "missing"), new("c", null)];
        Publisher[] companies = [new("p", "us")];
        Country[] regions = [new("us", "USA")];
        Note[] rows = [new("n", "b", "text")];
        Visit[] visits = [new("v", "b", 1, "here")];
        var sources = new RootedPageSources()
            .Bind<Publisher>((_, _) => Task.FromResult(companies))
            .Bind<Country>((_, _) => Task.FromResult(regions))
            .Bind<Note>((_, _) => Task.FromResult(rows))
            .Bind<Visit>((_, _) => Task.FromResult(visits));
        var page = await plan.ReadPageAsync(roots, sources, new(3, 10, 30));
        var canonical = await plan.EvaluateInMemoryAsync(roots, s => s
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
            .Bind(companies).Bind(regions).Bind(rows).Bind(visits));
        Assert.Equal(JsonSerializer.Serialize(plan.Materialize(canonical)), JsonSerializer.Serialize(page.Rows));
        Assert.Contains(new("b", plan.TraversalInput<Publisher>(), "missing"), page.Dependencies);
        Assert.DoesNotContain(new RootDependency("b", plan.TraversalInput<Country>(), "us"), page.Dependencies);
    }

    [Fact]
    public async Task ConflictingChildKeysFailAndSharedLookupsCountPerOccurrence()
    {
        Root[] roots = [new("a")];
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult<Visit[]>([new("1", "a", 0, "p"), new("2", "a", 0, "p")]))
            .Bind<Place>((_, _) => Task.FromResult<Place[]>([new("p", "Shared")]))
            .Bind<Note>((_, _) => Task.FromResult<Note[]>([new("b", "a", "same"), new("c", "a", "same")]));
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Plan(useNameAsKey: true).ReadPageAsync(roots, sources, new(1, 2, 3)));
        Assert.Contains("conflicting", conflict.Message);
        // A note that reads from its sibling cannot be assembled independently. Each
        // note sees two different visit IDs, which must still be reported as a conflict.
        var sibling = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Plan(crossBranch: true).ReadPageAsync(roots, sources, new(1, 2, 3)));
        Assert.Contains("conflicting", sibling.Message);
        var plan = Plan();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            plan.ReadPageAsync(roots, sources, new(1, 2, 3, ExecutionRows: 6)));
        var page = await plan.ReadPageAsync(roots, sources, new(1, 2, 3, ExecutionRows: 7));
        Assert.Equal(2, Assert.Single(page.Rows).Visits.Count);
    }
}
