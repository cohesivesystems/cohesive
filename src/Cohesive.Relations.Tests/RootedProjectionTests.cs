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
        return lines.ProjectMany(l => l.Id, l => new Entry(l.Id, l.Rank, product.Row.Name ?? l.Product))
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
