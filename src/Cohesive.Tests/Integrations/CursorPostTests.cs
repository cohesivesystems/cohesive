using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Host.Services;
using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    static readonly CursorPost Post = new("/pages", "AfterKey");

    sealed class JsonSource(params object[] replies) : HttpMessageHandler
    {
        readonly Queue<object> pending = new(replies);
        public List<string?> Tokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://meter.test/pages", request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            var body = await request.Content.ReadFromJsonAsync<JsonElement>(ct);
            var member = Assert.Single(body.EnumerateObject());
            Assert.Equal("AfterKey", member.Name);
            Tokens.Add(member.Value.GetString());
            return pending.Dequeue() switch
            {
                Page page => new(HttpStatusCode.OK) { Content = JsonContent.Create(page) },
                HttpStatusCode status => new(status),
                _ => throw new InvalidOperationException("Unexpected poll")
            };
        }
    }

    static HttpClient Site(JsonSource source) => new(source) { BaseAddress = new("https://meter.test/") };

    static HttpCursorIngestion<Page, int> PollPost(HttpClient client, IIngestionLedger ledger, CursorPost read) =>
        new(Address, client, read, "source/v1", p => p.Rows, p => p.Next, (_, _) => Task.CompletedTask, ledger);

    [Fact]
    public async Task JsonPostResumesExactTokenAndRejectsWireChangesBeforeCallingTheSource()
    {
        const string token = "a+/&=漢";
        var source = new JsonSource(new Page([1], token), new Page([], token), new Page([2], "next"));
        using var client = Site(source);
        var ledger = new InMemoryIngestionLedger();
        var feed = PollPost(client, ledger, Post);
        var doc = feed.Compile(null).Documents.Single(d => d.Kind == IngestionDefinitionDocuments.SeparateLedgerKind);
        var restored = ExecutionDefinitionJsonSerializer.Deserialize(ExecutionDefinitionJsonSerializer.Serialize(doc));
        Assert.Equal(Post, restored.GetDefinition<IngestionDefinition>().Post);
        Assert.Equal(1, await feed.PollAsync());
        var saved = await ledger.ReadAsync(Address, default);
        Assert.Equal(0, await PollPost(client, ledger, Post).PollAsync());
        Assert.Equal(saved, await ledger.ReadAsync(Address, default));
        foreach (var other in new[] { Post with { Path = "/other" }, Post with { CursorProperty = "afterKey" } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => PollPost(client, ledger, other).PollAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Feed(client, ledger, (_, _) => Task.CompletedTask).PollAsync());
        Assert.Equal(1, await PollPost(client, ledger, Post).PollAsync());
        Assert.Equal([null, token, token], source.Tokens);
    }

    [Theory]
    [InlineData("//other.test/read", "key")]
    [InlineData("https://other.test/read", "key")]
    [InlineData("/pages?key=x", "key")]
    [InlineData("/pages", " ")]
    public void InvalidPostBindingsFailAtSetup(string path, string field)
    {
        using var http = Site(new JsonSource());
        Assert.Throws<ArgumentException>(() => PollPost(http, new InMemoryIngestionLedger(), new(path, field)));
    }

    [Fact]
    public async Task PostFailureDoesNotPublishOrAdvance()
    {
        var source = new JsonSource(HttpStatusCode.Accepted, HttpStatusCode.ServiceUnavailable, new Page([1], "t"));
        using var http = Site(source);
        var ledger = new InMemoryIngestionLedger();
        var feed = PollPost(http, ledger, Post);
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.PollAsync());
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => feed.PollAsync());
        Assert.Null(await ledger.ReadAsync(Address, default));
        Assert.Equal(1, await feed.PollAsync());
        Assert.Equal([null, null, null], source.Tokens);
    }

    [Fact]
    public async Task HostedLivePostRetriesTheSameBodyUntilTheCommandAccepts()
    {
        var source = new JsonSource(HttpStatusCode.ServiceUnavailable, new Page([0], "next"), new Page([2], "last"));
        using var client = Site(source);
        var ledger = new InMemoryIngestionLedger();
        var echo = new Echo();
        var services = new ServiceCollection();
        services.AddCursorFeed<Page, int>(Address, _ => client, "v1", p => p.Rows, p => p.Next,
            _ => Publication(echo), _ => ledger).Live(Post, TimeSpan.FromMilliseconds(10));
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(Assert.Single(provider.GetServices<IHostedService>()));
        await worker.StartAsync(default);
        await Assert.ThrowsAsync<IngestionRejectedException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([null, null, "next"], source.Tokens);
        Assert.Equal(new IngestionCursorPosition("v1", "next"), (await ledger.ReadAsync(Address, default))!.Position);
    }

    [Fact]
    public async Task HostedPostBackfillCommitsTheLastPageOnce()
    {
        // Echo maps 0 to Applied, 1 to Replay and 2 to Conflict.
        var source = new JsonSource(new Page([0], "a"), new Page([1], null));
        using var client = Site(source);
        var ledger = new InMemoryIngestionLedger();
        var echo = new Echo();
        var services = new ServiceCollection();
        services.AddCursorFeed<Page, int>(Address, _ => client, "v1", p => p.Rows, p => p.Next,
            _ => Publication(echo), _ => ledger).Backfill(Post, CursorEnd.NullCursor);
        for (var i = 0; i < 2; i++)
        {
            await using var provider = services.BuildServiceProvider();
            var worker = Assert.IsAssignableFrom<BackgroundService>(Assert.Single(provider.GetServices<IHostedService>()));
            await worker.StartAsync(default);
            await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal([null, "a"], source.Tokens);
        Assert.Equal(2, echo.Calls.Count);
    }
}
