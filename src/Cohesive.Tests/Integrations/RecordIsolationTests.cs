using Cohesive.Integrations;
using Cohesive.Api.Execution.Services;
using Cohesive.Host.Services;
using Cohesive.Execution;
using Microsoft.Extensions.DependencyInjection;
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

    sealed record Reading(string Id, long Revision, string? Reason, int Value)
    {
        public string Alternate => Id;
    }

    static readonly IngestionIsolationPolicy Policy =
        IngestionIsolationPolicy.For<Reading>(r => r.Id, r => r.Revision, r => r.Reason);

    static Reading[] Readings(Page page) => page.Rows.Select(i =>
        new Reading("reading", i == 0 ? 2 : 1, i < 0 ? "invalid" : null, i)).ToArray();

    static IProcessPublication<Reading> ReadingCommand(Echo echo) =>
        echo.BindSource(Identity(), "tenant", "write", "meter", (Reading _) => "read", (_, row) => row.Value)
            .AsPublication([Status.Replay, Status.Applied], [Status.Conflict]);

    static HttpCursorIngestion<Page, Reading> Isolated(HttpClient client, Echo echo, InMemoryIngestionLedger ledger,
        Issues issues, int parallel = 1) =>
        new(Address, client, "/samples", "source/v1", Readings, p => p.Next, ReadingCommand(echo), ledger,
            maxConcurrency: parallel, isolation: new(issues, Policy));

    [Fact]
    public async Task LegacyCursorAdoptsExactPolicyAndRejectsDriftBeforeAcquisition()
    {
        var source = new Source(new Page([0], "a"), new Page([-1], "b"));
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        var echo = new Echo();
        var issues = new Issues();
        HttpCursorIngestion<Page, Reading> FeedWith(IngestionIsolationPolicy? policy) =>
            new(Address, http, "/samples", "source/v1", Readings, p => p.Next, ReadingCommand(echo), ledger,
                isolation: policy is null ? null : new(issues, policy));
        var old = FeedWith(null);
        var current = FeedWith(Policy);
        var binding = current.Compile(null).Binding!;
        Assert.NotEqual(old.Compile(null).Binding!.Reference, binding.Reference);
        var restored = ExecutionDefinitionJsonSerializer.Deserialize(ExecutionDefinitionJsonSerializer.Serialize(binding));
        Assert.Equal(Policy, restored.GetDefinition<IngestionProviderBinding>().Contract.Isolation);
        Assert.Equal(binding.Reference, FeedWith(Policy).Compile(null).Binding!.Reference);
        Assert.Equal(1, await old.PollAsync());
        Assert.Equal(1, await current.PollAsync());
        Assert.Equal(Policy, (await ledger.ReadAsync(Address, default))!.Isolation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => old.PollAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => FeedWith(Policy with { Key = "Alternate" }).PollAsync());
        Assert.Equal(["/samples", "/samples?cursor=a"], source.Paths);
    }

    [Fact]
    public void IsolationRejectsComputedOrMismatchedFields()
    {
        Assert.Throws<ArgumentException>(() => IngestionIsolationPolicy.For<Reading>(
            r => r.Id.Trim(), r => r.Revision, r => r.Reason));
        Assert.Throws<ArgumentException>(() => IngestionIsolationPolicy.For<Reading>(
            r => r.Id, r => r.Revision, r => r.Id));
        Assert.Throws<ArgumentException>(() => new IngestionRecordIsolation<Reading>(
            new Issues(), Policy with { Key = "Value" }));
        Assert.Throws<ArgumentException>(() => new IngestionRecordIsolation<Reading>(
            new Issues(), Policy with { Revision = "Missing" }));
    }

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
