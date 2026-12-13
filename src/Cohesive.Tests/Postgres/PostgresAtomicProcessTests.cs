using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Storage;
using Cohesive.Adapters.AspNet.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Transitions.Authoring;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

[GenerateProcessDefinition(nameof(Run))]
public static partial class AtomicOrder
{
    public sealed record Stock(string Id, string Tenant, int Units);
    public sealed record Order(string Id, string Tenant, bool Reserved);
    public static readonly ExecutionProvenance Source = new(new("tests"), new("atomic/orders"), DocumentOrigin.Generated);
    static readonly DomainModelBuilder Domain = new();
    public static readonly DomainEntity<Stock> Stocks = Domain.Entity<Stock>("shop/stock");
    public static readonly DomainEntity<Order> Orders = Domain.Entity<Order>("shop/order");
    public static readonly Transition<Stock, Unit, bool> Reserve = Stocks.Transition<bool>(new("shop/reserve"), new("1"),
        t => t.Requires(s => s.Units > 0, _ => false).Set(new("reserve-one"), s => s.Units, (s, _) => s.Units - 1).Return(true));
    public static readonly Transition<Order, Unit, bool> Confirm = Orders.Transition<bool>(new("shop/confirm"), new("1"),
        t => t.Requires(o => !o.Reserved, _ => false).Set(o => o.Reserved, true).Return(true));
    public static readonly HostedQuery<string, int> Balance = HostedQuery<string, int>.Create(new("shop/balance"),
        new("1"), new("balance", "1"), "v1", Source, evaluationSemantics: HostedQueryEvaluationSemantics.Observation);

    static async ProcessTask<int> Run(ProcessContext process, string orderId)
    {
        var reserved = await process.Transition(Reserve, "sku");
        var confirmed = await process.Transition(Confirm, orderId);
        var units = await process.Query(Balance, "sku");
        return units;
    }
}

internal enum Admission { Accepted, Missing, Conflict }

[Process("shop/admit", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class AdmitOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var found = await process.PointRead(Orders, input);
        if (found.Entity == null)
            return Admission.Missing;
        if (found.Entity.Reserved == true)
            return Admission.Conflict;
        var confirmed = await process.Transition(Confirm, input);
        return Admission.Accepted;
    }
}

[Process("shop/inspect", "1")]
internal sealed partial class InspectOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var found = await process.PointRead(Orders, input);
        if (found.Entity == null)
            return Admission.Missing;
        return Admission.Accepted;
    }
}

public sealed class PostgresAtomicProcessTests
{
    static readonly ProcessAuthoringMetadata Metadata = new(new("shop/process"), new("1"),
        ProcessRecoveryPolicy.ContinueAttempt, Source);
    static readonly InteractionAuthorityScope Scope = new("shop", "local");
    static readonly ProcessContinuationIdentity Attempt = new(new("instance"), new("attempt"));

    static ValueTask<bool> Allow(OperationContext _, EntitySnapshot snapshot) => ValueTask.FromResult(true);

    static ProcessDependency[] Participants(Func<Stock?, int>? project = null) =>
    [
        ProcessDependency.Transition(Reserve), ProcessDependency.Transition(Confirm),
        ProcessDependency.PointRead(new EntityPointRead<Stock, string, int>(Balance, Stocks,
            id => id, project ?? (s => s!.Units)))
    ];

