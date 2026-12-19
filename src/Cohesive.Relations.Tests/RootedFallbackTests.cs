using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class RootedFallbackTests
{
    public sealed record Order(string Id);
    public sealed record Line(string Id, string Owner, string Product, string Label);
    public sealed record Product(string Id, string? Name);
    public sealed record Fee(string Id, string Owner, string Name);
    public sealed record Item(string Id, string? Name);
    public sealed record Summary(string Id, IReadOnlyList<Item> Lines, IReadOnlyList<Item> Fees);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentBranchesKeepEmptyValuesAndFallbackForNullOrMissing(bool typed)
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var lines = orders.Children<Line>(l => l.Owner);
        var products = lines.Optional<Product>(l => l.Product);
        var fees = orders.Children<Fee>(f => f.Owner);
        var relation = orders.Project<Summary>().Identity(s => s.Id)
            .Collection(s => s.Lines, lines, l => l.Id, i => i.Id,
                child => child.Field(i => i.Name, products, lines, (p, l) => p.Name ?? l.Label))
            .Collection(s => s.Fees, fees, f => f.Id, i => i.Id,
                child => child.Field(i => i.Name, fees, f => f.Name))
            .BuildRelation(new("Orders"));
        relation.ProbeTypedPages = typed;
        Assert.True(relation.SupportsTypedPages);
        var sources = new RootedPageSources()
            .Bind<Line>((_, _) => Task.FromResult<Line[]>([
                new("1", "a", "x", "first"), new("2", "a", "y", "second"), new("3", "a", "z", "third")]))
            .Bind<Product>((_, _) => Task.FromResult<Product[]>([new("x", ""), new("y", null)]))
            .Bind<Fee>((_, _) => Task.FromResult<Fee[]>([]));
        var result = await relation.ReadPageAsync<Order>([new("a")], sources, new(1, 3, 8));
        Assert.Equal(["", "second", "third"], Assert.Single(result.Rows).Lines.Select(i => i.Name));
    }
}
