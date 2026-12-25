namespace Cohesive.Relations.Tests;

public sealed class RootedPreviewTests
{
    public sealed record Basket(string Id, string Region, string StoreId);
    public sealed record Store(string Id, string Name);
    public sealed record Line(string Id, string BasketId, string Sku, bool Hidden = false);
    public sealed record Price(string Region, string Sku, string Amount);
    public sealed record Entry(string Id, string? Amount);
    public sealed record Receipt(string Id, string? Store, IReadOnlyList<Entry> Items);

    public sealed record Summary(string Id, IReadOnlyList<Entry> Entries)
    {
        public int ProductCount => Entries.Select(e => e.Amount).Distinct().Count();
    }

    [Fact]
    public async Task ComputedPropertiesStayInJsonOutsideTheMappedShape()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var lines = baskets.Children<Line>(l => l.BasketId);
        var plan = baskets.Project(b => new Summary(b.Id, lines.Select(l => new Entry(l.Id, l.Sku))))
            .BuildRelation(new("Summary"));
        var samples = new RootedSamples().Add(new Line("1","a","p"), new Line("2","a","p"));
        var page = await plan.PreviewAsync(Roots, samples);
        var result = page.Rows.Single(r => r.Id == "a");
        Assert.Equal(2, result.Entries.Count);
        Assert.Equal(1, result.ProductCount);
        Assert.Equal(0, page.Rows.Single(r => r.Id == "b").ProductCount);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result);
        Assert.Equal(1, json.GetProperty(nameof(Summary.ProductCount)).GetInt32());
        Assert.Contains(Cohesive.Model.ShapeTypeInspector.GetReadableProperties<Summary>(),
            property => property.Name == nameof(Summary.ProductCount));
    }

    public sealed record Display(string Id, IReadOnlyList<DisplayLine> Lines)
    {
        public IReadOnlyList<string> Labels => Lines.Select(l => l.Label).ToArray();
        [Cohesive.Model.ShapeIgnore] public string Caption => Id;
    }

    public sealed record DisplayLine(string Id)
    {
        public string Label => Id.ToUpperInvariant();
    }

    [Fact]
    public async Task RootAndChildGettersAreComputedAfterAssembly()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var lines = baskets.Children<Line>(l => l.BasketId);
        var plan = baskets.Project(b => new Display(b.Id, lines.Select(l => new DisplayLine(l.Id))))
            .BuildRelation(new("Display"));
        var page = await plan.PreviewAsync(Roots, new RootedSamples().Add(new Line("sku","a","p")));
        var display = page.Rows.Single(r => r.Id == "a");
        Assert.Equal(["SKU"], display.Labels);
        Assert.Empty(page.Rows.Single(r => r.Id == "b").Labels);
        Assert.Equal("a", display.Caption);
        Assert.DoesNotContain(Cohesive.Model.ShapeTypeInspector.GetReadableProperties<Display>(),
            p => p.Name == nameof(Display.Caption));
    }

    public sealed record Stored(string Id)
    {
        public string? Required { get; }
    }

    public sealed class Mixed(string id)
    {
        public string Id => id;
        public int Size => Id.Length;
        public bool Enabled { get; private set; }
        [System.Text.Json.Serialization.JsonInclude] public string Explicit => Id;
    }

    [Fact]
    public void ResultInferencePreservesStorageAndLeavesOrdinaryShapesAlone()
    {
        var output = RelationQuery.Expression().ResultShape<Mixed>();
        var input = RelationQuery.Expression().Clr.Shape<Mixed>();
        Assert.Equal(["Id", "Enabled", "Explicit"], output.Document.Graph.GetShape(output.Id)
            .Fields.Select(f => f.Name.Value));
        Assert.Contains(input.Document.Graph.GetShape(input.Id).Fields, f => f.Name.Value == "Size");
    }

    [Fact]
    public void UnmappedGetterOnlyAutoPropertyStillFails()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        Assert.Throws<ArgumentException>(() => baskets.Project(b => new Stored(b.Id))
            .BuildRelation(new("Stored")));
    }

    static RootedRelation<Receipt> Plan()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var store = baskets.Optional<Store>(b => b.StoreId);
        var lines = baskets.Children<Line>(l => l.BasketId).Where(l => !l.Hidden);
        var price = baskets.Optional<Price>()
            .On(baskets.Root, b => b.Region, p => p.Region)
            .On(lines, l => l.Sku, p => p.Sku)
            .For(lines, l => l.Id);
        return baskets.Project(b => new Receipt(b.Id, store.Row.Name,
            lines.Select(l => new Entry(l.Id, price.Row.Amount)))).BuildRelation(new("Receipts"));
    }

    static readonly Basket[] Roots = [new("a", "west", "x"), new("b", "east", "x")];
    static readonly Price West = new("west", "p", "5");
    static readonly Price East = West with { Region = "east" };
    static RootedSamples Samples(params Price[] prices) => new RootedSamples()
        .Add(new Store("x", "shop"))
        .Add(new Line("1", "a", "p"), new Line("2", "b", "p"), new Line("3", "a", "q", true))
        .Add(prices);

    [Fact]
    public async Task NestedFallbackUsesFirstPresentFieldAcrossOptionalRows()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var lines = baskets.Children<Line>(l => l.BasketId);
        var product = lines.Optional<Product>(l => l.Sku);
        var store = lines.Optional<Store>(l => l.Sku);
        var plan = baskets.Project(b => new Receipt(b.Id, b.Id, lines.Select(l =>
            new Entry(l.Id, product.Row.Default ?? store.Row.Name ?? l.Sku))))
            .BuildRelation(new("Labels"));
        var samples = new RootedSamples()
            .Add(new Line("1","a","p"), new Line("2","a","q"), new Line("3","a","r"))
            .Add(new Product("p",""))
            .Add(new Store("p","masked"), new Store("q","shop"));
        var page = await plan.PreviewAsync(Roots, samples);
        var items = page.Rows.Single(row => row.Id == "a").Items;
        Assert.Equal(["", "shop", "r"], items.OrderBy(item => item.Id).Select(item => item.Amount));
    }

    [Fact]
    public async Task InferredPreviewFillsDirectAndCompositeTablesOnlyWhenRequested()
    {
        var samples = new RootedSamples().Add(new Line("1","a","p"));
        await Assert.ThrowsAsync<ArgumentException>(() => Plan().PreviewAsync(Roots, samples));
        var page = await Plan().PreviewAsync(Roots, samples.EmptyRemaining());
        Assert.Null(Assert.Single(page.Rows.Single(r => r.Id == "a").Items).Amount);
        Assert.Equal(["a"], page.AffectedRoots(null, West));
        var directory = await DirectoryPlan().PreviewAsync(Roots, samples);
        Assert.All(directory.Rows, r => Assert.Null(r.Name));
        Assert.Equal(["a","b"], directory.AffectedRoots(null, new Store("x","shop")));
        samples.Add(new Store("x","shop"));
        Assert.All((await DirectoryPlan().PreviewAsync(Roots, samples)).Rows, r => Assert.Equal("shop", r.Name));
        await Assert.ThrowsAsync<ArgumentException>(() => Plan().PreviewAsync(Roots, samples, new(1,2,32)));
    }

    [Fact]
    public async Task InferredPreviewRetainsEmptyChildOwnersAndBoundsLargeSamples()
    {
        var samples = new RootedSamples().EmptyRemaining();
        var page = await Plan().PreviewAsync(Roots, samples);
        Assert.All(page.Rows, r => Assert.Empty(r.Items));
        Assert.Equal(["a"], page.AffectedRoots(null, new Line("1","a","p")));
        Assert.Empty(page.AffectedRoots(null, West));
        Assert.Empty((await Plan().PreviewAsync(Array.Empty<Basket>(), samples)).Rows);
        Assert.Equal(100_000, samples.InferLimits(50_000).SourceRows);
    }

    [Fact]
    public async Task PreviewRetainsMissingPairsAndDirectOwners()
    {
        var page = await Plan().PreviewAsync(Roots, Samples(West, new("west","q","8")), new(2,2,32));
        Assert.Equal(["shop","shop"], page.Rows.Select(r => r.Store));
        Assert.Equal("5", Assert.Single(page.Rows.Single(r => r.Id == "a").Items).Amount);
        Assert.Null(Assert.Single(page.Rows.Single(r => r.Id == "b").Items).Amount);
        Assert.Equal(2, page.Lookups.Count(l => l.Source == typeof(Price)));
        Assert.Contains(new RootedLookup("b", typeof(Price), ("east","p")), page.Lookups);
        Assert.Equal(["b"], page.AffectedRoots(null, East));
        Assert.Equal(["a","b"], page.AffectedRoots(West, East));
        Assert.Equal(["a","b"], page.AffectedRoots(new Store("x","old"), null));
        Assert.Empty(page.AffectedRoots(null, new Line("4","a","q",true)));
        Assert.Equal(["a"], page.AffectedRoots(null, new Line("4","a","q")));
    }

    [Fact]
    public async Task ResolvedTargetsMustExistBeforeRequestingPairs()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var store = baskets.Optional<Store>(b => b.StoreId);
        var lines = baskets.Children<Line>(l => l.BasketId);
        var product = lines.Optional<Product>(l => l.Sku);
        var price = baskets.Optional<Price>()
            .On(store, s => s.Name, p => p.Region)
            .On(product, p => p.Id, p => p.Sku)
            .For(lines, l => l.Id);
        var plan = baskets.Project(b => new Receipt(b.Id, store.Row.Name,
            lines.Select(l => new Entry(l.Id, price.Row.Amount ?? product.Row.Default))))
            .BuildRelation(new("Resolved"));
        var samples = new RootedSamples().Add(new Store("x","west"))
            .Add(new Line("1","a","p"), new Line("2","b","q"))
            .Add(new Product("p","7")).Add(West with { Amount = "" });
        var page = await plan.PreviewAsync(Roots, samples, new(2,2,32));
        Assert.Equal("", Assert.Single(page.Rows.Single(r => r.Id == "a").Items).Amount);
        Assert.Null(Assert.Single(page.Rows.Single(r => r.Id == "b").Items).Amount);
        Assert.Equal(["b"], page.AffectedRoots(null, new Product("q","3")));
        Assert.Equal(["a"], page.AffectedRoots(null, West));
        Assert.Empty(page.AffectedRoots(null, West with { Sku = "q" }));
    }

    public sealed record Product(string Id, string Default);

    public sealed record DirectoryEntry(string Id, string? Name);

    static RootedRelation<DirectoryEntry> DirectoryPlan()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var store = baskets.Optional<Store>(b => b.StoreId);
        return baskets.Project(b => new DirectoryEntry(b.Id, store.Row.Name)).BuildRelation(new("Directory"));
    }

    [Fact]
    public async Task SharedTablesAreSelectedPerPlanWithoutChangingTheDataset()
    {
        var samples = new RootedSamples().Add(new Store("x","shop"))
            .Add(new Line("1","a","p")).Add(West);
        var directory = DirectoryPlan();
        var receipts = Plan();
        var small = await directory.PreviewAsync(Roots, samples, new(2,1,32));
        Assert.All(small.Rows, row => Assert.Equal("shop", row.Name));
        Assert.All(small.Lookups, lookup => Assert.Equal(typeof(Store), lookup.Source));
        Assert.Empty(small.AffectedRoots(null, West));
        Assert.Empty(small.AffectedRoots(null, new Product("x","name")));
        Assert.Throws<ArgumentException>(() => small.AffectedRoots<Price>(null, null));
        var full = await receipts.PreviewAsync(Roots, samples, new(2,2,32));
        Assert.Equal("5", Assert.Single(full.Rows.Single(r => r.Id == "a").Items).Amount);
        Assert.Equal(["a"], full.AffectedRoots(null, West));
        Assert.Equal(["a","b"], small.AffectedRoots(null, new Store("x","changed")));
        Assert.Empty(small.AffectedRoots(null, West));
    }

    [Fact]
    public async Task SharedPreviewIgnoresUnrelatedEventsWithoutSuppressingMissingInputs()
    {
        var directory = DirectoryPlan();
        var samples = new RootedSamples().Add<Store>();
        var page = await directory.PreviewAsync(Roots, samples);
        Assert.Empty(page.AffectedRoots(null, West));
        Assert.Empty(page.AffectedRoots(West, East));
        Assert.Empty(page.AffectedRoots(West, null));
        Assert.Throws<ArgumentException>(() => page.AffectedRoots<Price>(null, null));
        Assert.Throws<ArgumentException>(() => page.AffectedRoots(null, Roots[0]));
        Assert.Equal(["a","b"], page.AffectedRoots(null, new Store("x","shop")));
        await Assert.ThrowsAsync<ArgumentException>(() => Plan().PreviewAsync(Roots, samples));

        var full = await Plan().PreviewAsync(Roots, samples.Add(new Line("1","a","p")).Add<Price>());
        Assert.Equal(["a"], full.AffectedRoots(null, West));
        var strict = await directory.PreviewAsync(Roots, RootedSamples.Strict().Add<Store>());
        Assert.Throws<ArgumentException>(() => strict.AffectedRoots(null, West));
    }

    [Fact]
    public async Task SharingStillRequiresExplicitInputsAndEnforcesLimits()
    {
        var directory = DirectoryPlan();
        await Assert.ThrowsAsync<ArgumentException>(() => directory.PreviewAsync(Roots,
            RootedSamples.Strict().Add<Store>().Add(West), new(2,2,32)));
        var samples = RootedSamples.Shared().Add<Store>().Add(West, West);
        Assert.Throws<ArgumentException>(() => samples.Add<Store>());
        var page = await directory.PreviewAsync(Roots, samples, new(2,1,32));
        Assert.All(page.Rows, row => Assert.Null(row.Name));
        await Assert.ThrowsAsync<ArgumentException>(() => Plan().PreviewAsync(Roots, samples, new(2,2,32)));
        await Assert.ThrowsAsync<ArgumentException>(() => directory.PreviewAsync(Roots,
            RootedSamples.Shared().Add(West), new(2,2,32)));
        samples.Add(new Line("1","a","p"), new Line("2","b","p"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Plan().PreviewAsync(Roots, samples, new(2,1,32)));
    }

    [Fact]
    public async Task PreviewIdentifiesTheOverflowingTableAndBound()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Plan().PreviewAsync(Roots, Samples(West), new(2,1,32)));
        Assert.Contains("Reader for Line", error.Message);
        Assert.Contains("Matched 2 rows", error.Message);
        Assert.Contains("RootedPageLimits.SourceRows", error.Message);
        Assert.Contains("currently 1", error.Message);
        var roots = await Assert.ThrowsAsync<ArgumentException>(() =>
            Plan().PreviewAsync(Roots, Samples(West), new(1,2,32)));
        Assert.Contains("2 roots", roots.Message);
        Assert.Contains("RootedPageLimits.Roots is 1", roots.Message);
    }

    [Fact]
    public async Task PreviewSeparatesPhysicalReadsFromDerivedParents()
    {
        var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
        var store = baskets.Optional<Store>(b => b.StoreId);
        var lines = baskets.Children<Line>(l => l.BasketId);
        var price = baskets.Optional<Price>()
            .On(store, s => s.Name, p => p.Region)
            .On(lines, l => l.Sku, p => p.Sku)
            .For(lines, l => l.Id);
        var plan = baskets.Project(b => new Receipt(b.Id, store.Row.Name,
            lines.Select(l => new Entry(l.Id, price.Row.Amount)))).BuildRelation(new("Repeated"));
        var samples = new RootedSamples().Add(new Store("x","west")).Add<Line>().Add<Price>();
        var shared = Enumerable.Range(1, 101).Select(i => new Basket(i.ToString(), "west", "x")).ToArray();
        var limits = new RootedPageLimits(101, 100, 1024);
        var found = await plan.PreviewAsync(shared, samples, limits);
        Assert.Equal(101, found.Rows.Count);
        Assert.All(found.Rows, row => Assert.Equal("west", row.Store));
        var missing = await plan.PreviewAsync(shared, new RootedSamples().Add<Store>().Add<Line>().Add<Price>(), limits);
        Assert.Equal(101, missing.Rows.Count);
        Assert.All(missing.Rows, row => Assert.Null(row.Store));

        var distinct = shared.Select(b => b with { StoreId = b.Id }).ToArray();
        var many = new RootedSamples().Add(distinct.Select(b => new Store(b.Id, "west")).ToArray()).Add<Line>().Add<Price>();
        var physical = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            plan.PreviewAsync(distinct, many, limits));
        Assert.Contains("SourceRows to at least 101", physical.Message);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            plan.PreviewAsync(Roots, samples, new(2,1,32, ExecutionRows: 1)));
        Assert.Contains("Basket -> Store", error.Message);
        Assert.Contains("ExecutionRows to at least 2", error.Message);
        Assert.Contains("currently 1", error.Message);
        Assert.Equal(2, (await plan.PreviewAsync(Roots, samples, new(2,1,32))).Rows.Count);
    }

    [Fact]
    public async Task PreviewRejectsIncompleteOrAmbiguousInputs()
    {
        var plan = Plan();
        await Assert.ThrowsAsync<ArgumentException>(() => plan.PreviewAsync(Roots, new(), new(2,2,32)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.PreviewAsync(Roots, Samples(West,West), new(2,2,32)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.PreviewAsync(Roots, Samples(), new(2,1,32)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.PreviewAsync(Roots, Samples(), new(2,2,1)));
    }
}
