namespace Cohesive.Relations.Tests;

public sealed class WindowSnapshotTests
{
    sealed class Detail
    {
        public int Quantity { get; set; }
        public string[]? Tags { get; set; }
    }

    sealed record Batch(long From, long Until, IReadOnlyList<Detail?> Items, List<int> Codes)
    {
        public int Computed => throw new InvalidOperationException("Do not evaluate me");
    }

    [Fact]
    public void CompiledWindowDetachesNestedRowsAndListsBeforeActivation()
    {
        var query = RelationQuery.Expression();
        var clock = query.Clock();
        var plan = query.Source<Batch>().Where(r => r.From <= clock.Value && clock.Value < r.Until)
            .CompileWindow(clock);
        Batch? current = null;
        var window = plan.Open<int>((_, row) => current = row);
        var detail = new Detail { Quantity = 2, Tags = ["old"] };
        Detail?[] rows = [detail, null, new Detail()];
        var batch = new Batch(5, 10, rows, [12]);
        window.Replace(1, batch);
        detail.Quantity = 3;
        detail.Tags[0] = "changed";
        batch.Codes.Clear();
        Array.Clear(rows);
        Assert.Null(current);
        window.AdvanceTo(5);
        Assert.NotNull(current);
        Assert.Equal(2, current.Items[0]!.Quantity);
        Assert.Equal("old", current.Items[0]!.Tags![0]);
        Assert.Null(current.Items[1]);
        Assert.Null(current.Items[2]!.Tags);
        Assert.Equal([12], current.Codes);
        window.AdvanceTo(10);
        Assert.Null(current);
    }

    [Fact]
    public void ReusingAnArrayAcrossActiveAndPendingOwnersKeepsSeparateSnapshots()
    {
        Dictionary<int, int[]?> seen = [];
        var window = new IncrementalWindow<int, int[]>((id, value) => seen[id] = value, initialTick: -1);
        int[] buffer = [1];
        window.Replace(1, buffer, -1, 10);
        buffer[0]++;
        window.Replace(2, buffer, 1, 5);
        buffer[0]++;
        window.AdvanceTo(1);
        Assert.Equal([1], seen[1]);
        Assert.Equal([2], seen[2]);
        window.Replace(1, null, 0, 0);
        Assert.Null(seen[1]);
    }

    record Base(int Id);
    sealed record Extended(int Id, string Extra) : Base(Id);
    sealed record Recursive(Recursive? Next, int Id = 1);

    [Fact]
    public void RejectUnsupportedShapesAndPreservePendingStateOnCaptureFailure()
    {
        var error = Assert.Throws<NotSupportedException>(() => new IncrementalWindow<int, Recursive>((_, _) => { }));
        Assert.Contains("capture", error.Message);
        var manual = new IncrementalWindow<int, Recursive>((_, _) => { }, value => value);
        manual.Replace(0, new(Next: null), 1, 2);
        Base? seen = null;
        var window = new IncrementalWindow<int, Base>((_, value) => seen = value);
        window.Replace(0, new(1), 2, 4);
        Assert.Throws<NotSupportedException>(() => window.Replace(0, new Extended(2, "extra"), 1, 2));
        window.AdvanceTo(2);
        Assert.Equal(new Base(1), seen);
    }
}
