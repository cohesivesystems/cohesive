using Cohesive.Integrations.Authoring;

namespace Cohesive.Tests.Integrations;

public sealed class SingleAttemptRequestTests
{
    public sealed record Prompt(string Text);
    public sealed record Answer(string Text);

    sealed class Model : IntegrationModel<Prompt>
    {
        public RequestHandle<Prompt,Answer> Sample { get; }
        public Model() : base("planner/model", "1") => Sample = Request<Prompt>("sample").Result<Answer>("answer");
    }

    [Fact]
    public async Task AnUncertainProviderFailurePropagatesWithoutRetry()
    {
        var model = new Model();
        int calls = 0;
        var sample = model.Sample.SingleAttempt(TimeSpan.FromMinutes(1)).BindSingleAttempt((input, ct) =>
        {
            calls++;
            return calls == 1 ? Task.FromException<Answer>(new IOException("reply lost"))
                : Task.FromResult(new Answer(input.Text + calls));
        });
        await Assert.ThrowsAsync<IOException>(() => sample.ExecuteAsync(new("request")));
        Assert.Equal(1, calls);
        Assert.Equal("request2", (await sample.ExecuteAsync(new("request"))).Text);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sample.ExecuteAsync(new("request"), canceled.Token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void BindingRequiresAnExplicitCompatiblePolicy()
    {
        var request = new Model().Sample;
        Assert.Throws<InvalidOperationException>(() => request.BindSingleAttempt((_, _) => Task.FromResult(new Answer(""))));
        Assert.Throws<ArgumentOutOfRangeException>(() => request.SingleAttempt(TimeSpan.Zero));
        request.SingleAttempt(TimeSpan.FromSeconds(30));
        using var http = new HttpClient { BaseAddress = new("http://fixture/") };
        Assert.Throws<InvalidOperationException>(() => request.BindRepeatableJsonQuery(http, "sample"));
        Assert.Throws<InvalidOperationException>(() => request.BindIdempotentJson(http, "submit", "result/"));
    }
}
