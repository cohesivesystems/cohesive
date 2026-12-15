using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class TypedLocalQueryTests
{
    sealed record Demand(string Id, string Sku, int Units);
    sealed record Stock(string Id, string Sku, int Available);
    sealed record Match(string Id, bool Covered);

    static RelationQuery<int, Match[]> Create()
    {
        var query = RelationQuery.Expression();
        var minimum = query.Parameter<int>("minimum");
        return query.Source<Demand>().Where(d => d.Units >= minimum.Value)
            .LeftJoin(query.Source<Stock>(), (d, s) => d.Sku == s.Sku && d.Units <= s.Available)
            .Select((d, s) => new Match(d.Id, d.Sku == s.Sku))
            .BuildArrayQuery(new("test/covered"), new("Covered"), minimum);
    }

    static readonly Demand[] Orders = [new("a", "x", 2), new("b", "y", 3), new("c", "z", 1)];
    static readonly Stock[] Inventory = [new("1", "x", 2), new("2", "y", 2)];

    [Fact]
    public void LocalSnapshotsPreserveResidualPredicateOuterRowsAndParameter()
    {
        var query = Create();
        var rows = query.EvaluateInMemory(1, s => s.Bind(Orders).Bind(Inventory), 3);
        Assert.Equal([new Match("a", true), new Match("b", false), new Match("c", false)], rows.OrderBy(r => r.Id).ToArray());
        Assert.Empty(query.EvaluateInMemory(4, s => s.Bind(Orders).Bind(Inventory), 3));
    }

    [Fact]
    public void MissingDuplicateAndOversizedSourcesFailClosed()
    {
        var query = Create();
        Assert.Throws<InvalidOperationException>(() => query.EvaluateInMemory(1, s => s.Bind(Orders), 3));
        Assert.Throws<ArgumentException>(() => query.EvaluateInMemory(1, s => s.Bind(Orders).Bind(Inventory), 2));
        Assert.Throws<ArgumentException>(() => query.EvaluateInMemory(1, s => s.Bind(Orders).Bind(Inventory.Concat(Inventory)), 5));
        Assert.Throws<OperationCanceledException>(() => query.EvaluateInMemory(1, s => s.Bind(Orders), 3, new(true)));
    }
}
