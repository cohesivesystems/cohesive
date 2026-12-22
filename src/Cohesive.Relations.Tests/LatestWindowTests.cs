namespace Cohesive.Relations.Tests;

public sealed class LatestWindowTests
{
    sealed record Detail(int[] Tags)
    {
        public int Computed => throw new InvalidOperationException("Must not read this");
    }
    sealed record Offer(string Name, bool Approved, Detail Detail);

    [Fact]
    public void NestedComputedGettersAreSkippedInsideListsAndRecords()
    {
        Detail[]? result = null;
        var window = new IncrementalWindow<int, Detail[]>((_, row) => result = row);
        var detail = new Detail([4]);
        window.Replace(1, [detail], 2, 5);
        detail.Tags[0] = 8;
        window.AdvanceTo(2);
        Assert.Equal(4, Assert.Single(result!).Tags[0]);

        Offer? offer = null;
        var nested = new IncrementalWindow<int, Offer>((_, row) => offer = row);
        nested.Replace(1, new("A", true, detail), 0, 1);
        detail.Tags[0] = 9;
        Assert.Equal(8, offer!.Detail.Tags[0]);
    }

    [Fact]
    public void FilterBeforeRankingAndCoalesceDuringClockJumps()
    {
        List<string?> all = [], approved = [];
        var window = new LatestWindow<int, string, Offer>(StringComparer.Ordinal)
            .Select((_, row) => all.Add(row?.Name))
            .Select((_, row) => approved.Add(row?.Name), where: x => x.Approved);
        var original = new Offer("base", true, new([1]));
        window.Replace(1, "base", original, long.MinValue, long.MaxValue);
        window.Replace(1, "z", original with { Name = "late" }, 2, 10);
        window.Replace(1, "Z", original with { Name = "tie", Approved = false }, 2, 6);
        window.Replace(1, "new", original with { Name = "next" }, 6, 8);
        window.AdvanceTo(2);
        window.AdvanceTo(6);
        window.AdvanceTo(6);
        window.Replace(1, "new", original with { Name = "edit", Approved = false }, 6, 8);
        window.Replace(1, "new", null, 1, 0);
        window.Replace(1, "z", original, 0, 6);
        window.AdvanceTo(long.MaxValue);
        Assert.Equal(["base", "tie", "next", "edit", "late", "base", null], all);
        Assert.Equal(["base", "late", "next", "late", "base", null], approved);
    }

    [Fact]
    public void CorrectionsMatchIndependentScanAcrossGroupsAndBoundaries()
    {
        var random = new Random(741);
        var source = new Dictionary<(int Group, int Id), (long Start, long End, Offer Row)>();
        var seen = new Dictionary<int, string>();
        var window = new LatestWindow<int, int, Offer>(Comparer<int>.Default)
            .Select((group, row) =>
            {
                if (row is null) seen.Remove(group);
                else seen[group] = row.Name;
            }, where: row => row.Approved);
        long now = 0;
        for (int i = 0; i < 1000; i++)
        {
            int group = random.Next(5), id = random.Next(12);
            if (i % 5 == 0)
            {
                now += random.Next(6);
                window.AdvanceTo(now);
            }
            else if (i % 7 == 0)
            {
                source.Remove((group, id));
                window.Replace(group, id, null, 0, 0);
            }
            else
            {
                long from = now + random.Next(-10, 6), until = from + random.Next(1, 24);
                var offer = new Offer($"row-{i}", random.Next(3) != 0, new([i]));
                source[(group, id)] = (from, until, offer);
                window.Replace(group, id, offer, from, until);
            }
            var expected = source.Where(p => p.Value.Start <= now && now < p.Value.End && p.Value.Row.Approved)
                .GroupBy(p => p.Key.Group).ToDictionary(g => g.Key,
                    g => g.OrderByDescending(p => p.Value.Start).ThenBy(p => p.Key.Id).First().Value.Row.Name);
            Assert.Equal(expected.OrderBy(p => p.Key), seen.OrderBy(p => p.Key));
        }
    }

    [Fact]
    public void RejectInvalidEditsAndPoisonFailedConsumers()
    {
        var window = new LatestWindow<int, int, string>(Comparer<int>.Default);
        Assert.Throws<InvalidOperationException>(() => window.AdvanceTo(0));
        window.Select((_, _) => throw new ApplicationException());
        window.Replace(1, 1, "a", 2, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Replace(1, 1, "b", 3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.AdvanceTo(-1));
        Assert.Throws<InvalidOperationException>(() => window.Select((_, _) => { }));
        Assert.Throws<ApplicationException>(() => window.AdvanceTo(2));
        Assert.Throws<InvalidOperationException>(() => window.AdvanceTo(3));
    }
}
