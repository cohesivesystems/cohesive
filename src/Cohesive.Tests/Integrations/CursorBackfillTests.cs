using System.Net;
using System.Net.Http.Json;
using Cohesive.Execution;
using Cohesive.Host.Services;
using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    static HttpCursorIngestion<Page, int> Archive(HttpClient http, IIngestionLedger ledger, CursorEnd until,
        Func<int, CancellationToken, Task> publish) =>
        new(Address, http, "/history", "source/v1", p => p.Rows, p => p.Next, publish, ledger, until);

    [Fact]
    public async Task EmptyAdvancingPageDoesNotTruncateBackfillAndExhaustionSurvivesReplacement()
    {
        var source = new Source(new Page([], "+/"), new Page([3], "b"), new Page([], "b"));
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        var seen = new List<int>();
        Task Publish(int n, CancellationToken ct) { seen.Add(n); return Task.CompletedTask; }
        var first = Archive(http, ledger, CursorEnd.EmptyPage, Publish);
        await first.RunBackfillAsync();
        var entry = await ledger.ReadAsync(Address, default);
        Assert.Equal(3, entry!.Revision);
        Assert.Equal(new IngestionCursorPosition("source/v1", null), entry.Position);
        await Archive(http, ledger, CursorEnd.EmptyPage, Publish).RunBackfillAsync();
        Assert.Equal([3], seen);
        Assert.Equal(["/history", "/history?cursor=%2B%2F", "/history?cursor=b"], source.Paths);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Feed(http, ledger, Publish).PollAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Archive(http, ledger, CursorEnd.NullCursor, Publish).RunBackfillAsync());
    }

    [Fact]
    public async Task TerminalRecordsMustCommitBeforeExhaustionAndReplayAfterRefusal()
    {
        var source = new Source(new Page([0], "a"), new Page([2], null), new Page([1], null));
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        var echo = new Echo();
        var feed = new HttpCursorIngestion<Page, int>(Address, http, "/history", "v1", p => p.Rows,
            p => p.Next, Publication(echo), ledger, CursorEnd.NullCursor);
        await Assert.ThrowsAsync<IngestionRejectedException>(() => feed.RunBackfillAsync());
        Assert.Equal(new IngestionCursorPosition("v1", "a"), (await ledger.ReadAsync(Address, default))!.Position);
        await feed.RunBackfillAsync();
        Assert.Equal(3, echo.Calls.Count);
        Assert.Equal(["/history", "/history?cursor=a", "/history?cursor=a"], source.Paths);
        Assert.Equal(new IngestionCursorPosition("v1", null), (await ledger.ReadAsync(Address, default))!.Position);
    }

    [Fact]
    public async Task LostTerminalConfirmationRequiresReadingTheLedgerBeforeRetry()
    {
        var source = new Source(new Page([4], null));
        using var http = Client(source);
        var ledger = new LostReplyLedger();
        var count = 0;
        Task Publish(int item, CancellationToken ct) { count++; return Task.CompletedTask; }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Archive(http, ledger, CursorEnd.NullCursor, Publish).RunBackfillAsync());
        Assert.Contains("Unknown", error.Message);
        await Archive(http, ledger, CursorEnd.NullCursor, Publish).RunBackfillAsync();
        Assert.Single(source.Paths);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task InvalidAndCancelledPagesNeverExhaustTheSource()
    {
        var source = new Source(new Page([1], null), new Page([1], null));
        using var http = Client(source);
        var ledger = new InMemoryIngestionLedger();
        var bad = Archive(http, ledger, CursorEnd.EmptyPage, (_, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidDataException>(() => bad.RunBackfillAsync());
        using var stop = new CancellationTokenSource();
        var cancelled = Archive(http, ledger, CursorEnd.NullCursor, (_, ct) =>
        {
            stop.Cancel();
            return Task.FromCanceled(ct);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.RunBackfillAsync(stop.Token));
        Assert.Null(await ledger.ReadAsync(Address, default));
    }

    [Fact]
    public async Task EndRuleIsPortableAndPartOfTheProtocol()
    {
        using var http = Client(new Source());
        var ledger = new InMemoryIngestionLedger();
        static Task Publish(int item, CancellationToken ct) => Task.CompletedTask;
        var empty = Archive(http, ledger, CursorEnd.EmptyPage, Publish);
        var exhausted = Archive(http, ledger, CursorEnd.NullCursor, Publish);
        static IngestionDefinition Read(HttpCursorIngestion<Page, int> feed)
        {
            var doc = feed.Compile(null).Documents.Single(d => d.Kind == IngestionDefinitionDocuments.SeparateLedgerKind);
            return ExecutionDefinitionJsonSerializer.Deserialize(ExecutionDefinitionJsonSerializer.Serialize(doc))
                .GetDefinition<IngestionDefinition>();
        }
        Assert.Equal(CursorEnd.EmptyPage, Read(empty).End);
        Assert.Equal(CursorEnd.NullCursor, Read(exhausted).End);
        Assert.Null(Read(Feed(http, ledger, Publish)).End);
        Assert.Throws<ArgumentOutOfRangeException>(() => Archive(http, ledger, (CursorEnd)99, Publish));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Feed(http, ledger, Publish).RunBackfillAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            empty.RunAsync(TimeSpan.FromSeconds(1), _ => { }, default));
    }

    [Fact]
    public async Task EmptyInitialPageCanFinishOrRemainLive()
    {
        using var client = Client(new Source(new Page([], null), new Page([], null)));
        var ledger = new InMemoryIngestionLedger();
        static Task Publish(int row, CancellationToken ct) => throw new InvalidOperationException();
        Assert.Equal(0, await Feed(client, ledger, Publish).PollAsync());
        Assert.Null(await ledger.ReadAsync(Address, default));
        await Archive(client, ledger, CursorEnd.EmptyPage, Publish).RunBackfillAsync();
        Assert.Equal(new IngestionCursorPosition("source/v1", null), (await ledger.ReadAsync(Address, default))!.Position);
    }

    [Fact]
    public async Task NonAdvancingTokenIsNotANullCursorEnd()
    {
        using var client = Client(new Source(new Page([], "c"), new Page([], "c")));
        var ledger = new InMemoryIngestionLedger();
        var feed = Archive(client, ledger, CursorEnd.NullCursor, (_, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.RunBackfillAsync());
        Assert.Equal(new IngestionCursorPosition("source/v1", "c"), (await ledger.ReadAsync(Address, default))!.Position);
    }

    sealed class InterleavedSource : HttpMessageHandler
    {
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ArchiveRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Page page;
            switch (request.RequestUri!.PathAndQuery)
            {
                case "/live":
                    await Waiting.Task.WaitAsync(ct);
                    page = new([0], "now");
                    break;
                case "/live?cursor=now":
                    Live.TrySetResult();
                    page = new([], "now");
                    break;
                case "/history":
                    Interlocked.Increment(ref ArchiveRequests);
                    Waiting.TrySetResult();
                    await Release.Task.WaitAsync(ct);
                    page = new([1], "before");
                    break;
                case "/history?cursor=before":
                    Interlocked.Increment(ref ArchiveRequests);
                    page = new([], "before");
                    break;
                default:
                    throw new InvalidOperationException("Unexpected source position");
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(page) };
        }
    }

    [Fact]
    public async Task HostedConsumersShareTheBindingButAdvanceIndependently()
    {
        var source = new InterleavedSource();
        using var http = new HttpClient(source) { BaseAddress = new("https://meter.test/") };
        var ledger = new InMemoryIngestionLedger();
        var echo = new Echo();
        var services = new ServiceCollection();
        var feed = services.AddCursorFeed<Page, int>(Address, _ => http, "v1",
            page => page.Rows, page => page.Next, _ => Publication(echo), _ => ledger);
        feed.Live("/live", every: TimeSpan.FromMilliseconds(15))
            .Backfill("/history", until: CursorEnd.EmptyPage);
        var archive = Address with { Flow = Address.Flow + "-backfill" };
        await using var provider = services.BuildServiceProvider();
        var workers = provider.GetServices<IHostedService>().Cast<BackgroundService>().ToArray();
        Assert.Equal(2, workers.Length);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var worker in workers) await worker.StartAsync(timeout.Token);
        try
        {
            await source.Live.Task.WaitAsync(timeout.Token);
            Assert.Equal(new IngestionCursorPosition("v1", "now"), (await ledger.ReadAsync(Address, default))!.Position);
            Assert.Null(await ledger.ReadAsync(archive, default));
            source.Release.TrySetResult();
            await workers[1].ExecuteTask!.WaitAsync(timeout.Token);
            Assert.False(workers[0].ExecuteTask!.IsCompleted);
            Assert.Equal(2, source.ArchiveRequests);
            Assert.Equal(new IngestionCursorPosition("v1", null), (await ledger.ReadAsync(archive, default))!.Position);
            Assert.Equal(2, echo.Calls.Count);
        }
        finally
        {
            foreach (var worker in workers) await worker.StopAsync(timeout.Token);
        }
    }

    [Fact]
    public void DuplicateOrInvalidPoliciesDoNotAddWorkers()
    {
        var services = new ServiceCollection();
        var feed = services.AddCursorFeed<Page, int>(Address, _ => throw new InvalidOperationException(), "v1",
            page => page.Rows, page => page.Next, _ => Publication(new Echo()), _ => new InMemoryIngestionLedger());
        Assert.Throws<ArgumentException>(() => feed.Backfill("/old", CursorEnd.EmptyPage, Address.Flow));
        Assert.Throws<ArgumentOutOfRangeException>(() => feed.Live("/live", TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => feed.Backfill("/old", (CursorEnd)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => feed.Backfill("/old", CursorEnd.NullCursor, maxConcurrency: 0));
        Assert.Empty(services);
        feed.Backfill("/old", CursorEnd.EmptyPage, flow: "once");
        Assert.Throws<ArgumentException>(() => feed.Backfill("/other", CursorEnd.NullCursor, flow: "once"));
        Assert.Single(services, s => s.ServiceType == typeof(IHostedService));
    }
}
