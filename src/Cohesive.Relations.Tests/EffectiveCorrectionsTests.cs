namespace Cohesive.Relations.Tests;

public sealed class EffectiveCorrectionsTests
{
    sealed record Row(string Label, bool Visible);
    sealed record Patch(string[] Labels, bool Visible);

    [Fact]
    public void CaptureEditsBeforeBaseAndPreserveRankAcrossCancellationAndRecreation()
    {
        List<string?> pre = [], post = [];
        var window = new LatestWindow<int, string, Row>(StringComparer.Ordinal)
            .Select((_, r) => pre.Add(r?.Label), where: r => r.Visible)
            .Select((_, r) => post.Add(r?.Label), afterSelection: r => r.Visible);
        var edits = window.Corrections<string, Patch>(StringComparer.Ordinal, (_, p) => new(p.Labels[0], p.Visible));
        string[] labels = ["hidden"];
        edits.Replace(1, "B", "z", new(labels, false), 4, 10);
        labels[0] = "mutated";
        window.Replace(1, "A", new("A", true), 0, 20);
        window.Replace(1, "B", new("B", true), 2, 15);
        window.AdvanceTo(2);
        window.AdvanceTo(4);
        Assert.Equal(["A", "B", "A"], pre);
        Assert.Equal(["A", "B", null], post);
        edits.Replace(1, "B", "Z", new(["winner"], true), 4, 9);
        edits.Replace(1, "A", "z", new(["older"], true), 4, 9);
        Assert.Equal("winner", post.Last());
        window.Replace(1, "B", null, 0, 0);
        Assert.Equal("older", post.Last());
        window.Replace(1, "B", new("recreated", true), 2, 15);
        Assert.Equal("winner", post.Last());
        Assert.Throws<ArgumentOutOfRangeException>(() => edits.Replace(1, "B", "Z", new(["bad"], true), 3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.AdvanceTo(3));
        edits.Remove(1, "B", "Z");
        Assert.Null(post.Last());
        window.AdvanceTo(10);
        Assert.Equal("recreated", post.Last());
        Assert.Throws<InvalidOperationException>(() =>
            window.Corrections<int, Row>(Comparer<int>.Default, (a, _) => a));
    }

    [Fact]
    public void ComposeInRegistrationOrderAndPublishOnceAtCoincidentBoundaries()
    {
        List<string?> seen = [];
        var window = new LatestWindow<int, int, string>(Comparer<int>.Default)
            .Select((_, row) => seen.Add(row));
        var prefix = window.Corrections<string, Patch>(StringComparer.Ordinal, (s, edit) => edit.Labels[0] + s);
        var suffix = window.Corrections<int, string>(Comparer<int>.Default, (s, edit) => s + edit);
        var data = new[] { "pre" };
        prefix.Replace(1, 1, "p", new(data, true), 2, 6);
        data[0] = "bad";
        suffix.Replace(1, 1, 1, "post", 2, 9);
        suffix.Replace(1, 1, 2, "skipped", 3, 4);
        window.Replace(1, 1, "X", 2, 9);
        window.AdvanceTo(2);
        window.AdvanceTo(6);
        window.AdvanceTo(9);
        Assert.Equal(["preXpost", "Xpost", null], seen);
    }

    [Fact]
    public void RejectReentrancyAndDiscardAfterMergeFailure()
    {
        var window = new LatestWindow<int, int, string>(Comparer<int>.Default).Select((_, _) => { });
        var edits = window.Corrections<int, string>(Comparer<int>.Default, (a, b) =>
        {
            window.AdvanceTo(1);
            return a + b;
        });
        window.Replace(1, 1, "a", 0, 5);
        Assert.Throws<InvalidOperationException>(() => edits.Replace(1, 1, 1, "b", 0, 1));
        Assert.Throws<InvalidOperationException>(() => window.AdvanceTo(2));
        Assert.Throws<InvalidOperationException>(() => edits.Remove(1, 1, 1));
    }

    [Fact]
    public void BackdatedReplacementsMatchIndependentRecomputation()
    {
        var random = new Random(633);
        Dictionary<int, string> actual = [];
        var window = new LatestWindow<int, int, Row>(Comparer<int>.Default)
            .Select((key, row) =>
            {
                if (row is null) actual.Remove(key);
                else actual[key] = row.Label;
            }, afterSelection: row => row.Visible);
        var edits = window.Corrections<int, Row>(Comparer<int>.Default, (_, edit) => edit);
        Dictionary<(int Group, int Id, int Revision), (long From, long Until, Row Value)> history = [];
        for (int i = 0; i < 800; i++)
        {
            if (i % 8 == 0) window.AdvanceTo(window.Tick + random.Next(4));
            else
            {
                int group = random.Next(3), id = random.Next(3), rev = random.Next(-2, 3);
                long from = window.Tick + random.Next(-8, 5), until = from + random.Next(1, 20);
                Row? row = i % 9 == 0 ? null : new($"r{i}", random.Next(3) != 0);
                var key = (group, id, Math.Max(-1, rev));
                if (row is null) history.Remove(key);
                else history[key] = (from, until, row);
                if (rev < 0) window.Replace(group, id, row, from, until);
                else edits.Replace(group, id, rev, row, from, until);
            }
            var live = history.Where(x => x.Value.From <= window.Tick && window.Tick < x.Value.Until).ToArray();
            Dictionary<int, string> expected = [];
            foreach (var group in live.Where(x => x.Key.Revision == -1).GroupBy(x => x.Key.Group))
            {
                var basis = group.OrderByDescending(x => x.Value.From).ThenBy(x => x.Key.Id).First();
                var row = live.Where(x => x.Key.Group == group.Key && x.Key.Id == basis.Key.Id && x.Key.Revision >= 0)
                    .OrderByDescending(x => x.Value.From).ThenBy(x => x.Key.Revision)
                    .Select(x => x.Value.Value).FirstOrDefault() ?? basis.Value.Value;
                if (row.Visible) expected[group.Key] = row.Label;
            }
            Assert.Equal(expected.OrderBy(x => x.Key), actual.OrderBy(x => x.Key));
        }
    }
}
