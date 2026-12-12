using Cohesive.Relations.Authoring;
using Cohesive.Relations.Serialization;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class GroupedSelectTests
{
    sealed record Line(string Id, string Order, string Sku, decimal Quantity, decimal Price);
    sealed record Total(string Order, decimal Units);

    [Fact]
    public void ScalarKeyAndSumProduceTheExplicitAggregate()
    {
        var lines = RelationQuery.Expression().Source<Line>();
        var actual = lines.GroupBy(l => l.Order).Select(g => new Total(g.Key, g.Sum(l => l.Quantity)))
            .BuildArrayQuery(new("totals"), new("Totals"));
        var other = RelationQuery.Expression().Source<Line>();
        var explicitQuery = other.Aggregate<Total>(g => g.Group(t => t.Order, l => l.Order)
                .Sum(t => t.Units, l => l.Quantity))
            .BuildArrayQuery(new("totals"), new("Totals"));
        Assert.Equal(RelationQueryJsonSerializer.Serialize(explicitQuery.CompilationRequest.DefinitionDocument),
            RelationQueryJsonSerializer.Serialize(actual.CompilationRequest.DefinitionDocument));
    }

    [Fact]
    public void AnonymousCompositeKeysAndMultipleSumsPreserveAliases()
    {
        var lines = RelationQuery.Expression().Source<Line>();
        var query = lines.GroupBy(l => new { l.Order, Item = l.Sku })
            .Select(g => new { Sku = g.Key.Item, Units = g.Sum(l => l.Quantity), g.Key.Order,
                Cost = g.Sum(l => l.Quantity * l.Price) })
            .BuildArrayQuery(new("demand"), new("Demand"));
        var other = RelationQuery.Expression().Source<Line>();
        var expected = other.GroupBy(l => new { l.Order, Item = l.Sku })
            .Select(g => new { g.Key, Units = g.Sum(l => l.Quantity), Cost = g.Sum(l => l.Quantity * l.Price) })
            .BuildArrayQuery(new("demand"), new("Demand"));
        Line[] rows = [new("1", "A", "X", 1m, 3m), new("2", "A", "X", 2m, 4m), new("3", "A", "Y", 1m, 5m)];
        var values = query.EvaluateInMemory(default, s => s.Bind(rows), 10);
        Assert.Equal(2, values.Length);
        Assert.Contains(new { Sku = "X", Units = 3m, Order = "A", Cost = 11m }, values);
        Assert.Contains(new { Sku = "Y", Units = 1m, Order = "A", Cost = 5m }, values);
        var nested = expected.EvaluateInMemory(default, s => s.Bind(rows), 10);
        Assert.Equal(values.OrderBy(r => r.Sku), nested
            .Select(r => new { Sku = r.Key.Item, r.Units, r.Key.Order, r.Cost }).OrderBy(r => r.Sku));
    }

    sealed record Counted(string Id, int Batch, int Count);
    sealed record BatchKey(int Batch);

    [Fact]
    public void SumOnlyPredicateUsesTheDeclaredWidthAndProjectsTheKey()
    {
        var query = RelationQuery.Expression().Source<Counted>().GroupBy(x => x.Batch)
            .Where(g => g.Sum(x => checked((long)x.Count)) > int.MaxValue)
            .Select(g => new BatchKey(g.Key))
            .BuildArrayQuery(new("passes"), new("Passes"));
        Counted[] values = [new("A", 2, int.MaxValue), new("B", 2, 1), new("C", 1, int.MaxValue)];
        Assert.Equal([new BatchKey(2)], query.EvaluateInMemory(default, s => s.Bind(values), 10));
        Assert.Empty(query.EvaluateInMemory(default, s => s.Bind(Array.Empty<Counted>()), 10));
    }

    [Fact]
    public void FilterAndProjectionShareOneAggregatePerDistinctSelector()
    {
        var query = RelationQuery.Expression().Source<Counted>()
            .GroupBy(x => new { x.Batch })
            .Where(g => g.Sum(x => (long)x.Count) > int.MaxValue && g.All(x => x.Count > 0))
            .Select(group => new { group.Key.Batch, Units = group.Sum(row => (long)row.Count),
                Positive = group.All(row => row.Count > 0) })
            .BuildArrayQuery(new("shared"), new("Shared"));
        var aggregate = Assert.Single(query.CompilationRequest.DefinitionDocument.Definition.Body.Nodes.OfType<AggregateQueryNode>());
        Assert.Equal(2, aggregate.Aggregates.Length);
        Counted[] values = [new("A", 2, int.MaxValue), new("B", 2, 1), new("C", 1, int.MaxValue)];
        Assert.Equal(new { Batch = 2, Units = 2147483648L, Positive = true },
            Assert.Single(query.EvaluateInMemory(default, s => s.Bind(values), 10)));
    }

    [Fact]
    public void ProjectAllAfterSumCanReturnFalse()
    {
        var query = RelationQuery.Expression().Source<Counted>().GroupBy(x => x.Batch)
            .Where(g => g.Sum(x => x.Count) > 0)
            .Select(g => new { Batch = g.Key, Positive = g.All(x => x.Count > 0) })
            .BuildArrayQuery(new("positive"), new("Positive"));
        Counted[] values = [new("A", 2, 2), new("B", 2, -1), new("C", 1, 0)];
        Assert.Equal(new { Batch = 2, Positive = false },
            Assert.Single(query.EvaluateInMemory(default, s => s.Bind(values), 10)));
    }

    [Fact]
    public void IndependentProjectionsDoNotShareNewSelectors()
    {
        var groups = RelationQuery.Expression().Source<Line>().GroupBy(l => l.Order)
            .Where(g => g.All(l => l.Quantity > 0));
        var units = groups.Select(g => new Total(g.Key, g.Sum(l => l.Quantity)));
        var cost = groups.Select(g => new Total(g.Key, g.Sum(l => l.Quantity * l.Price)));
        Line[] rows = [new("1", "A", "X", 2m, 3m), new("2", "B", "Y", 0m, 5m)];
        Assert.Equal([new Total("A", 2m)], units.BuildArrayQuery(new("units"), new("Units"))
            .EvaluateInMemory(default, s => s.Bind(rows), 10));
        Assert.Equal([new Total("A", 6m)], cost.BuildArrayQuery(new("cost"), new("Cost"))
            .EvaluateInMemory(default, s => s.Bind(rows), 10));
    }

    [Fact]
    public void ConflictingSelectorsAndUnsupportedAggregatesFailDuringAuthoring()
    {
        var groups = RelationQuery.Expression().Source<Counted>().GroupBy(x => x.Batch)
            .Where(g => g.Sum(x => x.Count) > 0 && g.All(x => x.Count > 0));
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key, Other = g.Sum(x => x.Batch) }));
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key, Wide = g.Sum(x => (long)x.Count) }));
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key, Other = g.All(x => x.Count > 1) }));
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key, Size = g.Count() }));
    }

    [Fact]
    public void GroupedPredicatesRejectUnsupportedTermsAtSetup()
    {
        var groups = RelationQuery.Expression().Source<Counted>().GroupBy(x => x.Batch);
        Assert.Throws<ArgumentException>(() => groups.Where(g => g.Sum(x => (double)x.Count) > 1));
        Assert.Throws<ArgumentException>(() => groups.Where(g => g.Sum(x => x.Count) > g.Sum(x => x.Batch)));
        Assert.Throws<ArgumentException>(() => groups.Where(g => g.All(x => x.Count > 0))
            .Select(g => new BatchKey(g.First().Batch)));
    }

    [Fact]
    public void UnsupportedProjectionsFailDuringAuthoring()
    {
        var groups = RelationQuery.Expression().Source<Line>().GroupBy(l => new { l.Order, l.Sku });
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key.Order, Total = g.Sum(l => l.Quantity) }));
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key, Total = g.Count() }));
        Assert.Throws<ArgumentException>(() => groups.Select(g => new { g.Key, Total = g.Sum(l => (double)l.Quantity) }));
    }
}
