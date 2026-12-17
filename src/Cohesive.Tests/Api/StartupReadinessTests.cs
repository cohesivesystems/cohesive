using System.Net;
using Cohesive.Adapters.AspNet;
using Cohesive.Prelude;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cohesive.Tests.Api;

public sealed class StartupReadinessTests
{
    sealed class Gate : IHostedService, IStartupReadiness
    {
        internal volatile bool Ready;
        public bool IsStartupReady => Ready;
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task OnlyAvailablePublishedReadsPassUntilEveryDependencyIsReady()
    {
        var primary = new Gate();
        var secondary = new Gate();
        var publication = new Gate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IHostedService>(primary);
        builder.Services.AddSingleton<IHostedService>(secondary);
        await using var app = builder.Build();
        app.UseStartupReadiness();
        var reads = new StartupReadPolicy("catalog", () => publication.Ready);
        app.MapGet("/catalog", () => "published").AllowDuringStartup(reads);
        app.MapMethods("/head", ["HEAD"], () => Results.Ok()).AllowDuringStartup(reads);
        app.MapGet("/internal", () => "private");
        app.MapGet("/private", () => "secret").AllowDuringStartup(reads);
        app.Use((context, next) =>
        {
            if (context.Request.Path != "/private") return next(context);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
        var writes = 0;
        app.MapPost("/catalog", () => Results.Ok(Interlocked.Increment(ref writes)));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        async Task Blocked(string path, bool post = false)
        {
            using var response = post ? await client.PostAsync(path, null) : await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }

        await Blocked("/catalog");
        publication.Ready = true;
        Assert.Equal("published", await client.GetStringAsync("/catalog"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/private")).StatusCode);
        using var head = await client.SendAsync(new(HttpMethod.Head, "/head"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        await Blocked("/internal");
        await Blocked("/catalog", post: true);
        primary.Ready = true;
        await Blocked("/internal");
        publication.Ready = false;
        await Blocked("/catalog");
        Assert.Equal(0, writes);
        secondary.Ready = true;
        Assert.Equal("private", await client.GetStringAsync("/internal"));
        Assert.Equal("published", await client.GetStringAsync("/catalog"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/private")).StatusCode);
        using var write = await client.PostAsync("/catalog", null);
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);
        Assert.Equal(1, writes);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/unknown")).StatusCode);
    }

    [Theory]
    [InlineData("post")]
    [InlineData("mixed")]
    [InlineData("duplicate")]
    public async Task InvalidPoliciesFailWhenEndpointsAreBuilt(string mode)
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var policy = new StartupReadPolicy("cache", () => true);
        var endpoint = app.MapMethods("/example", mode switch
        {
            "post" => ["POST"],
            "mixed" => ["GET", "PUT"],
            _ => ["GET"]
        }, () => "ok").AllowDuringStartup(policy);
        if (mode == "duplicate") endpoint.AllowDuringStartup(policy);
        var error = Assert.Throws<InvalidOperationException>(() =>
            ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToArray());
        Assert.Contains(mode == "duplicate" ? "exactly one" : "GET or HEAD", error.Message);
    }

    [Fact]
    public async Task MissingStartupContributorsFailWhenThePipelineIsBuilt()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        app.UseStartupReadiness();
        var error = Assert.Throws<InvalidOperationException>(() => ((IApplicationBuilder)app).Build());
        Assert.Contains(nameof(IStartupReadiness), error.Message);
    }
}
