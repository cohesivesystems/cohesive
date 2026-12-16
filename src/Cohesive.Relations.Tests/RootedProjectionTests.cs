using Cohesive.Authoring;
using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class RootedProjectionTests
{
    public sealed record Order(string Id);
    public sealed record Line(string Id, string Owner, int Rank, string Product);
    public sealed record Product(string Id, string Name);
    public sealed record Entry(string Key, int Rank, string Label);
    public sealed record Summary(string Id, IReadOnlyList<Entry> Lines);
    public sealed class Report
    {
        public required string OrderId { get; init; }
        public required IReadOnlyList<Entry> Rows { get; init; }
    }

    static RootedCollection<Entry> Entries(RootedBranch<Order> orders)
    {
        var lines = orders.Children<Line>(l => l.Owner);
        var product = lines.Optional<Product>(l => l.Product);
        return lines.ProjectMany(l => new Entry(l.Id, l.Rank, product.Row.Name ?? l.Product))
            .OrderBy(i => i.Rank);
    }

    [Fact]
    public async Task ReuseOrderedFragmentAcrossInitializerAndConstructor()
    {
        var first = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var rows = Entries(first);
        var report = first.Project(o => new Report { OrderId = o.Id, Rows = rows.Items })
            .BuildRelation(new("Report"));
        var second = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var items = Entries(second);
        var summary = second.Project(o => new Summary(o.Id, items.Items)).BuildRelation(new("Summary"));
        var sources = new RootedPageSources()
            .Bind<Line>((_, _) => Task.FromResult<Line[]>([new("a", "1", 2, "p"), new("b", "1", 1, "q")]))
            .Bind<Product>((_, _) => Task.FromResult<Product[]>([new("p", "")]));
        Order[] orders = [new("1"), new("2")];
        var a = await report.ReadPageAsync(orders, sources, new(2, 3, 12));
        var b = await summary.ReadPageAsync(orders, sources, new(2, 3, 12));
        Entry[] expected = [new("b", 1, "q"), new("a", 2, "")];
        Assert.Equal(expected, a.Rows.Single(r => r.OrderId == "1").Rows);
        Assert.Equal(expected, b.Rows.Single(r => r.Id == "1").Lines);
        Assert.Empty(a.Rows.Single(r => r.OrderId == "2").Rows);
        Assert.Empty(b.Rows.Single(r => r.Id == "2").Lines);
    }

    [Fact]
    public void RejectForeignFragmentsAndBindings()
    {
        var first = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var rows = Entries(first);
        var other = first.Root;
        var second = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        Assert.ThrowsAny<ArgumentException>(() => second.Project(o => new Summary(o.Id, rows.Items)));
        Assert.ThrowsAny<ArgumentException>(() => second.Project(o => new Order(other.Row.Id)));
    }

    public sealed record LegacyLine(string Code, string Owner, int Rank);
    public sealed record RenamedLine([property: System.Text.Json.Serialization.JsonPropertyName("id")] string Code,
        string Owner, int Rank);

    [Fact]
    public async Task InlineIdentityUsesTheSourceEvenWhenTheResultOmitsIt()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<RenamedLine>(l => l.Owner);
        var plan = orders.Project(o => new Report
        {
            OrderId = o.Id,
            Rows = lines.Select(l => new Entry(l.Owner, l.Rank, l.Owner))
        }).BuildRelation(new("Lines"));
        var sources = new RootedPageSources().Bind<RenamedLine>((_, _) =>
            Task.FromResult<RenamedLine[]>([new("z", "1", 1), new("a", "1", 2)]));
        var result = await plan.ReadPageAsync<Order>([new("1"), new("2")], sources, new(2, 3, 12));
        Assert.Equal([2, 1], result.Rows.Single(r => r.OrderId == "1").Rows.Select(r => r.Rank));
        Assert.Empty(result.Rows.Single(r => r.OrderId == "2").Rows);
    }

    [Fact]
    public void InlineProjectionRequiresAnExplicitKeyWhenTheSourceHasNoIdentity()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<LegacyLine>(l => l.Owner);
        var error = Assert.Throws<ArgumentException>(() => orders.Project(o => new Summary(o.Id,
            lines.Select(l => new Entry(l.Code, l.Rank, l.Owner)))));
        Assert.Contains(nameof(LegacyLine), error.Message);
        Assert.Contains("key selector", error.Message);
        orders.Project(o => new Summary(o.Id, lines.Select(l => l.Code,
            l => new Entry(l.Code, l.Rank, l.Owner)))).BuildRelation(new("Explicit"));
    }

    public sealed record AmbiguousLine(string Id, [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Code, string Owner);

    [Fact]
    public void AmbiguousIdentityDoesNotGuessFromTheResult()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<AmbiguousLine>(l => l.Owner);
        var error = Assert.Throws<ArgumentException>(() =>
            lines.ProjectMany(l => new Entry(l.Id, 1, l.Owner)));
        Assert.Contains("key selector", error.Message);
    }

    [Fact]
    public async Task ExplicitGroupingOverridesTheDefaultWithoutChangingSourceIdentity()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<Line>(l => l.Owner);
        var summary = orders.Project(o => new Summary(o.Id,
            lines.Select(l => l.Product, l => new Entry(l.Product, l.Rank, l.Owner))))
            .BuildRelation(new("Products"));
        var sources = new RootedPageSources().Bind<Line>((_, _) =>
            Task.FromResult<Line[]>([new("a", "1", 1, "z"), new("b", "1", 2, "a")]));
        var page = await summary.ReadPageAsync<Order>([new("1")], sources, new(1, 3, 12));
        Assert.Equal(["a", "z"], Assert.Single(page.Rows).Lines.Select(l => l.Key));
    }

    [Fact]
    public void InlineProjectionRejectsForeignSourcesAndComputedKeys()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<Line>(l => l.Owner);
        var other = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        Assert.ThrowsAny<ArgumentException>(() => other.Project(o => new Summary(o.Id,
            lines.Select(l => new Entry(l.Id, l.Rank, l.Product)))));
        Assert.Throws<ArgumentException>(() => orders.Project(o => new Summary(o.Id,
            lines.Select(l => l.Id + l.Product, l => new Entry(l.Id, l.Rank, l.Product)))));
    }

    static string Dangerous => throw new InvalidOperationException("A getter ran.");

    [Fact]
    public void DoesNotRunUserCodeOrAllowComputedKeys()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        Assert.Throws<ExpressionAuthoringException>(() => orders.Project(o => new Order(Dangerous)));
        var lines = orders.Children<Line>(l => l.Owner);
        var rows = lines.ProjectMany(l => l.Id + l.Owner, l => new Entry(l.Id, l.Rank, l.Product));
        Assert.Throws<ArgumentException>(() => orders.Project(o => new Summary(o.Id, rows.Items)));
    }
}
