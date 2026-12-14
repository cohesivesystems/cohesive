using System.Net;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Processes.Authoring;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class ServiceSubjectRegistrationTests
{
    static readonly InteractionAuthorityScope Scope = new("shop", "local");
    static readonly IdentityServiceInvocationAuthorization Access = new("tenant", new("Tenant"));

    static ServiceSubjectApi<Admission> Command(string name, ProcessModel<string, Admission> model, string grant) =>
        Service.Define(new($"shop/{name}"), new("1"), model.Provenance)
            .Operation(name).Require(new(grant)).RunEphemerally(model, TimeSpan.FromSeconds(5))
            .PostSubject($"/orders/{{key}}/{name}", r => r.Accepted(Admission.Accepted)
                .Conflict(Admission.Conflict).NotFound(Admission.Missing), subject: "key");

    sealed class OrderApi : ApiBindingModel
    {
        public OrderApi(params ServiceSubjectApi<Admission>[] commands) =>
            Bindings.BindAtomic(Scope, Access, commands);
    }

    static IdentityContext Identity(string grant)
    {
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef("local", "tenant", PartitionKey: "local");
        return new(actor, EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, tenant, [grant], "tests")]);
    }

    [Fact]
    public void BatchIsFrozenAndIncludesTheGeneratedStorageRequirements()
    {
        var admit = Command("confirm", new AdmitOrder(), "write");
        var create = Command("create", new CreateOrder(), "write");
        var commands = new[] { admit, create };
        var api = new OrderApi(commands);
        commands[1] = admit;
        Assert.Equal(2, api.Plan.Definition.Endpoints.Count);
        Assert.Equal(2, api.Plan.RepositoryRequirements.Count);
        Assert.Contains(api.Plan.Implementations, item => item.Execution == create.Operation.Process);
        Assert.Contains(api.Plan.Implementations, item => item.Execution == admit.Operation.Process);
    }

    [Fact]
    public void InvalidCommandDoesNotPartiallyRegisterItsSiblings()
    {
        var builder = new ServiceApiBindingsBuilder();
        var valid = Command("confirm", new AdmitOrder(), "write");
        var invalid = Command("inspect", new InspectOrder(), "read");
        Assert.Throws<ArgumentException>(() => builder.BindAtomic<Admission>(Scope, Access));
        Assert.Throws<ServiceBindingValidationException>(() => builder.BindAtomic(Scope, Access, valid, invalid));
        builder.BindAtomic(Scope, Access, valid);
        Assert.Throws<ServiceBindingValidationException>(() => builder.BindAtomic(Scope, Access, valid));
        Assert.Single(builder.Plan.Definition.Endpoints);
    }

    [Fact]
    public async Task NonTransactionalStorageIsRejectedBeforePublishingRoutes()
    {
        var builder = WebApplication.CreateSlimBuilder();
        var api = new OrderApi(Command("confirm", new AdmitOrder(), "write"));
        builder.Services.AddCohesiveServices(api, (_, _) => new(new ServicePersistenceBuilder().Build()));
        await using var app = builder.Build();
        var error = await Assert.ThrowsAsync<ServiceBindingValidationException>(() => app.MapServicesAsync<OrderApi>());
        Assert.Equal("services.binding.atomicityUnsupported", Assert.Single(error.Validation.Diagnostics).Code);
        Assert.Empty(((IEndpointRouteBuilder)app).DataSources);
    }

    [Theory]
    [InlineData(true, false, HttpStatusCode.Forbidden)]
    [InlineData(false, false, HttpStatusCode.Forbidden)]
    [InlineData(true, true, HttpStatusCode.Unauthorized)]
    public async Task DenialPrecedesDatabaseAccessAndPreservesHostChallenges(
        bool identityFirst, bool challenge, HttpStatusCode expected)
    {
        using var db = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unreachable;Timeout=1");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddRequestOperationContext();
        if (challenge)
            builder.Services.AddAuthentication("host").AddCookie("host", options =>
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                });
        if (identityFirst)
            builder.Services.AddFixedRequestIdentity(Identity("read"));
        var api = new OrderApi(Command("confirm", new AdmitOrder(), "write"), Command("create", new CreateOrder(), "write"));
        builder.Services.AddCohesiveServices(api, (_, _) => new(PostgresAtomicProcessTests.Storage(db, "stock", "orders").ForServices()));
        if (!identityFirst)
            builder.Services.AddFixedRequestIdentity(Identity("read"));
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        app.UseAuthorization();
        await app.MapServicesAsync<OrderApi>();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        foreach (var name in new[] { "confirm", "create" })
        {
            using var denied = await http.PostAsync($"/orders/any/{name}", null);
            Assert.Equal(expected, denied.StatusCode);
            Assert.Empty(await denied.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public void FixedIdentityKeepsAnExplicitHostResultHandler()
    {
        var services = new ServiceCollection();
        var handler = new AuthorizationMiddlewareResultHandler();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler>(handler);
        services.AddFixedRequestIdentity(Identity("read"));
        services.AddCohesiveServices(new OrderApi(Command("confirm", new AdmitOrder(), "write")),
            (_, _) => throw new InvalidOperationException("Registration must not prepare storage."));
        using var provider = services.BuildServiceProvider();
        Assert.Same(handler, provider.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CommandsSelectTheirOwnGrantsAndBindStorageOnce()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = PostgresAtomicProcessTests.Storage(db, "unused_stock", orders);
        var confirm = Command("confirm", new AdmitOrder(), "confirm");
        var create = Command("create", new CreateOrder(), "create");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddRequestOperationContext();
        builder.Services.AddFixedRequestIdentity(Identity("confirm"));
        var preparations = 0;
        builder.Services.AddCohesiveServices(new OrderApi(confirm, create), (_, _) =>
        {
            preparations++;
            return new(storage.ForServices());
        });
        Assert.Equal(0, preparations);
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        app.UseAuthorization();
        await app.MapServicesAsync<OrderApi>();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).ToArray();
        Assert.Equal(2, routes.Length);
        Assert.Contains(routes, route => ReferenceEquals(route.Metadata.GetMetadata<ServiceOperation>(), confirm.Operation));
        Assert.Contains(routes, route => ReferenceEquals(route.Metadata.GetMetadata<ServiceOperation>(), create.Operation));
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('ready','local',false,0);
                """);
            await setup.ExecuteNonQueryAsync();
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new(app.Urls.Single()) };
            foreach (var (route, status) in new[] { ("ready/create", HttpStatusCode.Forbidden),
                ("missing/confirm", HttpStatusCode.NotFound), ("ready/confirm", HttpStatusCode.Accepted),
                ("ready/confirm", HttpStatusCode.Conflict) })
            {
                using var response = await http.PostAsync("/orders/" + route, null);
                Assert.Equal(status, response.StatusCode);
                Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            }
            Assert.Equal(1, preparations);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