    static PostgresPersistenceRegistration Storage(NpgsqlDataSource database, string stock, string orders) =>
        PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(Orders, PostgresEntityRepositoryMapping.For(Orders).Table("public", orders)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
        }).Bind(database, authority: "shop");

    [Fact]
    public void AtomicitySurvivesLoweringAndCannotBeSilentlyDropped()
    {
        var ordinary = Define(Metadata);
        var atomic = Define(Metadata.RequireAtomicity(ProcessIsolation.Serializable));
        Assert.DoesNotContain("atomicIsolation", ExecutionDefinitionJsonSerializer.Serialize(ordinary.Document));
        Assert.NotEqual(ordinary.Reference, atomic.Reference);
        Assert.NotEqual(atomic.Reference, Define(Metadata.RequireAtomicity()).Reference);
        var validation = ProcessDefinitionDocuments.TryDeserialize(ExecutionDefinitionJsonSerializer.Serialize(atomic.Document),
            out _, out var restored);
        Assert.True(validation.IsValid, string.Join("; ", validation.Diagnostics));
        Assert.Equal(atomic.Definition, restored);
        Assert.Equal(ProcessIsolation.Serializable, restored!.AtomicIsolation);
        Assert.Throws<InvalidOperationException>(() => Metadata.RequireAtomicity().RequireAtomicity(ProcessIsolation.Snapshot));
        Assert.Throws<ArgumentOutOfRangeException>(() => Metadata.RequireAtomicity((ProcessIsolation)0));

        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var storage = Storage(db, "stock", "orders");
        Assert.Throws<ArgumentException>(() => storage.BindAtomic(ordinary, Scope, Participants(), Allow));
        Assert.Throws<PostgresAtomicProcessException>(() => storage.BindAtomic(atomic, Scope, Participants()[..2], Allow));
        var binding = storage.BindAtomic(atomic, Scope, Participants(), Allow);
        Assert.Equal(ProcessAtomicScopeDemand.WholeDefinition, binding.Plan.Options.AtomicScope);
        Assert.Contains(EphemeralProcessExecutor.Validate(binding.Plan).Diagnostics,
            d => d.Code == "processes.ephemeral.atomicScopeUnsupported");
        Assert.DoesNotContain(binding.Plan.EffectSummary.Effects, e => e.Kind == ProcessEffectKind.ExternalInteraction);
    }

    [Fact]
    public void AtomicRootRejectsDurableCuts()
    {
        var wait = ExecutionKernel.GeneratedCheckpointProcess.Define(Metadata.RequireAtomicity());
        var compiled = wait.Compile(new());
        Assert.Contains(compiled.Validation.Diagnostics,
            d => d.Code == ProcessCompilationDiagnosticCodes.AtomicScopeCrossesDurableBoundary);
    }

    [Fact]
    public void BodylessMutationIsAnInspectableDeterministicProcess()
    {
        var derived = ServiceMutation.ForSubject(Confirm, Metadata.RequireAtomicity(ProcessIsolation.Snapshot));
        Assert.True(derived.IsValid, string.Join("; ", derived.Validation.Diagnostics));
        Assert.Equal(ProcessIsolation.Snapshot, derived.Definition.AtomicIsolation);
        Assert.Equal(Confirm.Reference, Assert.Single(derived.Definition.GetDefinitionDependencies()));
        Assert.Equal(derived.Reference, ServiceMutation.ForSubject(Confirm,
            Metadata.RequireAtomicity(ProcessIsolation.Snapshot)).Reference);
        Assert.NotEqual(derived.Reference, ServiceMutation.ForSubject(Confirm, Metadata).Reference);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task TwoEntitiesAndReadShareOneTransactionAndOnlyTerminalSuccessCommits()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var process = Define(Metadata.RequireAtomicity(ProcessIsolation.Serializable));
        var binding = storage.BindAtomic(process, Scope, Participants(), Allow);

        async Task<EphemeralProcessResult> Run(string order, IAtomicProcessBinding target,
            string tenant = "local", CancellationToken token = default) =>
            await EphemeralProcessExecutor.BindAtomic(target).ExecuteAtomicAsync(OperationContext.Create().WithCancellationToken(token),
                Attempt, PortableValue.Concrete(process.Definition.Input, ObservationValue.FromString(order)),
                new(new("shop", tenant), new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), Source),
                TimeSpan.FromSeconds(5));

        async Task<string> State()
        {
            await using var query = db.CreateCommand($"""
                SELECT s.units || '/' || s.observation_version || '/' || o.reserved || '/' || o.observation_version
                FROM {stock} s JOIN {orders} o USING (tenant) WHERE s.tenant = 'local' AND o.id = 'ready'
                """);
            return (string)(await query.ExecuteScalarAsync())!;
        }

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL,
                    CHECK (observation_version = 0 OR current_setting('transaction_isolation') = 'serializable'), PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL,
                    CHECK (id <> 'subject' OR observation_version = 0 OR current_setting('transaction_isolation') = 'repeatable read'),
                    PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',5,0);
                INSERT INTO {orders} VALUES ('pending','local',false,0), ('ready','local',false,0), ('done','local',true,1);
                """);
            await setup.ExecuteNonQueryAsync();
            var before = await State();
            Assert.Equal("5/0/false/0", before);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run("ready", binding, "foreign"));
            foreach (var order in new[] { "missing", "done" })
            {
                var failed = await Run(order, binding);
                Assert.Equal(ProcessActivationDisposition.Failed, failed.Decision.Disposition);
                Assert.Equal(2, failed.Evidence.CompletedOperations.Count);
                Assert.Equal(before, await State());
            }

            // A second connection still observes the old committed rows after both provisional writes.
            var snapshots = new List<string>();
            var inspected = storage.BindAtomic(process, Scope, Participants(), async (_, _) =>
            {
                snapshots.Add(await State());
                return snapshots.Count < 3;
            });
            var blockedRead = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("ready", inspected));
            Assert.IsType<UnauthorizedAccessException>(blockedRead.InnerException);
            Assert.Equal([before, before, before], snapshots);
            Assert.Equal(before, await State());

            var broken = storage.BindAtomic(process, Scope, Participants(_ => throw new IOException("failed read")), Allow);
            await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("ready", broken));
            Assert.Equal(before, await State());
            using var stop = new CancellationTokenSource();
            var interrupted = storage.BindAtomic(process, Scope, Participants(s => { stop.Cancel(); return s!.Units; }), Allow);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run("ready", interrupted, token: stop.Token));
            Assert.Equal(before, await State());

            var service = Service.Define(new("shop"), new("1"), Source).Require(new("orders.confirm"))
                .Operation("confirm").Run(process).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
            var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
            var runtime = storage.BindAtomicService(service, process, Scope, Participants(), policy);
            var input = ObservationValue.FromString("ready");
            var denied = await runtime.ExecuteProcessAsync(OperationContext.Create(), "confirm", Attempt, input);
            Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
            Assert.Equal(before, await State());
            var actor = new PrincipalRef("alice", PrincipalKind.User);
            var tenant = new ScopeRef("local", "tenant");
            var context = OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
                EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
                Grants: [new(actor, tenant, ["orders.confirm"], "tests")]));
            var restricted = storage.BindAtomic(process, Scope, Participants(), (_, row) =>
                ValueTask.FromResult(!row.Entity.Observation.Fields.ContainsKey(nameof(Order.Reserved))));
            var limited = new ServiceRuntime(service, [new ServiceEphemeralProcessBinding("confirm", restricted)], policy);
            var forbidden = await limited.ExecuteProcessAsync(context, "confirm", Attempt, input);
            Assert.Equal(ApiResultKind.Forbidden, forbidden.Kind);
            Assert.Equal(before, await State());
            var success = await runtime.ExecuteProcessAsync(context, "confirm", Attempt, input);
            Assert.Equal(ApiResultKind.Success, success.Kind);
            Assert.Equal(4, success.Outcome!.Decision.State.Terminal.RequireOutput<int>());
            Assert.Equal("4/1/true/1", await State());

            await AssertAdmissionRoute(storage, context, policy);
            await AssertSubjectRoute(db, storage, orders, context, policy);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {orders}, {stock}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    static Dictionary<Admission, ApiResultKind> Responses() => new()
    {
        [Admission.Accepted] = ApiResultKind.Accepted,
        [Admission.Missing] = ApiResultKind.NotFound,
        [Admission.Conflict] = ApiResultKind.Conflict
    };

    [Fact]
    public void GeneratedSubjectResponsesAreCompleteAndFrozenAtRegistration()
    {
        var process = new AdmitOrder();
        Assert.Equal(ProcessIsolation.ReadCommitted, process.Definition.Definition.AtomicIsolation);
        var declaration = Service.Define(new("orders"), new("1"), process.Provenance)
            .Operation("admit").Run(process.Definition).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        var route = new HttpBinding("POST", "/orders/{id}/admit",
            [new("id", HttpParameterSource.Route, typeof(string))], body: null);
        var outcomes = Responses();
        SubjectProcessResponses<Admission> Project() =>
            ServiceApiProjection.ProjectSubjectResponses(declaration, "admit", process.Definition, route, outcomes);

        var projection = Project();
        outcomes[Admission.Conflict] = ApiResultKind.NoContent;
        Assert.Throws<ArgumentException>(Project);
        outcomes.Remove(Admission.Conflict);
        Assert.Throws<ArgumentException>(Project);
        outcomes[(Admission)99] = ApiResultKind.Conflict;
        Assert.Throws<ArgumentException>(Project);
        Assert.Throws<InvalidOperationException>(() => projection.Status((Admission)99));
        foreach (var (value, kind) in Responses())
        {
            var result = Assert.Single(projection.Endpoint.Operation.Results, r => r.Kind == kind);
            Assert.Equal(result.Http!.StatusCode, projection.Status(value));
        }
    }

    static ServiceProcessEndpointBuilder<string, Admission> Operation(ProcessModel<string, Admission> model) =>
        Service.Define(new("orders"), new("1"), model.Provenance).Require(new("orders.confirm"))
            .Operation("admit").RunEphemerally(model, TimeSpan.FromSeconds(5));

    static ServiceSubjectApi<Admission> AdmissionApi(ProcessModel<string, Admission> model) =>
        Operation(model).PostSubject("/orders/{orderId}/admit", r => r
            .Accepted(Admission.Accepted)
            .NotFound(Admission.Missing)
            .Conflict(Admission.Conflict), subject: "orderId");

    [Fact]
    public void SubjectDeclarationRejectsIncompleteOrDuplicateMappingsAndMissingAtomicity()
    {
        var model = new AdmitOrder();
        var operation = Operation(model);
        Assert.Throws<ArgumentException>(() => operation.PostSubject("/{id}", r => r.Accepted(Admission.Accepted)));
        var duplicate = Assert.Throws<ArgumentException>(() => operation.PostSubject("/{id}",
            r => r.Conflict(Admission.Missing).NotFound(Admission.Missing)));
        Assert.Contains("Missing", duplicate.Message);
        var api = AdmissionApi(model);
        var document = Service.Define(new("orders"), new("1"), model.Provenance).Require(new("orders.confirm"))
            .Operation("admit").Run(model.Definition).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        Assert.Equal(document.Reference, api.Declaration.Reference);
        Assert.Equal("orderId", Assert.Single(api.Responses.Endpoint.Operation.Http!.Parameters).Name);
        var failure = Assert.Throws<ServiceBindingValidationException>(() =>
            api.BindAtomic(new ServicePersistenceBuilder().Build(), Scope, new IdentityServiceInvocationAuthorization("tenant", new("Tenant"))));
        Assert.Equal("services.binding.atomicityUnsupported", Assert.Single(failure.Validation.Diagnostics).Code);
    }

    [Theory]
    [InlineData("foreign", "foreign", "orders.confirm")]
    [InlineData("foreign", "local", "orders.confirm")]
    [InlineData("local", "foreign", "orders.confirm")]
    [InlineData("local", "local", "orders.read")]
    [InlineData("local", "local", null)]
    public async Task DeniesUnauthorizedSubjectBeforeOpeningTransaction(string tenantId, string partition, string? capability)
    {
        // No database is listening. A late check would attempt to connect and fail the test.
        using var db = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unreachable;Timeout=1");
        var storage = Storage(db, "stock", "orders").ForServices();
        var api = AdmissionApi(new AdmitOrder());
        var runtime = api.BindAtomic(storage, Scope, new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef(tenantId, "tenant", PartitionKey: partition);
        var context = OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
            EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: capability is null ? [] : [new(actor, tenant, [capability], "tests")]));

        var result = await runtime.ExecuteProcessAsync(context, api.OperationId, Attempt, ObservationValue.FromString("pending"));

        Assert.Equal(ApiResultKind.Forbidden, result.Kind);
        Assert.Null(result.Outcome);
    }

    [Fact]
    public void AtomicModelCannotBypassExistingReceiptStorage()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var receipts = new PostgresTransitionReceiptStorage(new("public", "receipts", "local"), db, []);
        var persistence = Storage(db, "stock", "orders").ForServices(receipts);
        var api = AdmissionApi(new AdmitOrder());
        var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
        Assert.Throws<NotSupportedException>(() => api.BindAtomic(persistence, Scope, policy));
    }

    [Fact]
    public async Task UnscopedModelRequiresItsOwnRuntimeAndDecodesNamedTerminalEnum()
    {
        var repository = new InMemoryEntityOutboxRepository(Orders.Definition, EntityPartitionKeyPolicy.Fixed("local", "Tenant"), []);
        var storage = new ServicePersistenceBuilder().Repository(repository).Build();
        var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
        var model = new InspectOrder();
        var api = AdmissionApi(model);
        Assert.Throws<ServiceBindingValidationException>(() => api.BindAtomic(storage, Scope, policy));
        var runtime = Service.Bind(api.Declaration, model.Definition, new ServiceDependencies().Process(model), repository)
            .Build("shop", policy).Runtime;
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef("local", "tenant");
        var context = OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
            EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, tenant, ["orders.confirm"], "tests")]));
        var input = ObservationValue.FromString("unknown");
        var result = await runtime.ExecuteProcessAsync(context, api.OperationId, Attempt, input);
        Assert.Equal(ApiResultKind.Success, result.Kind);
        Assert.Equal(Admission.Missing, result.Outcome!.Decision.State.Terminal.RequireOutput<Admission>());
        await using var app = WebApplication.CreateSlimBuilder().Build();
        Assert.Throws<ArgumentException>(() => app.MapServiceSubjectProcess(AdmissionApi(new AdmitOrder()), runtime));
        app.MapServiceSubjectProcess(api, runtime, (_, requirement) => requirement.Id);
    }

    static async Task AssertAdmissionRoute(PostgresPersistenceRegistration storage,
        OperationContext context, IServiceInvocationAuthorization policy)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(context);
        await using var app = builder.Build();
        var process = new AdmitOrder();
        var persistence = storage.ForServices();
        var malformed = Operation(process).PostSubject("/orders/{other}/admit", r => r
            .Accepted(Admission.Accepted).Conflict(Admission.Conflict).NotFound(Admission.Missing));
        Assert.Throws<ArgumentException>(() => app.MapServiceSubjectProcess(malformed, persistence, Scope, policy));
        var admission = AdmissionApi(process);
        var denied = await admission.BindAtomic(persistence, Scope, policy).ExecuteProcessAsync(
            OperationContext.Create(), admission.OperationId, Attempt, ObservationValue.FromString("pending"));
        Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
        app.MapServiceSubjectProcess(admission, persistence, Scope, policy, (_, requirement) => requirement.Id);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().Single();
        foreach (var (id, status) in new[] { ("missing", 404), ("pending", 202), ("pending", 409) })
        {
            var http = new DefaultHttpContext { RequestServices = app.Services, TraceIdentifier = $"admit/{status}" };
            http.Request.Method = "POST";
            http.Request.RouteValues["orderId"] = id;
            http.Response.Body = new MemoryStream();
            await endpoint.RequestDelegate!(http);
            Assert.Equal(status, http.Response.StatusCode);
            Assert.Equal(0, http.Response.Body.Length);
        }
    }

    static async Task AssertSubjectRoute(NpgsqlDataSource db, PostgresPersistenceRegistration storage, string orders,
        OperationContext context, IServiceInvocationAuthorization policy)
    {
        var command = ServiceMutation.ForSubject(Confirm, Metadata.RequireAtomicity(ProcessIsolation.Snapshot));
        var declaration = Service.Define(new("orders"), new("1"), Source).Require(new("orders.confirm"))
            .Operation("confirm").Run(command).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        var api = storage.BindAtomicService(declaration, command, Scope,
            [ProcessDependency.Transition(Confirm)], policy);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(context);
        await using var app = builder.Build();
        Assert.Throws<ArgumentException>(() =>
            app.MapServiceSubjectProcess(api, "confirm", command, "/orders/{other}/confirm"));
        app.MapServiceSubjectProcess(api, "confirm", command, "/orders/{id}/confirm", (_, requirement) => requirement.Id);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Single();
        await using var insert = db.CreateCommand($"INSERT INTO {orders} VALUES ('subject','local',false,0)");
        await insert.ExecuteNonQueryAsync();
        var http = new DefaultHttpContext { RequestServices = app.Services, TraceIdentifier = "confirm/1" };
        http.Request.Method = "POST";
        http.Request.RouteValues["id"] = "subject";
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        Assert.Equal(200, http.Response.StatusCode);
        await using var verify = db.CreateCommand($"SELECT reserved FROM {orders} WHERE id='subject'");
        Assert.True((bool)(await verify.ExecuteScalarAsync())!);
    }
}
