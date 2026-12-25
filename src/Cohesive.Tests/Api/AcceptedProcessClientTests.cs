using System.Net;
using Cohesive.Api.Execution.Services;

namespace Cohesive.Tests.Api;

public sealed class AcceptedProcessClientTests
{
    const string Location = "/app/answers/a-b_c";

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Polls_only_pending_results_and_returns_terminal_body(HttpStatusCode terminal)
    {
        var pending = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("pending") };
        pending.Headers.RetryAfter = new(TimeSpan.FromMilliseconds(1));
        var handler = new Handler(count => count == 1 ? pending : new(terminal) { Content = new StringContent("answer") });
        using var client = Client(handler);
        using var result = await AcceptedProcessClient.PollAsync(client, Location, TimeSpan.FromSeconds(5));
        Assert.Equal(terminal, result.StatusCode);
        Assert.Equal("answer", await result.Content.ReadAsStringAsync());
        Assert.Equal(2, handler.Requests);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Deadline_cancels_a_long_server_delay_without_another_request()
    {
        var handler = new Handler(_ => Pending());
        using var client = Client(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AcceptedProcessClient.PollAsync(client, Location, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Caller_cancellation_interrupts_pending_poll()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new Handler(_ => Pending());
        using var client = Client(handler);
        var poll = AcceptedProcessClient.PollAsync(client, Location, TimeSpan.FromMinutes(1), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData("https://example.org/other")]
    [InlineData("//example.org/other")]
    [InlineData("/\\example.org/other")]
    [InlineData("relative")]
    [InlineData("/result#fragment")]
    public async Task Rejects_nonlocal_or_ambiguous_paths_before_dispatch(string location)
    {
        var handler = new Handler(_ => throw new InvalidOperationException());
        using var client = Client(handler);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            AcceptedProcessClient.PollAsync(client, location, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, handler.Requests);
    }

    static HttpResponseMessage Pending() => new(HttpStatusCode.Accepted)
    {
        Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) }
    };

    static HttpClient Client(Handler handler) => new(handler) { BaseAddress = new("https://service.test/base/") };

    sealed class Handler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://service.test" + Location, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(++Requests));
        }
    }
}
