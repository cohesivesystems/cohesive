using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    sealed class Issues : IIngestionIssueStore
    {
        public Dictionary<IngestionIssueKey, IngestionIssue> Receipts { get; } = [];
        public bool FailWrite { get; set; }

        public ValueTask RecordAsync(IngestionIssueKey key, string reason, CancellationToken ct)
        {
            if (FailWrite) throw new IOException();
            Receipts.TryAdd(key, new(reason, false));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResolveAsync(IngestionIssueKey key, CancellationToken ct)
        {
            if (FailWrite) throw new IOException();
            if (Receipts.ContainsKey(key)) Receipts[key] = Receipts[key] with { Resolved = true };
            return ValueTask.CompletedTask;
        }

        public ValueTask<IngestionIssue?> FindAsync(IngestionIssueKey key, CancellationToken ct)
            => ValueTask.FromResult(Receipts.GetValueOrDefault(key));
    }

    static HttpCursorIngestion<Page, int> Isolated(HttpClient client, Echo echo, InMemoryIngestionLedger ledger,
        Issues issues, int parallel = 1) =>
        new(Address, client, "/samples", "source/v1", p => p.Rows, p => p.Next, Publication(echo), ledger,
            maxConcurrency: parallel)
        {
            Isolation = new(issues, i => new("reading", i == 0 ? 2 : 1, i < 0 ? "invalid" : null))
        };

    [Fact]
    public async Task InvalidRecordsKeepTheirOwnReceiptsAcrossReplays()
    {
        var source = new Source(new Page([0, -1, 0], "a"), new Page([-1], "b"), new Page([1, -1], "c"));
        using var http = Client(source);
        var issues = new Issues();
        var ledger = new InMemoryIngestionLedger();
        var echo = new Echo();
        var key = new IngestionIssueKey(Address, "reading", 1);
        Assert.Equal(3, await Isolated(http, echo, ledger, issues).PollAsync());
        Assert.Equal(2, echo.Calls.Count);
        Assert.Equal(new IngestionIssue("invalid", false), issues.Receipts[key]);
        Assert.Equal(1, await Isolated(http, echo, ledger, issues).PollAsync());
        Assert.Equal(2, await Isolated(http, echo, ledger, issues).PollAsync());
        Assert.Single(issues.Receipts);
        Assert.True(issues.Receipts[key].Resolved);
        Assert.Equal(3, echo.Calls.Count);
        Assert.Equal(3L, (await ledger.ReadAsync(Address, default))!.Revision);
    }

    [Fact]
    public async Task RefusedCorrectionCannotResolveOrAdvance()
    {
        using var http = Client(new Source(new Page([-1, 2], "a")));
        var ledger = new InMemoryIngestionLedger();
        var issues = new Issues();
        var feed = Isolated(http, new Echo(), ledger, issues);
        await Assert.ThrowsAsync<IngestionRejectedException>(() => feed.PollAsync());
        Assert.Null(await ledger.ReadAsync(Address, default));
        Assert.False(Assert.Single(issues.Receipts).Value.Resolved);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1, 1)]
    public async Task LostIssueWriteStopsBeforeProgress(int record, int calls)
    {
        using var http = Client(new Source(new Page([record], "a"), new Page([record], "a")));
        var echo = new Echo();
        var ledger = new InMemoryIngestionLedger();
        var issues = new Issues { FailWrite = true };
        await Assert.ThrowsAsync<IOException>(() => Isolated(http, echo, ledger, issues).PollAsync());
        Assert.Equal(calls, echo.Calls.Count);
        Assert.Null(await ledger.ReadAsync(Address, default));
        issues.FailWrite = false;
        Assert.Equal(1, await Isolated(http, echo, ledger, issues).PollAsync());
        Assert.Equal(calls * 2, echo.Calls.Count);
        Assert.Equal(1L, (await ledger.ReadAsync(Address, default))!.Revision);
    }

    [Fact]
    public void ParallelIsolationIsRejectedBeforeReading()
    {
        var source = new Source();
        using var http = Client(source);
        Assert.Throws<ArgumentException>(() => Isolated(http, new Echo(), new(), new(), parallel: 2));
        Assert.Empty(source.Paths);
    }
}
