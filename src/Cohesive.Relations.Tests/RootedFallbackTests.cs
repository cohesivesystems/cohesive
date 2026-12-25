using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class RootedFallbackTests
{
    public sealed record Order(string Id);
    public sealed record Line(string Id, string Owner, string? Product, string Label);
    public sealed record Product(string Id, string? Name);
    public sealed record Fee(string Id, string Owner, string Name);
    public sealed record Item(string Id, string Name);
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

    public sealed record Store(string Id, string Name);
    public sealed record Labeled(string Id, string Name, IReadOnlyList<Item> Lines, IReadOnlyList<Item> Fees);

    [Fact]
    public async Task EditingTheFallbackUpdatesBothParentAndChildWinners()
    {
        var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
        var primary = orders.Optional<Product>(o => o.Id);
        var alternate = orders.Optional<Store>(o => o.Id);
        var lines = orders.Children<Line>(l => l.Owner);
        var fees = orders.Children<Fee>(f => f.Owner);
        var relation = orders.Project<Labeled>().Identity(s => s.Id)
            .Field(s => s.Name, primary, alternate, (p, a) => p.Name ?? a.Name)
            .Collection(s => s.Lines, lines, l => l.Id, i => i.Id,
                child => child.Field(i => i.Name, lines, lines, (l, other) => l.Product ?? other.Label))
            .Collection(s => s.Fees, fees, f => f.Id, i => i.Id,
                child => child.Field(i => i.Name, fees, f => f.Name))
            .BuildRelation(new("FallbackEdits"));
        var store = new Store("a", "first");
        var line = new Line("1", "a", "primary", "backup");
        var sources = new RootedPageSources()
            .Bind<Product>((_, _) => Task.FromResult<Product[]>([]))
            .Bind<Store>((_, _) => Task.FromResult(new[] { store }))
            .Bind<Line>((_, _) => Task.FromResult(new[] { line }))
            .Bind<Fee>((_, _) => Task.FromResult<Fee[]>([]));
        var state = await relation.Differentiate<Order>(new(1, 3, 8)).ApplyAsync(null, new Order("a"), sources);
        var renamed = await state.Next.ApplyAsync(store, store with { Name = "changed" }, sources);
        Assert.Equal("changed", renamed.Next.Documents["a"].GetProperty("Name").GetString());
        var cleared = await renamed.Next.ApplyAsync(line, line with { Product = null }, sources);
        Assert.Equal("backup", cleared.Next.Documents["a"].GetProperty("Lines").Array[0].GetProperty("Name").GetString());
    }
}
