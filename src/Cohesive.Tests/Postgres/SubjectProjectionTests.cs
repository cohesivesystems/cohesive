using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.OpenApi;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal enum StockDecision { Committed, Queued, Missing, Conflict }

internal sealed partial class ReserveCommands(OrderCommands queries)
{
    void Declare()
    {
        Process.Atomic<string, StockDecision>("ReserveStock", async (process, key) =>
        {
            if (key == "refused") return StockDecision.Conflict;
            if (key == "missing") return StockDecision.Missing;
            var reserved = await process.Transition(Reserve, "sku");
            if (key == "queued") return StockDecision.Queued;
            var balance = await process.Query(queries.SingleStock, key);
            return StockDecision.Committed;
        }, id: "shop/reserve-stock");
    }
}

public sealed class SubjectProjectionTests
{
    sealed record BalanceView(int Units);
    static readonly InteractionAuthorityScope Scope = new("shop", "local");
    static readonly IdentityServiceInvocationAuthorization Access = new("tenant", new("Tenant"));

    static ServiceSubjectBuilder<StockDecision> Commands() =>
        Service.Define(new("shop/reservations"), new("1"), Source)
            .Subjects<StockDecision>(new("write"), r => r.Ok(StockDecision.Committed).Accepted(StockDecision.Queued)
                .NotFound(StockDecision.Missing).Conflict(StockDecision.Conflict, "Unavailable"), access: Access);

    static Task<SubjectResult<BalanceView>> View(OperationContext context, string id) =>
        Task.FromResult(SubjectResult<BalanceView>.Ok(new(1)));

