using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class RootedInputTests
{
    sealed record Order(string Id, string? Default);
    sealed record Line(string OrderId, string Code);
    sealed record Product(string Code);

    [Fact]
    public void SharedLookupWaitsForAllIncomingPaths()
    {
        var inputs = new RootedInputs<Order>("1");
        var products = inputs.One<Product>(p => p.Code);
        var primary = inputs.Root.Optional(products, r => r.Default, (r, p) => new { r.Id, Product = p });
        var lines = inputs.Many<Line>(l => l.OrderId);
        var items = inputs.Root.Children(lines, r => r.Id, (_, l) => l);
        var secondary = items.Optional(products, l => l.Code, (l, p) => new { Line = l, Product = p });
        inputs.Supply(primary);
        inputs.Supply(secondary);
        var steps = inputs.Plan();
        Assert.Equal([typeof(Line), typeof(Product)], steps.Select(s => s.Source));
        Assert.Equal([typeof(Order), typeof(Line)], steps[1].Parents);
        Assert.Equal(2, steps[1].Paths);
        Assert.Throws<InvalidOperationException>(() => inputs.Supply(products));
    }

    [Fact]
    public void InvalidPathsFailBeforeExecution()
    {
        var inputs = new RootedInputs<Order>("1");
        var products = inputs.One<Product>(p => p.Code);
        Assert.Throws<ArgumentException>(() => inputs.Root.Children(products, r => r.Id, (_, p) => p));
        var other = new RootedInputs<Order>("2");
        Assert.Throws<ArgumentException>(() => other.Root.Optional(products, r => r.Default, (r, _) => r));
        var first = inputs.Root.Optional(products, r => r.Default, (r, _) => r);
        inputs.Supply(first.Optional(products, r => r.Id, (r, _) => r));
        Assert.Throws<InvalidOperationException>(() => inputs.Plan());
    }
}
