using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Storage.Materialization;

namespace Cohesive.Tests;

public class PerInputMaterializationTests
{
    public sealed record Item(string Location, int Quantity);
    public sealed record Row(int Quantity);
    static RelationQuery<string, Row[]> Query(bool disjunction = false)
    {
        var q = RelationQuery.Expression();
        var p = q.Parameter<string>("place");
        var source = q.Source<Item>();
        var filtered = disjunction
            ? source.Where(r => (r.Location == p.Value && r.Quantity > 0) || (r.Location == p.Value && r.Quantity == 0))
            : source.Where(r => r.Quantity > 0 && p.Value == r.Location);
        return filtered.Select(r => new Row(r.Quantity)).BuildArrayQuery(new("stock"), new("Stock"), p);
    }

    sealed class Reader(RelationQuery<string, Row[]> query) : IRelationQueryReader<string, Row[]>
    {
        public RelationQuery<string, Row[]> Definition => query;
        public RelationQueryConsistency Consistency => RelationQueryConsistency.SingleSnapshot;
        public Task<Row[]> ReadAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<Row[]>(key == "A" ? [new Row(1)] : []);
    }

    static async IAsyncEnumerable<string> Locations()
    {
        yield return "A";
        await Task.Yield();
        yield return "B";
    }

    [Fact]
    public async Task RebuildMoveAndSameKeyRefreshReplaceWholeValuesIncludingEmpty()
    {
        var query = Query();
        var writes = new List<(string, int)>();
        var publisher = Materialization.DefinePerInput(new("pages"), query).Prepare(new Reader(query),
            _ => Locations(), (k, v, _) => { writes.Add((k, v.Length)); return Task.CompletedTask; });
        await publisher.RebuildAsync();
        await publisher.ApplyAsync(new Item("A", 1), new Item("B", 1));
        await publisher.ApplyAsync(new Item("B", 1), new Item("B", 0));
        Assert.Equal([("A", 1), ("B", 0), ("A", 1), ("B", 0), ("B", 0)], writes);
        await Assert.ThrowsAsync<ArgumentException>(() => publisher.ApplyAsync<Item>(null, null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            publisher.ApplyAsync(null, new Item("A", 1), new CancellationToken(true)));
    }

    [Fact]
    public async Task AmbiguousPredicateRequiresExplicitRouteAndLookupGetsImageSide()
    {
        var query = Query(disjunction: true);
        var declaration = Materialization.DefinePerInput(new("pages"), query);
        var reads = new Reader(query);
        Task Replace(string k, Row[] v, CancellationToken ct) => Task.CompletedTask;
        Assert.Contains("Missing publication routes", Assert.Throws<InvalidOperationException>(() =>
            declaration.Prepare(reads, _ => Locations(), Replace)).Message);
        var sides = new List<MaterializationImageSide>();
        declaration.Route<Item>((row, side, _) => { sides.Add(side); return ValueTask.FromResult(row.Location); });
        Assert.Throws<ArgumentException>(() => declaration.Prepare(new Reader(Query()), _ => Locations(), Replace));
        var publisher = declaration.Prepare(reads, _ => Locations(), Replace);
        await publisher.ApplyAsync(new Item("A", 1), null);
        await publisher.ApplyAsync(null, new Item("B", 1));
        Assert.Equal([MaterializationImageSide.Before, MaterializationImageSide.After], sides);
    }
}
