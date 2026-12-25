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

    public sealed record WideVisit(string Id, string Owner, long Position);
    public sealed record WideEntry(string Id, long Position);
    public sealed record WideDocument(string Id, IReadOnlyList<WideEntry> Visits, IReadOnlyList<Label> Notes);

    [Fact]
    public async Task WideOrderKeysUseTheGeneralReaderWithoutNarrowing()
    {
        var roots = RelationQuery.Expression().Rooted<Root>(r => r.Id);
        var visits = roots.Children<WideVisit>(v => v.Owner);
        var notes = roots.Children<Note>(n => n.Owner);
        var plan = roots.Project<WideDocument>().Identity(d => d.Id)
            .Collection(d => d.Visits, visits, v => v.Id, e => e.Id,
                child => child.Field(e => e.Position, visits, v => v.Position).OrderBy(e => e.Position))
            .Collection(d => d.Notes, notes, n => n.Id, l => l.Id,
                child => child.Field(l => l.Name, notes, n => n.Name))
            .BuildRelation(new("WideOrder"));
        plan.ProbeTypedPages = true;
        Assert.False(plan.SupportsTypedPages);
        var sources = new RootedPageSources()
            .Bind<WideVisit>((_, _) => Task.FromResult<WideVisit[]>([new("x", "a", long.MaxValue), new("y", "a", 1)]))
            .Bind<Note>((_, _) => Task.FromResult<Note[]>([]));
        var page = await plan.ReadPageAsync<Root>([new("a")], sources, new(1, 2, 4));
        Assert.Equal(["y", "x"], Assert.Single(page.Rows).Visits.Select(v => v.Id));
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingOptionalTargetDoesNotMultiplyIndependentCollections(bool typed)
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
        plan.ProbeTypedPages = typed;
        if (typed) Assert.True(plan.SupportsTypedPages);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbsentIntermediateClearsDescendantsWithoutLosingOtherBranches(bool typed)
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
        plan.ProbeTypedPages = typed;
        if (typed) Assert.True(plan.SupportsTypedPages);
        var page = await plan.ReadPageAsync(roots, sources, new(3, 10, 30));
        var canonical = await plan.EvaluateInMemoryAsync(roots, s => s
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
            .Bind(companies).Bind(regions).Bind(rows).Bind(visits));
        Assert.Equal(JsonSerializer.Serialize(plan.Materialize(canonical)), JsonSerializer.Serialize(page.Rows));
        Assert.Contains(new("b", plan.TraversalInput<Publisher>(), "missing"), page.Dependencies);
        Assert.DoesNotContain(new RootDependency("b", plan.TraversalInput<Country>(), "us"), page.Dependencies);
    }

    [Fact]
    public async Task CompiledReadersKeepForwardTargetsLocalToEachPage()
    {
        var plan = Plan();
        plan.ProbeTypedPages = true;
        Assert.True(plan.SupportsTypedPages);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        async Task Check(int i)
        {
            var sources = new RootedPageSources()
                .Bind<Visit>((_, _) => Task.FromResult<Visit[]>([new("v", "a", i, "p")]))
                .Bind<Note>((_, _) => Task.FromResult<Note[]>([new("n", "a", $"note{i}")]))
                .Bind<Place>(async (_, ct) =>
                {
                    if (Interlocked.Increment(ref count) == 8) ready.SetResult();
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return [new("p", $"place{i}")];
                });
            var page = await plan.ReadPageAsync<Root>([new("a")], sources, new(1, 1, 10));
            var document = Assert.Single(page.Rows);
            Assert.Equal(new Entry("v", i, $"place{i}"), Assert.Single(document.Visits));
            Assert.Equal(new Label("n", $"note{i}"), Assert.Single(document.Notes));
        }
        await Task.WhenAll(Enumerable.Range(0, 8).Select(Check));
    }

    [Fact]
    public async Task CompiledReaderPreservesInvalidInputDiagnostics()
    {
        var plan = Plan();
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult<Visit[]>([new("v", "a", 1, "p")]))
            .Bind<Note>((_, _) => Task.FromResult<Note[]>([new("n", "a", null!)]))
            .Bind<Place>((_, _) => Task.FromResult<Place[]>([new("p", "place")]));
        async Task<ArgumentException> Invalid(bool typed)
        {
            plan.ProbeTypedPages = typed;
            return await Assert.ThrowsAsync<ArgumentException>(async () =>
                await plan.ReadPageAsync<Root>([new("a")], sources, new(1, 1, 10)));
        }
        Assert.Equal((await Invalid(false)).Message, (await Invalid(true)).Message);
    }

    public sealed record MutableVisit(string Id, string Owner, string Place)
    {
        public int Position { get; set; }
    }

    [Fact]
    public async Task TypedPagesPreserveValuesWhenALaterReaderMutatesTheSource()
    {
        var roots = RelationQuery.Expression().Rooted<Root>(r => r.Id);
        var visits = roots.Children<MutableVisit>(v => v.Owner);
        var places = roots.Optional<MutableVisit, Place>(visits, v => v.Place);
        var notes = roots.Children<Note>(n => n.Owner);
        var plan = roots.Project<Document>().Identity(d => d.Id)
            .Collection(d => d.Visits, visits, v => v.Id, e => e.Id, child =>
            {
                child.Field(e => e.Position, visits, v => v.Position);
                child.Field(e => e.Name, places, p => p.Name);
            })
            .Collection(d => d.Notes, notes, n => n.Id, l => l.Id,
                child => child.Field(l => l.Name, notes, n => n.Name))
            .BuildRelation(new("MutableInput"));

        async Task<int> Position(bool typed, bool missing = false)
        {
            plan.ProbeTypedPages = typed;
            var reads = 0;
            var visit = new MutableVisit("v", "a", "p") { Position = 1 };
            var sources = new RootedPageSources()
                .Bind<MutableVisit>((_, _) => Task.FromResult(new[] { visit }))
                .Bind<Note>((_, _) => Task.FromResult(Array.Empty<Note>()))
                .Bind<Place>((_, _) =>
                {
                    reads++;
                    visit.Position = 99;
                    if (missing) return Task.FromResult(Array.Empty<Place>());
                    return Task.FromResult<Place[]>([new("p", "Depot")]);
                });
            var page = await plan.ReadPageAsync<Root>([new("a")], sources, new(1, 1, 10));
            Assert.Equal(1, reads);
            return Assert.Single(Assert.Single(page.Rows).Visits).Position;
        }

        Assert.Equal(1, await Position(false));
        Assert.True(plan.SupportsTypedPages);
        Assert.Equal(1, await Position(true));
        Assert.Equal(1, await Position(true, missing: true));
    }

    [Fact]
    public async Task TypedProbeMatchesCanonicalOrderGapsAndDependencies()
    {
        Root[] roots = [new("b"), new("a"), new("empty")];
        Visit[] visits = [new("z", "a", 1, "p"), new("c", "b", 0, "p"),
            new("a", "a", 1, "absent"), new("d", "a", -1, "p")];
        Place[] places = [new("p", "Depot")];
        Note[] notes = [new("n", "b", "local")];
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult(visits))
            .Bind<Place>((_, _) => Task.FromResult(places))
            .Bind<Note>((_, _) => Task.FromResult(notes));
        var plan = Plan();
        var expected = await plan.ReadPageAsync(roots, sources, new(3, 4, 20));
        plan.ProbeTypedPages = true;
        var actual = await plan.ReadPageAsync(roots, sources, new(3, 4, 20));
        var canonical = await plan.EvaluateInMemoryAsync(roots, s => s
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
            .Bind(visits).Bind(places).Bind(notes));
        Assert.Equal(JsonSerializer.Serialize(plan.Materialize(canonical)), JsonSerializer.Serialize(actual.Rows));
        Assert.Equal(expected.Dependencies, actual.Dependencies);
        Assert.Equal(["d", "a", "z"], actual.Rows[0].Visits.Select(v => v.Id));
        Assert.Null(actual.Rows[0].Visits[1].Name);
        Assert.Empty(actual.Rows[2].Visits);

        places = [new("p", "First"), new("p", "Second")];
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await plan.ReadPageAsync(roots, sources, new(3, 4, 20)));
        places = [new("unexpected", "Wrong")];
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await plan.ReadPageAsync(roots, sources, new(3, 4, 20)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceBackedPagesKeepOwnersAndValidateEachInputIndependently(bool typed)
    {
        var plan = Plan();
        plan.ProbeTypedPages = typed;
        Root[] roots = [new("b"), new("empty"), new("a")];
        Visit[] visits = [new("v", "a", 2, "v"), new("b1", "b", 1, "v"), new("a1", "a", 1, "v")];
        Note[] notes = [new("v", "b", "Note")];
        Place[] places = [new("v", "Shared")];
        var sources = new RootedPageSources()
            .Bind<Visit>((keys, _) =>
            {
                Assert.Equal(["a", "b", "empty"], keys);
                return Task.FromResult(visits);
            })
            .Bind<Note>((_, _) => Task.FromResult(notes))
            .Bind<Place>((_, _) => Task.FromResult(places));
        var limits = new RootedPageLimits(3, 3, 8, ConcurrentReads: 4);
        Task<RootedPage<Document>> Read() => plan.ReadPageAsync(roots, sources, limits, _ => false, default);
        var page = await Read();
        Assert.Empty(page.Dependencies);
        Assert.Equal(["a1", "v"], page.Rows[0].Visits.Select(v => v.Id));
        Assert.Equal("Shared", Assert.Single(page.Rows[1].Visits).Name);
        Assert.Equal("Note", Assert.Single(page.Rows[1].Notes).Name);
        Assert.Empty(page.Rows[2].Visits);
        Assert.Empty(page.Rows[2].Notes);

        // IDs may coincide across inputs. Duplicates within a single input still fail.
        places = [new("v", "First"), new("v", "Second")];
        await Assert.ThrowsAsync<ArgumentException>(Read);
        places = [new("not-requested", "Outside")];
        await Assert.ThrowsAsync<InvalidOperationException>(Read);
        places = [new("v", "Shared")];
        notes = [new("n", "outside", "Wrong owner")];
        await Assert.ThrowsAsync<InvalidOperationException>(Read);
    }

    [Fact]
    public async Task ReusedBuffersPreserveOrderingAndSeparateOwners()
    {
        var plan = Plan();
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult<Visit[]>([
                new("z", "a", int.MinValue, "first"), new("a", "a", int.MaxValue, "last"),
                new("2", "a", 0, "shared"), new("10", "a", 0, "shared"),
                new("c1", "c", 1, "first")]))
            .Bind<Place>((_, _) => Task.FromResult<Place[]>([
                new("first", "Dock"), new("last", "Port"), new("shared", "Depot")]))
            .Bind<Note>((_, _) => Task.FromResult<Note[]>([
                new("n", "a", "Alpha"), new("m", "b", "Beta")]));
        var page = await plan.ReadPageAsync<Root>([new("c"), new("a"), new("b")], sources, new(3, 5, 10));
        Assert.Collection(page.Rows,
            a =>
            {
                Assert.Equal(["z", "10", "2", "a"], a.Visits.Select(v => v.Id));
                Assert.Equal(["Dock", "Depot", "Depot", "Port"], a.Visits.Select(v => v.Name));
                Assert.Equal("Alpha", Assert.Single(a.Notes).Name);
            },
            b =>
            {
                Assert.Empty(b.Visits);
                Assert.Equal("Beta", Assert.Single(b.Notes).Name);
            },
            c =>
            {
                Assert.Equal(new Entry("c1", 1, "Dock"), Assert.Single(c.Visits));
                Assert.Empty(c.Notes);
            });
    }

    public sealed record Caption(string Text);
    public sealed record Summary(string Id, IReadOnlyList<Caption> Visits, IReadOnlyList<Caption> Notes);

    [Fact]
    public async Task OmittedGroupingKeysStayDistinctFromOutputFieldsAcrossBranches()
    {
        var roots = RelationQuery.Expression().Rooted<Root>(r => r.Id);
        var visits = roots.Children<Visit>(v => v.Owner);
        var notes = roots.Children<Note>(n => n.Owner);
        var plan = roots.Project<Summary>().Identity(s => s.Id)
            .Collection(s => s.Visits, visits, v => v.Id,
                child => child.Field(c => c.Text, visits, v => v.Place))
            .Collection(s => s.Notes, notes, n => n.Name,
                child => child.Field(c => c.Text, notes, n => n.Owner))
            .BuildRelation(new("Summary"));
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult<Visit[]>([new("z", "a", 1, "First"), new("a", "a", 2, "Last")]))
            .Bind<Note>((_, _) => Task.FromResult<Note[]>([new("1", "a", "same"), new("2", "a", "same"),
                new("3", "b", "same")]));
        var page = await plan.ReadPageAsync([new Root("b"), new Root("a")], sources, new(2, 3, 4));
        Assert.Collection(page.Rows,
            a =>
            {
                Assert.Equal(["Last", "First"], a.Visits.Select(v => v.Text));
                Assert.Equal("a", Assert.Single(a.Notes).Text);
            },
            b =>
            {
                Assert.Empty(b.Visits);
                Assert.Equal("b", Assert.Single(b.Notes).Text);
            });
    }

    [Fact]
    public async Task SiblingReferenceFallsBackWithoutReacquiringThePage()
    {
        var reads = 0;
        Task<T[]> Read<T>(T row)
        {
            reads++;
            return Task.FromResult<T[]>([row]);
        }

        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Read(new Visit("v", "a", 1, "p")))
            .Bind<Place>((_, _) => Read(new Place("p", "Dock")))
            .Bind<Note>((_, _) => Read(new Note("n", "a", "Note")));
        var plan = Plan(crossBranch: true);
        plan.ProbeTypedPages = true;
        Assert.False(plan.SupportsTypedPages);
        var page = await plan.ReadPageAsync<Root>([new("a")], sources, new(1, 1, 3));
        var document = Assert.Single(page.Rows);
        Assert.Equal("v", Assert.Single(document.Notes).Name);
        Assert.Equal("Dock", Assert.Single(document.Visits).Name);
        Assert.Equal(3, reads);
        Assert.Equal(3, page.Dependencies.Count);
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

    [Fact]
    public async Task InterleavedChildrenMatchFlatEvaluationAcrossSparseBranches()
    {
        Root[] roots = [new("z"), new("b"), new("a"), new("empty")];
        Visit[] visits = [new("v3", "z", 1, "p"), new("v2", "a", 2, "p"),
            new("v1", "z", 1, "p"), new("v4", "a", 0, "p")];
        Note[] notes = [new("n3", "b", "B"), new("n2", "a", "A"), new("n1", "b", "B1")];
        Place[] places = [new("p", "Dock")];
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult(visits))
            .Bind<Note>((_, _) => Task.FromResult(notes))
            .Bind<Place>((_, _) => Task.FromResult(places));
        var plan = Plan();
        var page = await plan.ReadPageAsync(roots, sources, new(4, 4, 12));
        var canonical = await plan.EvaluateInMemoryAsync(roots, s => s
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
            .Bind(visits).Bind(places).Bind(notes));
        Assert.Equal(JsonSerializer.Serialize(plan.Materialize(canonical)), JsonSerializer.Serialize(page.Rows));
    }

    [Fact]
    public async Task ForwardLookupUsesProviderPositionsAndRejectsDuplicateIdentities()
    {
        var plan = Plan();
        Place[] places = [new("p", "Lower"), new("P", "Upper")];
        var sources = new RootedPageSources()
            .Bind<Visit>((_, _) => Task.FromResult<Visit[]>([
                new("v1", "a", 1, "P"), new("v2", "a", 2, "p"), new("v3", "b", 1, "P")]))
            .Bind<Place>((_, _) => Task.FromResult(places))
            .Bind<Note>((_, _) => Task.FromResult(Array.Empty<Note>()));
        Root[] roots = [new("a"), new("b")];
        var page = await plan.ReadPageAsync(roots, sources, new(2, 5, 12));
        Assert.Equal(["Upper", "Lower", "Upper"], page.Rows.SelectMany(r => r.Visits).Select(v => v.Name));

        places = [new("P", "First"), new("P", "Second")];
        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await plan.ReadPageAsync(roots, sources, new(2, 5, 12)));
        Assert.Contains("duplicate identities", error.Message);
    }
}
