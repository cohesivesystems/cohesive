namespace Cohesive.Relations.Tests;

public sealed class RootedTemporalTests
{
    public sealed record Order(string Id, string Region);
    public sealed record Line(string Id, string OrderId, string? Code, string Region, long? At, bool Hidden = false);
    public sealed record Price(string Id, string Code, string Region, long Start, string Amount, long? End = null);
    public sealed record Offer(string Region, string Code, string Amount);
    public sealed record Item(string Id, string? Amount);
    public sealed record Receipt(string Id, IReadOnlyList<Item> Items);

    static RootedBinding<Order, Offer> Offers(RootedChildren<Order, Line> lines, RootedBinding<Order, Order> orders) =>
        lines.Optional<Offer>().On(orders, o => o.Region, p => p.Region)
            .On(lines, l => l.Code, p => p.Code);

    static RootedRelation<Receipt> Plan()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<Line>(l => l.OrderId).Where(l => !l.Hidden);
        var offer = lines.Include(orders.Root, Offers);
        var price = lines.Optional<Price>().On(l => l.Code, p => p.Code)
            .On(l => l.Region, p => p.Region).AsOf(l => l.At, p => p.Start, p => p.End);
        return orders.Project(o => new Receipt(o.Id, lines.Select(l =>
            new Item(l.Id, price.Row.Amount ?? offer.Row.Amount)))).BuildRelation(new("Temporal"));
    }

    static readonly Order[] Roots = [new("a", "w"), new("b", "w")];
    static readonly Price Early = new("1", "x", "w", 5, "first");
    static readonly Price Later = new("2", "x", "w", 10, "");

    static RootedSamples Samples(params Price[] prices) => new RootedSamples()
        .Add(new Line("1","a","x","w",4), new Line("2","a","x","w",5),
            new Line("3","b","x","w",10), new Line("4","b","x","e",6),
            new Line("5","b","x","w",null), new Line("6","b","x","w",6,true),
            new Line("7","b",null,"w",6))
        .Add(new Offer("w","x","fallback")).Add(prices);

    [Fact]
    public async Task FragmentAndHistoryPreserveMissingChildrenAndMatchBothImages()
    {
        var samples = Samples(Later, Early);
        var page = await Plan().PreviewAsync(Roots, samples);
        var items = page.Rows.SelectMany(r => r.Items).OrderBy(i => i.Id);
        Assert.Equal(["fallback", "first", "", "fallback", "fallback", null], items.Select(i => i.Amount));
        Assert.Equal(4, page.Lookups.Count(l => l.AsOf != null));
        Assert.Equal(["a"], page.AffectedRoots(Early, null));
        Assert.Equal(["b"], page.AffectedRoots(null, Later));
        Assert.Equal(["a","b"], page.AffectedRoots(Early, Early with { Region = "e" }));
        Assert.Empty(page.AffectedRoots(null, Early with { Start = 6 }));
        var afterDelete = await Plan().PreviewAsync(Roots, Samples(Later));
        Assert.Equal(["a"], afterDelete.AffectedRoots(Early, null));
    }

    [Fact]
    public async Task RejectAmbiguousHistoryAndForeignFragmentContext()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Plan().PreviewAsync(Roots, Samples(Early, Early with { Id = "other" })));
        var a = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var b = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        Assert.Throws<ArgumentException>(() => a.Children<Line>(l => l.OrderId).Include(b.Root, Offers));
    }

    [Fact]
    public async Task ExpiredWinnerShadowsOlderVersionsAndOnlyStableCorrectionsClipGaps()
    {
        var expired = Early with { End = 8 };
        var older = Early with { Start = 3, Id = "older" };
        var samples = new RootedSamples().Add(new Line("1", "a", "x", "w", 8))
            .Add(new Offer("w", "x", "fallback")).Add(older, expired);
        var page = await Plan().PreviewAsync(Roots, samples);
        Assert.Equal("fallback", Assert.Single(page.Rows.Single(r => r.Id == "a").Items).Amount);
        Assert.Empty(page.AffectedRoots(expired, expired with { Amount = "changed" }));
        Assert.Empty(page.AffectedRoots(older, older with { Amount = "changed" }));
        Assert.Equal(["a"], page.AffectedRoots(expired, expired with { End = 9 }));
        Assert.Equal(["a"], page.AffectedRoots(Early, expired));
        Assert.Equal(["a"], page.AffectedRoots(null, expired));
        Assert.Equal(["a"], page.AffectedRoots(expired, null));
        Assert.Equal(["a"], page.AffectedRoots(expired, expired with { Region = "e" }));
    }

    [Fact]
    public void InspectCompositeAndOpenHistoryWithoutSamples()
    {
        var lookup = Assert.Single(Plan().InspectAsOf());
        Assert.Equal(typeof(Line), lookup.Child);
        Assert.Equal(typeof(Price), lookup.History);
        Assert.Equal([("Code", "Code"), ("Region", "Region")], lookup.Partition.ToArray());
        Assert.Equal(("At", "Start", "End"), (lookup.Instant, lookup.Start, lookup.Expiration));
        Assert.Contains("union of the old and new validity windows", lookup.Describe());
        Assert.Contains("Price.End", lookup.Describe());

        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<Line>(l => l.OrderId);
        var price = lines.Optional<Price>().On(l => l.Code, p => p.Region).AsOf(l => l.At, p => p.Start);
        var plan = orders.Project(o => new Receipt(o.Id, lines.Select(l =>
            new Item(l.Id, price.Row.Amount)))).BuildRelation(new("OpenHistory"));
        var open = Assert.Single(plan.InspectAsOf());
        Assert.Null(open.Expiration);
        Assert.Equal(("Code", "Region"), Assert.Single(open.Partition));
        Assert.Contains("next start", open.Describe());
        Assert.DoesNotContain("expiration", open.Describe());
    }
}
