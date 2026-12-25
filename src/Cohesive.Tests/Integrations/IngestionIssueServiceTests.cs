using System.Security.Claims;
using System.Text.Json;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Api;
using Cohesive.Host.Services;
using Cohesive.Integrations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    // This fixture supplies ClaimsPrincipal directly and has no authentication scheme to challenge.
    sealed class FixtureStatus : IAuthorizationMiddlewareResultHandler
    {
        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
            PolicyAuthorizationResult result)
        {
            if (result.Succeeded) return next(context);
            context.Response.StatusCode = result.Challenged ? 401 : 403;
            return Task.CompletedTask;
        }
    }

    static CursorFeedRegistration<Reading> IssueFeed(IServiceCollection services) =>
        services.AddCursorFeed<Page, Reading>(Address, _ => throw new InvalidOperationException("Unexpected HTTP"),
            "source/v1", Readings, p => p.Next, _ => ReadingCommand(new Echo()));

    [Fact]
    public async Task ServiceChecksPolicyAndExactConsumerBeforeReadingIssues()
    {
        var builder = WebApplication.CreateBuilder();
        var store = new Issues();
        builder.Services.AddSingleton<IIngestionIssueStore>(store);
        builder.Services.AddPostgresIngestion();
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, FixtureStatus>();
        builder.Services.AddCohesiveAuthorization().AddPolicy("review",
            policy => policy.RequireAuthenticatedUser().RequireClaim("role", "operator"));
        var feed = IssueFeed(builder.Services).IsolateInvalid(x => x.Id, x => x.Revision, x => x.Reason)
            .Live("/samples", TimeSpan.FromMinutes(1));
        feed.ExposeIssues("/meters/{source}/issues", "review", (key, issue) => new { key.RecordId, issue.Reason });
        Assert.Throws<InvalidOperationException>(() => feed.ExposeIssues("/meters/{source}/issues", "review", (_, i) => i));
        Assert.Throws<ArgumentException>(() => feed.ExposeIssues("/meters/issues", "review", (_, i) => i));
        await using var app = builder.Build();
        app.MapIngestionIssues();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints));
        var operation = endpoint.Metadata.GetRequiredMetadata<ApiOperation>();
        Assert.Equal("review", Assert.Single(operation.AuthorizationRequirements).Id);
        Assert.Equal("review", endpoint.Metadata.GetRequiredMetadata<IAuthorizeData>().Policy);
        Assert.Equal("GET", operation.Http!.Method);
        var middleware = new AuthorizationMiddleware(endpoint.RequestDelegate!,
            app.Services.GetRequiredService<IAuthorizationPolicyProvider>());
        await store.RecordAsync(new(Address, "one", 2), "invalid", default);
        async Task<DefaultHttpContext> Get(string? actor, string source = "site", int revision = 2)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            context.SetEndpoint(endpoint);
            context.Response.Body = new MemoryStream();
            context.Request.RouteValues = new(new { source, recordId = "one", revision });
            if (actor is not null) context.User = new(new ClaimsIdentity([new Claim("role", actor)], "test"));
            await middleware.Invoke(context);
            return context;
        }
        Assert.Equal(401, (await Get(null)).Response.StatusCode);
        Assert.Equal(403, (await Get("provider")).Response.StatusCode);
        Assert.Equal(404, (await Get("operator", "other")).Response.StatusCode);
        Assert.Equal(404, (await Get("operator", revision: 1)).Response.StatusCode);
        var ok = await Get("operator");
        Assert.Equal(200, ok.Response.StatusCode);
        ok.Response.Body.Position = 0;
        using var payload = await JsonDocument.ParseAsync(ok.Response.Body);
        Assert.Equal("invalid", payload.RootElement.GetProperty("reason").GetString());
        Assert.Equal("one", payload.RootElement.GetProperty("recordId").GetString());
    }

    [Fact]
    public async Task MissingIsolationAndUnknownPolicyFailBeforeServing()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IIngestionIssueStore>(new Issues());
        builder.Services.AddCohesiveAuthorization();
        var prefix = IssueFeed(builder.Services);
        Assert.Throws<InvalidOperationException>(() => prefix.ExposeIssues("/meters/{source}", "review", (_, r) => r));
        var isolated = prefix.IsolateInvalid(x => x.Id, x => x.Revision, x => x.Reason);
        Assert.Throws<ArgumentException>(() => isolated.Live("/samples", TimeSpan.FromSeconds(1), 2));
        isolated.Live("/samples", TimeSpan.FromSeconds(1)).ExposeIssues("/meters/{source}", "review", (_, r) => r);
        await using var app = builder.Build();
        Assert.Throws<InvalidOperationException>(() => app.MapIngestionIssues());
        Assert.Empty(((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints));
    }
}
