using Cohesive.Adapters.AspNet;
using Cohesive.Identity;
using Cohesive.Adapters.AspNet.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Tests.Api;

public sealed class FixedRequestIdentityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fixed_and_resolved_identity_registration_are_mutually_exclusive(bool fixedFirst)
    {
        var services = new ServiceCollection();
        var identity = new IdentityContext(new PrincipalRef("local", PrincipalKind.User));
        if (fixedFirst) services.AddFixedRequestIdentity(identity);
        else services.AddRequestIdentityContext();
        var before = services.ToArray();
        Assert.Throws<InvalidOperationException>(() =>
        {
            if (fixedFirst) services.AddRequestIdentityContext();
            else services.AddFixedRequestIdentity(identity);
        });
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void Duplicate_fixed_identity_fails_before_mutating_registration()
    {
        var services = new ServiceCollection();
        var identity = new IdentityContext(new PrincipalRef("local", PrincipalKind.User));
        services.AddFixedRequestIdentity(identity);
        Assert.Throws<InvalidOperationException>(() => services.AddFixedRequestIdentity(identity));
        Assert.Single(services);
    }

    [Fact]
    public async Task Fixed_identity_is_host_scoped_and_preserves_request_context()
    {
        var identity = new IdentityContext(new PrincipalRef("local", PrincipalKind.User));
        var services = new ServiceCollection();
        services.AddFixedRequestIdentity(identity);
        using var provider = services.BuildServiceProvider();
        using var other = new ServiceCollection().BuildServiceProvider();
        Assert.Empty(other.GetServices<IHttpOperationContextEnricher>());
        var context = OperationContext.Create();
        var actual = await provider.GetRequiredService<IHttpOperationContextEnricher>()
            .EnrichAsync(new DefaultHttpContext(), context);
        Assert.Same(identity, actual.GetIdentityContextOrDefault());
        Assert.Equal(context.CancellationToken, actual.CancellationToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Requests_share_only_fixed_metadata_and_preserve_enrichment_order(bool chain, bool registerAccessor)
    {
        var identity = new IdentityContext(new PrincipalRef("local", PrincipalKind.User));
        var services = new ServiceCollection().AddLogging().AddRequestOperationContext(registerAccessor);
        if (chain) services.AddSingleton<IHttpOperationContextEnricher>(new RequestTag());
        services.AddFixedRequestIdentity(identity);
        await using var provider = services.BuildServiceProvider();
        var accessor = provider.GetService<IHttpContextAccessor>();
        Assert.Equal(registerAccessor, accessor is not null);
        var ambient = provider.GetRequiredService<IOperationContextAccessor>();
        var app = new ApplicationBuilder(provider);
        app.UseRequestOperationContext();
        app.UseRequestOperationContext();
        app.Run(async http =>
        {
            var context = http.RequestServices.GetRequiredService<OperationContext>();
            await Task.Yield();
            Assert.Same(context, ambient.Current);
            Assert.Same(http.User, context.Principal);
            Assert.Equal(System.Diagnostics.Activity.Current?.Context, context.TraceContext);
            Assert.Equal(http.RequestAborted, context.CancellationToken);
            Assert.Same(identity, context.GetIdentityContextOrDefault());
            if (chain) Assert.Equal(http.TraceIdentifier, context.Items["tag"]);
        });
        var pipeline = app.Build();
        var pair = await Task.WhenAll(Invoke("one"), Invoke("two"));
        Assert.NotSame(pair[0], pair[1]);
        Assert.NotSame(pair[0].Principal, pair[1].Principal);
        Assert.NotEqual(pair[0].CancellationToken, pair[1].CancellationToken);
        if (!chain) Assert.Same(pair[0].Items, pair[1].Items);

        async Task<OperationContext> Invoke(string id)
        {
            using var activity = new System.Diagnostics.Activity(id).Start();
            using var cancellation = new CancellationTokenSource();
            await using var scope = provider.CreateAsyncScope();
            var http = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                TraceIdentifier = id,
                RequestAborted = cancellation.Token
            };
            if (accessor is not null) accessor.HttpContext = http;
            try
            {
                await pipeline(http);
                Assert.Null(ambient.Current);
                return http.RequestServices.GetRequiredService<OperationContext>();
            }
            finally
            {
                if (accessor is not null) accessor.HttpContext = null;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scope_binding_is_independent_of_nested_operations_and_unrelated_scopes(bool addAccessor)
    {
        var services = new ServiceCollection().AddLogging();
        if (addAccessor) services.AddHttpContextAccessor();
        services.AddRequestOperationContext(registerHttpContextAccessor: false);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        Assert.Equal(addAccessor, provider.GetService<IHttpContextAccessor>() is not null);
        var ambient = provider.GetRequiredService<IOperationContextAccessor>();
        var factory = provider.GetRequiredService<IOperationContextScopeFactory>();
        var app = new ApplicationBuilder(provider);
        app.UseRequestOperationContext();
        app.Run(async http =>
        {
            var request = Assert.IsType<OperationContext>(ambient.Current);
            var nested = OperationContext.Create();
            using (factory.Push(nested))
            {
                await Task.Yield();
                Assert.Same(nested, ambient.Current);
                // The first scoped resolution occurs inside another operation.
                Assert.Same(request, http.RequestServices.GetRequiredService<OperationContext>());
                using var independent = provider.CreateScope();
                Assert.Throws<InvalidOperationException>(() => independent.ServiceProvider.GetRequiredService<OperationContext>());
            }
            Assert.Same(request, ambient.Current);
            throw new InvalidDataException();
        });
        var pipeline = app.Build();
        using var scope = provider.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        Assert.Throws<InvalidOperationException>(() => http.RequestServices.GetRequiredService<OperationContext>());
        await Assert.ThrowsAsync<InvalidDataException>(() => pipeline(http));
        Assert.Null(ambient.Current);
        var reused = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline(reused));
    }

    sealed class RequestTag : IHttpOperationContextEnricher
    {
        public ValueTask<OperationContext> EnrichAsync(HttpContext http, OperationContext context)
        {
            Assert.Null(context.GetIdentityContextOrDefault());
            return ValueTask.FromResult(context.WithItem("tag", http.TraceIdentifier));
        }
    }

    [Fact]
    public void Fixed_identity_requires_explicit_identity() =>
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddFixedRequestIdentity(null!));
}
