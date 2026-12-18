namespace Cohesive.Relations.Tests;

public sealed class IncrementalGroupsTests
{
    sealed record Row(string? Group, int Id, string? Label);
    sealed record Total(string? Group, int Rows, int Ids, int Labels, int Missing);

    [Fact]
    public void ReplacementsMatchFullRecomputation()
    {
        var groups = new IncrementalGroups<int, Row, string?>(r => r.Group);
        var ids = groups.CountDistinct(r => r.Id);
        var labels = groups.CountDistinct(r => r.Label);
        var missing = groups.CountWhere(r => r.Label is null);
        IReadOnlyList<Total> Snapshot() => groups.Snapshot((key, g) =>
            new Total(key, g.Count, g[ids], g[labels], g[missing]));
        var oracle = new Dictionary<int, Row[]>();
        var random = new Random(2401);
        string?[] values = [null, "", "a", "A", "b"];
        string? Pick() => values[random.Next(values.Length)];
        Assert.Empty(Snapshot());
        for (int i = 0; i < 500; i++)
        {
            int owner = random.Next(16);
            var rows = Enumerable.Range(0, random.Next(8))
                .Select(_ => new Row(Pick(), random.Next(5), Pick())).ToArray();
            oracle[owner] = rows;
            groups.Replace(owner, rows.Length == 0 ? null : rows);
            var expected = oracle.Values.SelectMany(x => x).GroupBy(r => r.Group)
                .OrderBy(g => g.Key is null).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new Total(g.Key, g.Count(), g.Select(r => r.Id).Distinct().Count(),
                    g.Select(r => r.Label).OfType<string>().Distinct().Count(), g.Count(r => r.Label is null)));
            Assert.Equal(expected, Snapshot());
        }
    }

    [Fact]
    public void RetractionUsesCapturedValuesAndSnapshotsStayStable()
    {
        var groups = new IncrementalGroups<string, int[], int>(r => r[0]);
        var distinct = groups.CountDistinct(r => r[1]);
        var buffer = new[] { new[] { 4, 1 }, new[] { 4, 1 } };
        groups.Replace("a", buffer);
        groups.Replace("b", [[4, 1], [4, 2]]);
        var before = groups.Snapshot((key, g) => (key, g.Count, g[distinct]));
        buffer[0][0] = 5;
        buffer[1][1] = 3;
        groups.Replace("a", []);
        Assert.Equal((4, 2, 2), Assert.Single(groups.Snapshot((key, g) => (key, g.Count, g[distinct]))));
        groups.Replace("b", null);
        Assert.Empty(groups.Snapshot((key, g) => key));
        Assert.Equal((4, 4, 2), Assert.Single(before));
    }

    [Fact]
    public void FailuresDoNotRetractExistingContributions()
    {
        var groups = new IncrementalGroups<int, int, int>(n => n);
        var measure = groups.CountWhere(n => n > 0 ? true : throw new ArgumentException());
        groups.Replace(1, [1, 2]);
        Assert.Throws<ArgumentException>(() => groups.Replace(1, [3, 0]));
        Assert.Throws<InvalidOperationException>(() => groups.CountDistinct(n => n));
        Assert.Throws<InvalidOperationException>(() => groups.Snapshot((key, g) =>
        {
            groups.Replace(1, null);
            return key;
        }));
        var other = new IncrementalGroups<int, int, int>(n => n);
        var foreign = other.CountWhere(_ => true);
        Assert.Throws<ArgumentException>(() => groups.Snapshot((key, g) => g[foreign]));
        Assert.Equal(new[] { 2, 1 }, groups.Snapshot((key, g) => key * g[measure],
            Comparer<int>.Create((a, b) => b.CompareTo(a))));
    }

    [Fact]
    public void SnapshotsNeverReevaluateSelectors()
    {
        int visits = 0;
        var groups = new IncrementalGroups<int, int, int>(n => { visits++; return n; });
        groups.Replace(1, [7, 7]);
        groups.Replace(2, [7]);
        groups.Replace(1, null);
        Assert.Equal(1, Assert.Single(groups.Snapshot((key, g) => g.Count)));
        Assert.Equal(3, visits);
    }
}
