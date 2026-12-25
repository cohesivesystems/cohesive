using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class ContextualGroupsTests
{
    sealed record Line(string? Department, string? Sku);
    readonly record struct Key(string? Region, string? Department);

    [Fact]
    public void ReplacingOnlyContextMovesMembershipAndRetractsCapturedKeys()
    {
        var stock = new IncrementalGroups<int, Line, Key>.WithContext<string?[]>(
            (region, line) => new(region[0], line.Department));
        var owners = stock.CountOwners();
        var shared = stock.CountDistinctByOwnerThreshold(l => l.Sku, 2);
        var products = stock.CountDistinct(l => l.Sku);
        var missing = stock.CountWhere(l => l.Sku is null);
        var order = GroupOrder<Key>.By(k => k.Region).ThenBy(k => k.Department);
        var region = new string?[] { "East" };
        var rows = new Line[] { new("A", "x"), new("A", "x"), new("A", null) };
        var east = new Key("East", "A");
        var west = new Key("West", "A");
        IReadOnlyList<(Key, int, int, int, int, int)> Read() =>
            stock.Snapshot((k, g) => (k, g.Count, g[owners], g[shared], g[products], g[missing]), order);
        stock.Replace(1, region, rows);
        stock.Replace(2, region, rows);
        var saved = Read();
        region[0] = "West";
        stock.Replace(2, region, rows);
        stock.Replace(2, region, rows);
        Assert.Equal(new[] { (east, 3, 1, 0, 1, 1), (west, 3, 1, 0, 1, 1) }, Read());
        rows[0] = new("B", "other");
        stock.Replace(1, [], null);
        Assert.Equal((west, 3, 1, 0, 1, 1), Assert.Single(Read()));
        stock.Replace(2, [], []);
        Assert.Empty(Read());
        Assert.Equal((east, 6, 2, 1, 1, 2), Assert.Single(saved));
    }

    [Fact]
    public void FailedSelectionAndSnapshotReentryLeaveCapturedContextIntact()
    {
        var groups = new IncrementalGroups<int, int, (string?, int)>.WithContext<string?>(
            (label, n) => n < 0 ? throw new ArgumentException() : (label, n));
        var order = GroupOrder<(string? Label, int N)>.By(k => k.Label).ThenBy(k => k.N);
        groups.Replace(1, null, [2, 1]);
        Assert.Throws<ArgumentException>(() => groups.Replace(1, "new", [3, -1]));
        Assert.Throws<InvalidOperationException>(() => groups.Snapshot((key, g) =>
        {
            groups.Replace(1, "new", null);
            return key;
        }, order));
        Assert.Equal(new (string?, int)[] { (null, 1), (null, 2) }, groups.Snapshot((key, _) => key, order));
        Assert.Throws<InvalidOperationException>(() => groups.CountOwners());
    }

    [Fact]
    public void CompositeOrderUsesOrdinalStringsIndependentNullPlacementAndImmutableTieBreakers()
    {
        Key[] keys = [new(null, null), new(null, ""), new("a", "z"), new("A", "a"),
            new("A", null), new("A", "Z"), new("", "")];
        var baseOrder = GroupOrder<Key>.By(k => k.Region);
        var ascending = baseOrder.ThenBy(k => k.Department);
        var mixed = baseOrder.ThenBy(k => k.Department, QuerySortDirection.Descending, QueryNullPlacement.First);
        Assert.Equal(0, baseOrder.Compare(keys[3], keys[4]));
        Assert.Equal(new[] { 6, 5, 3, 4, 2, 1, 0 }.Select(i => keys[i]), keys.Order(ascending));
        Assert.Equal(new[] { 6, 4, 3, 5, 2, 0, 1 }.Select(i => keys[i]), keys.Order(mixed));
        Assert.Throws<ArgumentNullException>(() => baseOrder.ThenBy<int>(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => GroupOrder<Key>.By(k => k.Region, (QuerySortDirection)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => baseOrder.ThenBy(k => k.Department, nulls: (QueryNullPlacement)99));
        var groups = new IncrementalGroups<int, Key, Key>(k => k);
        groups.Replace(1, keys);
        Assert.Equal(keys.Order(mixed), groups.Snapshot((key, _) => key, mixed));
    }
}
