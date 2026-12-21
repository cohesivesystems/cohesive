namespace Cohesive.Relations.Tests;

public sealed class IncrementalGroupsTests
{
    sealed record Row(string? Group, int Id, string? Label);
    sealed record Total(string? Group, int Rows, int Ids, int Labels, int Missing);

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(1024)]
    public void RepeatedValuesRespectOwnerGroupAndColumnAcrossScanLimit(int length)
    {
        var groups = new IncrementalGroups<int, Row, string?>(r => r.Group);
        var owners = groups.CountOwners();
        var shared = groups.Values(r => r.Label).CountByMinimumOwners(1, 2, 3);
        var ids = groups.CountDistinctByOwnerThreshold(r => r.Id, 2);
        var rows = Enumerable.Range(0, length).Select(i => new Row(i % 2 == 0 ? "a" : null, 1, "x")).ToArray();
        groups.Replace(1, rows);
        groups.Replace(2, rows);
        var before = groups.Snapshot((key, g) => (key, g[owners], g[shared[2]], g[shared[3]], g[ids]));
        Assert.Equal([("a", 2, 1, 0, 1), (null, 2, 1, 0, 1)], before);
        groups.Replace(1, null);
        Assert.All(groups.Snapshot((_, g) => (g[owners], g[shared[1]], g[shared[2]], g[ids])),
            row => Assert.Equal((1, 1, 0, 0), row));
    }

    [Fact]
    public void UserComparerCanChangeBetweenReadsWithoutEdits()
    {
        int direction = 1;
        var order = Comparer<int>.Create((x, y) => direction * x.CompareTo(y));
        var groups = new IncrementalGroups<int, int, int>(x => x);
        groups.Replace(1, [2, 1]);
        Assert.Equal([1, 2], groups.Snapshot((k, _) => k, order));
        direction = -1;
        Assert.Equal([2, 1], groups.Snapshot((k, _) => k, order));
    }

    [Fact]
    public void FilteredMeasuresPreserveGroupsAndCountEachOwnerOnlyOnce()
    {
        var groups = new IncrementalGroups<int, Row, string?>(r => r.Group);
        var unnamed = groups.Where(r => r.Label is null);
        var rows = unnamed.Count();
        var loads = unnamed.CountOwners();
        var ids = unnamed.Values(r => r.Label is null ? r.Id : throw new InvalidOperationException());
        var distinct = ids.CountDistinct();
        var shared = ids.CountByMinimumOwners(2, 3);
        var snapshot = () => groups.Snapshot((k, g) =>
            (k, g.Count, g[rows], g[loads], g[distinct], g[shared[2]], g[shared[3]]));
        groups.Replace(1, [new("A", 1, null), new("A", 1, null), new("B", 1, "named")]);
        groups.Replace(2, [new("A", 1, null)]);
        Assert.Equal([("A", 3, 3, 2, 1, 1, 0), ("B", 1, 0, 0, 0, 0, 0)], snapshot());
        groups.Replace(2, [new("A", 1, "named")]);
        Assert.Equal(("A", 3, 2, 1, 1, 0, 0), snapshot()[0]);
    }

    [Fact]
    public void SparseThresholdsSelectOnceAndTrackContextMovesAndRetractions()
    {
        var groups = new IncrementalGroups<int, Row, string>.WithContext<string>(
            (region, row) => region + row.Group, where: row => row.Id != 0);
        int calls = 0;
        int[] minima = [4, 2, int.MaxValue];
        var levels = groups.Values(row =>
        {
            calls++;
            return row.Id < 0 ? throw new InvalidOperationException() : row.Label;
        }).CountByMinimumOwners(minima);
        minima[0] = 3;
        var owners = groups.CountOwners();
        var snapshot = () => groups.Snapshot((k, g) =>
            (k, g[owners], g[levels[2]], g[levels[4]], g[levels[int.MaxValue]]));
        Row[] rows = [new("x", 1, ""), new("x", 1, ""), new("x", 0, "skip"), new("x", 1, null)];
        for (int i = 1; i <= 5; i++)
            groups.Replace(i, "A", rows);
        var saved = snapshot();
        Assert.Equal(("Ax", 5, 1, 1, 0), Assert.Single(saved));
        Assert.Equal(15, calls);
        groups.Replace(1, "B", rows);
        groups.Replace(2, "B", rows);
        Assert.Equal([("Ax", 3, 1, 0, 0), ("Bx", 2, 1, 0, 0)], snapshot());
        Assert.Throws<InvalidOperationException>(() => groups.Replace(2, "A", [rows[0], new("x", -1, "bad")]));
        Assert.Equal([("Ax", 3, 1, 0, 0), ("Bx", 2, 1, 0, 0)], snapshot());
        groups.Replace(2, "B", null);
        Assert.Equal([("Ax", 3, 1, 0, 0), ("Bx", 1, 0, 0, 0)], snapshot());
        Assert.Equal(23, calls);
        Assert.Equal(("Ax", 5, 1, 1, 0), Assert.Single(saved));
    }

    [Fact]
    public void ThresholdsRejectInvalidDeclarationsAndForeignMeasures()
    {
        var groups = new IncrementalGroups<int, Row, string?>(row => row.Group);
        Assert.Throws<ArgumentNullException>(() => groups.Values<int>(null!));
        Assert.Throws<ArgumentNullException>(() => groups.Values(r => r.Id).CountByMinimumOwners(null!));
        Assert.Throws<ArgumentException>(() => groups.Values(r => r.Id).CountByMinimumOwners([]));
        Assert.Throws<ArgumentException>(() => groups.Values(r => r.Id).CountByMinimumOwners(2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => groups.Values(r => r.Id).CountByMinimumOwners(1, 0));
        var levels = groups.Values(r => r.Id).CountByMinimumOwners(1, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => levels[2]);
        var other = new IncrementalGroups<int, Row, string?>(row => row.Group);
        var foreign = other.Values(r => r.Id).CountByMinimumOwners(1, 3);
        groups.Replace(1, [new(null, 7, null)]);
        Assert.Throws<InvalidOperationException>(() => groups.Values(r => r.Id).CountByMinimumOwners(2));
        Assert.Throws<ArgumentException>(() => groups.Snapshot((_, g) => g[foreign[1]]));
        Assert.Equal(1, Assert.Single(groups.Snapshot((_, g) => g[levels[1]])));
    }

    [Fact]
    public void FilteringPrecedesGroupingAndFailedReplacementsPreserveContributions()
    {
        var groups = new IncrementalGroups<int, Row, string?>(
            row => row.Label ?? throw new InvalidOperationException(),
            where: row => row.Id < 0 ? throw new ArgumentException() : row.Label is not null);
        var count = groups.CountWhere(row => row.Label!.Length > 0);
        var distinct = groups.CountDistinct(row => row.Id);
        var owners = groups.CountOwners();
        var shared = groups.CountDistinctByOwnerThreshold(row => row.Id, 2);
        var rows = new Row[] { new(null, 1, null), new(null, 1, "a"), new(null, 2, null),
            new(null, 1, "a"), new(null, 3, null) };
        var snapshot = () => groups.Snapshot((key, g) =>
            (key, g.Count, g[count], g[distinct], g[owners], g[shared]));
        groups.Replace(1, rows);
        groups.Replace(2, [new(null, 1, "a")]);
        rows[1] = new(null, 9, "b");
        Assert.Equal(("a", 3, 3, 1, 2, 1), Assert.Single(snapshot()));
        Assert.Throws<ArgumentException>(() => groups.Replace(1, [new(null, 2, "b"), new(null, -1, "b")]));
        Assert.Equal(("a", 3, 3, 1, 2, 1), Assert.Single(snapshot()));
        groups.Replace(1, [new(null, 1, null)]);
        Assert.Equal(("a", 1, 1, 1, 1, 0), Assert.Single(snapshot()));
        groups.Replace(2, null);
        Assert.Empty(snapshot());
    }

    [Fact]
    public void ContextMovesOnlyIncludedRowsAndReplaysDoNotDuplicateMembership()
    {
        var groups = new IncrementalGroups<int, Row, string?>.WithContext<string>(
            (context, row) => context + row.Group, where: row => row.Label is null);
        var owners = groups.CountOwners();
        Row[] rows = [new("x", 1, ""), new("y", 2, null), new("x", 3, "held")];
        groups.Replace(1, "A", rows);
        groups.Replace(1, "B", rows);
        groups.Replace(1, "B", rows);
        Assert.Equal(("By", 1, 1), Assert.Single(groups.Snapshot((k, g) => (k, g.Count, g[owners]))));
        groups.Replace(1, "C", [rows[0]]);
        Assert.Empty(groups.Snapshot((k, _) => k));
    }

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

    [Fact]
    public void OwnerThresholdsMatchFullRecomputationAcrossGroupsAndMeasures()
    {
        var groups = new IncrementalGroups<int, Row, string?>(r => r.Group);
        var owners = groups.CountOwners();
        var all = groups.CountDistinct(r => r.Label);
        var one = groups.CountDistinctByOwnerThreshold(r => r.Label, 1);
        var two = groups.CountDistinctByOwnerThreshold(r => r.Label, 2);
        var three = groups.CountDistinctByOwnerThreshold(r => r.Label, 3);
        var levels = groups.Values(r => r.Label).CountByMinimumOwners([3, 1, 2]);
        var ids = groups.CountDistinctByOwnerThreshold(r => r.Id, 2);
        var rows = new Dictionary<int, Row[]>();
        var random = new Random(2501);
        string?[] values = [null, "", "a", "A"];
        string? Pick() => values[random.Next(values.Length)];
        for (int i = 0; i < 500; i++)
        {
            int owner = random.Next(8);
            var batch = Enumerable.Range(0, random.Next(10))
                .Select(_ => new Row(Pick(), random.Next(3), Pick())).ToArray();
            rows[owner] = batch;
            groups.Replace(owner, batch);
            var expected = rows.SelectMany(pair => pair.Value.Select(row => (Owner: pair.Key, Row: row)))
                .GroupBy(x => x.Row.Group)
                .OrderBy(g => g.Key is null).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g =>
                {
                    var counts = g.Where(x => x.Row.Label != null).GroupBy(x => x.Row.Label)
                        .Select(label => label.Select(x => x.Owner).Distinct().Count()).ToArray();
                    var sharedIds = g.GroupBy(x => x.Row.Id)
                        .Count(id => id.Select(x => x.Owner).Distinct().Count() >= 2);
                    return (g.Key, g.Count(), g.Select(x => x.Owner).Distinct().Count(), counts.Length,
                        counts.Length, counts.Count(n => n >= 2), counts.Count(n => n >= 3), sharedIds);
                });
            Assert.Equal(expected, groups.Snapshot((key, g) =>
                (key, g.Count, g[owners], g[all], g[one], g[two], g[three], g[ids])));
            Assert.Equal(expected, groups.Snapshot((key, g) =>
                (key, g.Count, g[owners], g[all], g[levels[1]], g[levels[2]], g[levels[3]], g[ids])));
        }
    }

    [Fact]
    public void SharingUsesCapturedOwnerContributionsAndRejectsBadDeclarations()
    {
        var groups = new IncrementalGroups<string, int[], int>(row => row[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => groups.CountDistinctByOwnerThreshold(r => r[1], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => groups.CountDistinctByOwnerThreshold(r => r[1], -1));
        Assert.Throws<ArgumentNullException>(() => groups.CountDistinctByOwnerThreshold<int>(null!, 2));
        var owners = groups.CountOwners();
        var shared = groups.CountDistinctByOwnerThreshold(row => row[1], minimumOwners: 2);
        var buffer = new[] { new[] { 1, 2 }, new[] { 1, 2 } };
        (int, int) Read() => Assert.Single(groups.Snapshot((_, g) => (g[owners], g[shared])));
        groups.Replace("A", buffer);
        groups.Replace("A", buffer);
        Assert.Equal((1, 0), Read());
        groups.Replace("a", [[1, 2]]);
        groups.Replace("B", [[1, 2]]);
        Assert.Equal((3, 1), Read());
        buffer[0][1] = 3;
        Assert.Throws<IndexOutOfRangeException>(() => groups.Replace("A", [[1, 4], [1]]));
        Assert.Equal((3, 1), Read());
        groups.Replace("A", null);
        Assert.Equal((2, 1), Read());
        groups.Replace("B", []);
        Assert.Equal((1, 0), Read());
        Assert.Throws<InvalidOperationException>(() => groups.CountOwners());
        Assert.Throws<InvalidOperationException>(() => groups.CountDistinctByOwnerThreshold(r => r[1], 2));
    }
}
