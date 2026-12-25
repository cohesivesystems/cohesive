namespace Cohesive.Relations.Tests;

public sealed class IncrementalWindowTests
{
    [Fact]
    public void GroupsFollowCapturedRowsAndSimultaneousEdges()
    {
        var groups = new IncrementalGroups<string, int, int>(i => i);
        var owners = groups.CountOwners();
        var window = new IncrementalWindow<string, int[]>(groups.Replace, rows => [.. rows], long.MinValue);
        int Count() => groups.Snapshot((_, g) => g[owners]).SingleOrDefault();
        int[] rows = [7, 7];
        window.Replace("A", rows, -2, 2);
        window.Replace("a", [7], -2, long.MaxValue);
        rows[0] = 9;
        window.AdvanceTo(-2);
        Assert.Equal(2, Count());
        window.AdvanceTo(2);
        Assert.Equal(1, Count());
        window.AdvanceTo(long.MaxValue);
        Assert.Equal(0, Count());
        Assert.Equal(0, window.BoundaryCount);
    }

    [Fact]
    public void CorrectionsReplaceTimersAndSkipUnseenIntervals()
    {
        List<string?> changes = [];
        var window = new IncrementalWindow<int, string>((_, value) => changes.Add(value), v => v);
        window.Replace(1, "now", 0, 2);
        window.Replace(1, "revised", -1, 9);
        for (int i = 0; i < 1000; i++)
            window.Replace(1, "future", 1, i + 2);
        Assert.Equal(1, window.BoundaryCount);
        window.AdvanceTo(1001);
        window.AdvanceTo(1001);
        window.Replace(2, "pending", 1002, 1100);
        window.Replace(2, null, 5, 0);
        Assert.Equal(0, window.BoundaryCount);
        Assert.Equal(["now", "revised", null], changes);
    }

    [Fact]
    public void FailedCaptureAndInvalidTimePreservePreviousSchedule()
    {
        List<string?> changes = [];
        var window = new IncrementalWindow<int, string>((_, value) => changes.Add(value),
            v => v == "bad" ? throw new FormatException() : v);
        window.Replace(1, "ok", 1, 2);
        Assert.Throws<FormatException>(() => window.Replace(1, "bad", 0, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Replace(1, "invalid", 3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.AdvanceTo(-1));
        window.AdvanceTo(1);
        window.Replace(1, null, 0, 0);
        Assert.Equal(["ok", null], changes);
    }

    [Fact]
    public void PartialConsumerFailureRequiresRebuild()
    {
        IncrementalWindow<int, string>? window = null;
        window = new((_, _) => window!.AdvanceTo(3), v => v);
        window.Replace(1, "future", 1, 2);
        Assert.Throws<InvalidOperationException>(() => window.AdvanceTo(1));
        Assert.Throws<InvalidOperationException>(() => window.Replace(1, null, 0, 0));
        Assert.Throws<InvalidOperationException>(() => window.AdvanceTo(4));
    }
}
