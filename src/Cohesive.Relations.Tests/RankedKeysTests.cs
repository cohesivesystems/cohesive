namespace Cohesive.Relations.Tests;

public sealed class RankedKeysTests
{
    [Fact]
    public void TransfersAgreeWithFullScanAfterEveryChange()
    {
        var random = new Random(307);
        var index = new RankedKeys<int, int>();
        Dictionary<int, (long Rank, int[] Keys)> source = [];
        for (int i = 0; i < 1000; i++)
        {
            int owner = random.Next(15);
            if (i % 7 == 0)
            {
                source.Remove(owner);
                index.Remove(owner);
            }
            else
            {
                long rank = random.Next(-3, 4);
                var keys = Enumerable.Range(0, random.Next(10)).Select(_ => random.Next(12)).ToArray();
                source[owner] = (rank, keys.ToArray());
                index.Replace(owner, rank, keys);
                Array.Fill(keys, -1);
            }
            var groups = source.SelectMany(pair => pair.Value.Keys.Distinct()
                    .Select(key => (key, pair.Key, pair.Value.Rank)))
                .GroupBy(x => x.key).OrderBy(g => g.Key)
                .Select(g => g.OrderBy(x => x.Rank).ThenBy(x => x.Key).ToArray()).ToArray();
            Assert.Equal(groups.Select(g => (g[0].key, g[0].Key)), index.Winners());
            Assert.Equal(groups.SelectMany(g => g.Skip(1)).GroupBy(x => x.Key)
                .OrderBy(g => g.Key).Select(g => (g.Key, g.Count())), index.LossCounts());
        }
    }

    [Fact]
    public void RejectedCapturePreservesStateAndAmbiguousRankFailsClosed()
    {
        var index = new RankedKeys<string, string>(StringComparer.OrdinalIgnoreCase);
        index.Replace("A", long.MinValue, ["x"]);
        Assert.Throws<ArgumentNullException>(() => index.Replace("A", 1, ["y", null!]));
        Assert.Equal(("x", "A"), Assert.Single(index.Winners()));
        Assert.Throws<InvalidOperationException>(() => index.Replace("a", long.MinValue, ["x"]));
        Assert.Throws<InvalidOperationException>(() => index.LossCounts());
    }

    sealed record Offer(string[] Codes);

    [Fact]
    public void CallbackUsesOriginalStartAndTransfersOnExpiry()
    {
        var index = new RankedKeys<string, string>();
        var window = new LatestWindow<string, int, Offer>(Comparer<int>.Default)
            .SelectWithStart((owner, row, start) => index.Replace(owner, start, row?.Codes ?? []));
        var changes = window.Corrections<int, Offer>(Comparer<int>.Default, (_, edit) => edit);
        window.Replace("a", 1, new(["x"]), 0, long.MaxValue);
        window.Replace("Z", 2, new(["y"]), 0, 20);
        changes.Replace("Z", 2, 3, new(["x", "x"]), 5, 25);
        window.AdvanceTo(5);
        var saved = index.LossCounts();
        Assert.Equal(("x", "Z"), Assert.Single(index.Winners()));
        window.AdvanceTo(20);
        Assert.Equal(("x", "a"), Assert.Single(index.Winners()));
        Assert.Empty(index.LossCounts());
        Assert.Equal(("a", 1), Assert.Single(saved));
    }
}