    [Fact]
    public void GroupFreezesTypedResponsesAndInheritsTransactionAndGrant()
    {
        var process = new ReserveCommands(new()).ReserveStock;
        var api = Commands().Post("reserve", "/stock/{id}", process, project: View)
            .Post("override", "/other/{id}", process, project: View, write: new("other")).Build();
        Assert.Equal("write", Assert.Single(api.Commands[0].Operation.AuthorizationRequirements).Id);
        Assert.Equal("other", Assert.Single(api.Commands[1].Operation.AuthorizationRequirements).Id);
        Assert.Equal(TimeSpan.FromSeconds(5), api.Commands[0].Operation.Execution!.Timeout);
        var operation = api.Commands[0].Responses.Endpoint.Operation;
        Assert.Equal(typeof(BalanceView), operation.ResponseType);
        Assert.Equal(200, operation.PrimaryResult.Http!.StatusCode);
        Assert.Equal(typeof(void), operation.Results.Single(r => r.Http!.StatusCode == 202).BodyType);
        using var doc = JsonDocument.Parse(new OpenApiEmitter().Emit(new ApiDefinition([operation])).Documents[0].Text);
        var responses = doc.RootElement.GetProperty("paths").GetProperty(operation.Http!.Route)
            .GetProperty("post").GetProperty("responses");
        Assert.True(responses.GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.False(responses.GetProperty("202").TryGetProperty("content", out _));
        Assert.Equal(typeof(SubjectConflict), operation.Results.Single(r => r.Http!.StatusCode == 409).BodyType);
        Assert.Equal(typeof(void), operation.Results.Single(r => r.Http!.StatusCode == 404).BodyType);
        Assert.Throws<PreparationArgumentException>(() => Commands().Post("reserve", "/stock/{id}", process).Build());
        Assert.Throws<PreparationArgumentException>(() => Service.Define(new("shop"), new("1"), Source)
            .Subjects<StockDecision>(new("write"), r => r.NoContent(StockDecision.Committed).NoContent(StockDecision.Queued)
                .NotFound(StockDecision.Missing).Conflict(StockDecision.Conflict))
            .Post("reserve", "/stock/{id}", process, project: View).Build());
    }

    [Fact]
    public void ViewMapsToTheSameReadStatusesWithoutTriggeringACommand()
    {
        Assert.Equal(200, Status(SubjectResult<BalanceView>.Ok(new(3))));
        Assert.Equal(404, Status(SubjectResult<BalanceView>.NotFound()));
        Assert.Equal(409, Status(SubjectResult<BalanceView>.Conflict()));
        static int? Status(SubjectResult<BalanceView> view) =>
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(view.ToHttpResult()).StatusCode;
    }

    [Fact]
    public async Task SharingReceiptEnabledMappingsRequiresExplicitConsent()
    {
        await using var db = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.TransitionReceipts(new("public", "receipts", "local"));
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", "stock")
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
        }).Bind(db, authority: "shop");
        var model = new ReserveCommands(new()).ReserveStock;
        var group = Commands().Post("reserve", "/stock/{id}", model, project: View).Build();
        IServicePersistence For(AtomicReceiptPolicy policy) =>
            storage.ForServices(atomicReceipts: policy, authorizeQuery: (_, _, _, _) => ValueTask.FromResult(true));
        Assert.Throws<NotSupportedException>(() => group.BindAtomic(For(AtomicReceiptPolicy.Reject), Scope));
        Assert.Throws<ArgumentOutOfRangeException>(() => For((AtomicReceiptPolicy)123));
        group.BindAtomic(For(AtomicReceiptPolicy.StateOnly), Scope);
    }

    sealed class Api : ApiBindingModel
    {
        public Api(ServiceSubjectGroup<StockDecision> commands) =>
            Bindings.BindAtomic(Scope, commands);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task PreparedStorageProjectsOnlyCommittedOutcomes() => VerifyProjection(prepared: true);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task RegisteredServiceProjectsOnlyCommittedOutcomes() => VerifyProjection(prepared: false);

    static async Task VerifyProjection(bool prepared)
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "project_" + Guid.NewGuid().ToString("N");
        var storage = PostgresAtomicProcessTests.Storage(db, table, "unused");
        var queries = new OrderCommands();
        var process = new ReserveCommands(queries).ReserveStock;
        var reads = 0;
        async Task<int> Units()
        {
            await using var command = db.CreateCommand($"SELECT units FROM {table} WHERE id='sku'");
            return (int)(await command.ExecuteScalarAsync())!;
        }
        async Task<SubjectResult<BalanceView>> Read(OperationContext context, string key)
        {
            Assert.Equal("alice", context.GetIdentityContextOrDefault()?.Actor.Id);
            Assert.Equal("sku", key);
            var units = await Units();
            return ++reads switch
            {
                1 => SubjectResult<BalanceView>.Ok(new(units)),
                2 => SubjectResult<BalanceView>.NotFound(),
                _ => SubjectResult<BalanceView>.Conflict()
            };
        }
        var group = Commands().Post("reserve", "/stock/{id}", process, project: Read)
            .Post("denied", "/denied/{id}", process, project: Read, write: new("admin")).Build();
        Assert.Throws<ArgumentException>(() => group.BindAtomic(storage.ForServices(), Scope));
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef("local", "tenant", PartitionKey: "local");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddRequestOperationContext();
        builder.Services.AddFixedRequestIdentity(new IdentityContext(actor,
            EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, tenant, ["write"], "test")]));
        var persistence = storage.ForServices(
            authorizeQuery: (_, op, reference, input) => ValueTask.FromResult(op.Id == "reserve"
                && reference == queries.SingleStock.Reference && input.Value?.GetRequiredString() != "private"));
        if (prepared)
            builder.Services.AddCohesiveAuthorization()
                .AddPolicy("write", policy => policy.RequireAssertion(_ => true))
                .AddPolicy("admin", policy => policy.RequireAssertion(_ => true));
        else
            builder.Services.AddCohesiveServices(new Api(group), (_, _) => new(persistence));
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        app.UseAuthorization();
        if (prepared)
            app.MapServices(group, persistence, Scope);
        else
            await app.MapServicesAsync<Api>();
        app.Urls.Add("http://127.0.0.1:0");
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('sku','local',4,0),('other','local',5,0);
                """);
            await setup.ExecuteNonQueryAsync();
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new(app.Urls.Single()) };
            async Task Expect(string path, HttpStatusCode status)
            {
                using var reply = await http.PostAsync(path, null);
                Assert.Equal(status, reply.StatusCode);
                if (status == HttpStatusCode.Accepted)
                {
                    Assert.Empty(await reply.Content.ReadAsByteArrayAsync());
                    Assert.Null(reply.Content.Headers.ContentType);
                }
                if (status == HttpStatusCode.Conflict)
                    Assert.Equal(new SubjectConflict("Unavailable"), await reply.Content.ReadFromJsonAsync<SubjectConflict>());
                if (status == HttpStatusCode.OK)
                    Assert.Equal(new BalanceView(2), await reply.Content.ReadFromJsonAsync<BalanceView>());
            }
            await Expect("/denied/sku", HttpStatusCode.Forbidden);
            await Expect("/stock/private", HttpStatusCode.Forbidden);
            await Expect("/stock/missing", HttpStatusCode.NotFound);
            foreach (var key in new[] { "refused", "absent", "local" })
                await Expect("/stock/" + key, HttpStatusCode.Conflict);
            Assert.Equal(0, reads);
            Assert.Equal(4, await Units());
            await Expect("/stock/queued", HttpStatusCode.Accepted);
            Assert.Equal(0, reads);
            Assert.Equal(3, await Units());
            await Expect("/stock/sku", HttpStatusCode.OK);
            await Expect("/stock/sku", HttpStatusCode.NotFound);
            await Expect("/stock/sku", HttpStatusCode.Conflict);
            Assert.Equal(0, await Units());
            await Expect("/stock/sku", HttpStatusCode.Conflict);
            Assert.Equal(3, reads);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
