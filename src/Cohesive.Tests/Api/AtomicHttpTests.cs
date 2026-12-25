using Cohesive.Adapters.AspNet.Services;
using Cohesive.Api.Execution.Services;
using Cohesive.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Tests.Api;

public sealed class AtomicHttpTests
{
    enum Reply { Missing, Done }

    [Fact]
    public async Task RulesAreCheckedBeforeUseAndAdmissionUsesTheCurrentRequest()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddScoped(_ => OperationContext.Create());
        await using var app = builder.Build();
        var invoked = 0;
        OperationContext? caller = null;
        ValueTask<AtomicProcessExecution<Reply>> Invoke(OperationContext context, string id)
        {
            invoked++;
            caller = context;
            throw new InvalidOperationException("host fault");
        }
        static ValueTask<bool> Admit(OperationContext context, string id) =>
            ValueTask.FromResult(id == "allowed" && context.GetIdentityContextOrDefault() != null);
        const string route = "/orders/{id}";
        Assert.Throws<ArgumentException>(() => app.MapAtomicPost(route, Invoke, Admit, r => r.NotFound(Reply.Missing)));
        Assert.Throws<ArgumentException>(() => app.MapAtomicPost(route, Invoke, Admit,
            r => r.NotFound(Reply.Missing).NotFound(Reply.Missing)));
        Assert.Throws<ArgumentException>(() => app.MapAtomicPost("/orders/{other}", Invoke, Admit,
            r => r.NotFound(Reply.Missing).On(Reply.Done, () => Results.Ok())));
        app.MapAtomicPost(route, Invoke, Admit, r => r.NotFound(Reply.Missing).On(Reply.Done, () => Results.Ok()));
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().Single();
        async Task<int> Send(OperationContext operation, string id)
        {
            await using var services = new ServiceCollection().AddSingleton(operation).BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Method = "POST";
            http.Request.RouteValues["id"] = id;
            await endpoint.RequestDelegate!(http);
            return http.Response.StatusCode;
        }
        Assert.Equal(401, await Send(OperationContext.Create(), "allowed"));
        var identity = new IdentityContext(new PrincipalRef("alice", PrincipalKind.User));
        var request = OperationContext.Create().WithIdentityContext(identity);
        Assert.Equal(403, await Send(request, "denied"));
        Assert.Equal(0, invoked);
        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => Send(request, "allowed"));
        Assert.Equal("host fault", fault.Message);
        Assert.Same(request, caller);
        Assert.Equal(1, invoked);
    }
}
