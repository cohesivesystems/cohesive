using Cohesive.Host.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using Cohesive.Execution;
using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    public sealed record Page(int[] Rows, string? Next);
    static readonly IngestionLedgerAddress Address = new("meter/feed", "site", "usage", "local");

    sealed class Source(params object[] responses) : HttpMessageHandler
    {
        readonly Queue<object> pages = new(responses);
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(pages.Dequeue() switch
            {
                Page page => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page) },
                HttpStatusCode code => new HttpResponseMessage(code),
                _ => throw new InvalidOperationException()
            });
        }
    }

    static HttpClient Client(Source source) => new(source) { BaseAddress = new("https://meter.test/") };

    static HttpCursorIngestion<Page, int> Feed(HttpClient http, IIngestionLedger ledger, Func<int, CancellationToken, Task> sink,
        string revision = "1", int parallel = 1) =>
        new(Address, http, "/samples", "source/v1", page => page.Rows, page => page.Next, sink, ledger, revision, parallel);

    [Fact]
    public async Task RealProcessResumesFromCommittedTokenAndRechecksIdlePage()
    {
        const string token = "b+&/=?漢";
        var source = new Source(new Page([1, 2], token), new Page([], token), new Page([2, 3], "z"));
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        List<int> seen = [];
        Task Publish(int row, CancellationToken ct) { seen.Add(row); return Task.CompletedTask; }
        var first = Feed(http, ledger, Publish);
        var compilation = first.Compile(null);
        var definition = compilation.Documents.Single(d => d.Kind == IngestionDefinitionDocuments.SeparateLedgerKind);
        Assert.NotNull(definition.GetDefinition<IngestionDefinition>().AdvanceLedger);
        Assert.Equal(2, await first.PollAsync());
        var checkpoint = await ledger.ReadAsync(Address, default);
        Assert.Equal(definition.Reference, checkpoint!.Definition);
        Assert.Equal(new IngestionCursorPosition("source/v1", token), checkpoint.Position);
        var replacement = Feed(http, ledger, Publish);
        Assert.Equal(0, await replacement.PollAsync());
        Assert.Equal(checkpoint, await ledger.ReadAsync(Address, default));
        Assert.Equal(2, await replacement.PollAsync());
        Assert.Equal(2, (await ledger.ReadAsync(Address, default))!.Revision);
        var next = "/samples?cursor=" + Uri.EscapeDataString(token);
        Assert.Equal(["/samples", next, next], source.Paths);
        Assert.Equal([1, 2, 2, 3], seen);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Feed(http, ledger, Publish, "2").PollAsync());
        Assert.Equal(3, source.Paths.Count);
    }

    [Fact]
    public async Task FailedRecordLeavesCheckpointAndReplaysTheWholePage()
    {
        var page = new Page([1, 2, 3], "b");
        var source = new Source(new Page([], "a"), page, page);
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        List<int> writes = [];
        var host = Feed(http, ledger, (item, _) =>
        {
            writes.Add(item);
            if (writes.Count == 2) throw new HttpRequestException("sink");
            return Task.CompletedTask;
        });
        await host.PollAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            host.RunAsync(TimeSpan.FromMilliseconds(10), _ => throw new InvalidOperationException(), default));
        Assert.Equal(1, (await ledger.ReadAsync(Address, default))!.Revision);
        Assert.Equal(3, await host.PollAsync());
        Assert.Equal([1, 2, 1, 2, 3], writes);
        Assert.Equal(["/samples", "/samples?cursor=a", "/samples?cursor=a"], source.Paths);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    public async Task RejectInvalidContinuationBeforePublication(string? next)
    {
        using var http = Client(new Source(new Page([], "a"), new Page([1], next)));
        var ledger = new InMemoryIngestionLedger();
        var host = Feed(http, ledger, (_, _) => throw new InvalidOperationException("unexpected publication"));
        await host.PollAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => host.PollAsync());
        Assert.Equal(1, (await ledger.ReadAsync(Address, default))!.Revision);
    }

    [Fact]
    public async Task ConcurrentReplacementCannotOverwriteProgress()
    {
        var ledger = new InMemoryIngestionLedger();
        using var first = Client(new Source(new Page([1], "superseded")));
        using var second = Client(new Source(new Page([2], "winner")));
        var replacement = Feed(second, ledger, (_, _) => Task.CompletedTask);
        var original = Feed(first, ledger, (_, ct) => replacement.PollAsync(ct));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => original.PollAsync());
        Assert.Contains("Conflict", failure.Message);
        Assert.Equal(new IngestionCursorPosition("source/v1", "winner"), (await ledger.ReadAsync(Address, default))!.Position);
    }

    sealed class LostReplyLedger : IIngestionLedger
    {
        readonly InMemoryIngestionLedger state = new();

        public ValueTask<IngestionLedgerEntry?> ReadAsync(IngestionLedgerAddress address, CancellationToken ct) =>
            state.ReadAsync(address, ct);

        public async ValueTask<IngestionLedgerResult> AdvanceAsync(ExecutionDefinitionDocument advance, CancellationToken ct)
        {
            await state.AdvanceAsync(advance, ct);
            return IngestionLedgerResult.Unknown();
        }
    }

    [Fact]
    public async Task LostLedgerAcknowledgementRequiresFreshObservationBeforeAnotherGet()
    {
        var ledger = new LostReplyLedger();
        var source = new Source(new Page([4], "a"), new Page([], "a"));
        using var client = Client(source);
        var writes = 0;
        Task Publish(int row, CancellationToken ct) { writes++; return Task.CompletedTask; }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Feed(client, ledger, Publish).PollAsync());
        Assert.Contains("Unknown", failure.Message);
        Assert.Single(source.Paths);
        Assert.Equal(0, await Feed(client, ledger, Publish).PollAsync());
        Assert.Equal(["/samples", "/samples?cursor=a"], source.Paths);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task HostedWorkerRetriesTransientReadsAndCancelsBlockedSinkWithoutProgress()
    {
        var source = new Source(HttpStatusCode.ServiceUnavailable, new Page([8], "a"));
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        TaskCompletionSource publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddCursorIngestion(TimeSpan.FromMilliseconds(10), _ => Feed(http, ledger, (_, ct) =>
        {
            publishing.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }));
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        await publishing.Task.WaitAsync(timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(["/samples", "/samples"], source.Paths);
        Assert.Null(await ledger.ReadAsync(Address, default));
    }

    [Fact]
    public async Task BoundedPublishWaitsForAllRecordsAndPreventsOverlappingPolls()
    {
        using var http = Client(new Source(new Page([1, 2, 3], "end")));
        var ledger = new InMemoryIngestionLedger();
        TaskCompletionSource two = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        var feed = Feed(http, ledger, (_, ct) =>
        {
            if (Interlocked.Increment(ref started) == 2) two.TrySetResult();
            return release.Task.WaitAsync(ct);
        }, parallel: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = feed.PollAsync(timeout.Token);
        await two.Task.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.PollAsync(timeout.Token));
        Assert.Null(await ledger.ReadAsync(Address, default));
        Assert.Equal(2, started);
        release.SetResult();
        Assert.Equal(3, await pending);
        Assert.Equal(3, started);
        Assert.Equal(1, (await ledger.ReadAsync(Address, default))!.Revision);
    }

    [Fact]
    public async Task PinnedSiteRejectsHostOverrideAndPermanentFailureDoesNotRetry()
    {
        var source = new Source(HttpStatusCode.BadRequest);
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        Assert.Throws<ArgumentException>(() => new HttpCursorIngestion<Page, int>(Address, http, "//elsewhere/test",
            "v1", p => p.Rows, p => p.Next, (_, _) => Task.CompletedTask, ledger));
        Assert.Throws<ArgumentOutOfRangeException>(() => Feed(http, ledger, (_, _) => Task.CompletedTask, parallel: 0));
        var host = Feed(http, ledger, (_, _) => Task.CompletedTask);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => host.RunAsync(
            TimeSpan.FromMilliseconds(10), _ => throw new InvalidOperationException(), default));
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.Single(source.Paths);
        Assert.Null(await ledger.ReadAsync(Address, default));
    }
}
