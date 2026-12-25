using System.Net;
using System.Net.Http.Json;
using Cohesive.Transitions.Authoring;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Processes.Execution;
using Cohesive.Adapters.Postgres;
using Cohesive.Application;
using Cohesive.Storage;
using Cohesive.Api;
using Cohesive.Model;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed partial class ServiceSubjectRegistrationTests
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

    static IdentityContext Identity(string grant, string logical = "local", string physical = "local")
    {
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef(logical, "tenant", PartitionKey: physical);
        return new(actor, EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, tenant, [grant], "tests")]);
    }

    static ServiceSubjectBuilder<Admission> Group(ServiceBuilder? service = null) =>
        (service ?? Service.Define(new("shop/orders"), new("1"), AtomicOrder.Source))
            .Subjects<Admission>(new("write"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NotFound(Admission.Missing).Conflict(Admission.Conflict))
            .Post("confirm", "/orders/{id}/confirm", new AdmitOrder())
            .Post("create", "/orders/{id}/create", new CreateOrder());

    static ServiceSubjectBuilder<Admission> Defaults() =>
        Service.Define(new("shop/orders"), new("1"), AtomicOrder.Source)
            .Subjects<Admission>(new("write"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NotFound(Admission.Missing).Conflict(Admission.Conflict),
                read: new("read"), access: Access, inputs: InputValidator.Create(o => o.UseDataAnnotations()))
            .Post("confirm", "/orders/{id}/confirm", new AdmitOrder())
            .Post("create", "/orders/{id}/create", new CreateOrder());

    [Fact]
    public void DefaultsLowerToTheSameDocumentAndPreserveIndependentOverrides()
    {
        var explicitGroup = Group()
            .Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved)
            .GetMany("reserved", "/reserved", AtomicOrder.Orders, new("read"), Access,
                where: o => o.Reserved, select: o => new OrderRow(o.Id)).Build();
        var prefix = Defaults();
        var inherited = prefix.Get("status", "/orders/{id}", AtomicOrder.Orders, o => o.Reserved)
            .GetMany("reserved", "/reserved", AtomicOrder.Orders,
                where: o => o.Reserved, select: o => new OrderRow(o.Id)).Build();
        Assert.Equal(explicitGroup.Declaration.Reference, inherited.Declaration.Reference);
        var strict = prefix.Post("audit", "/orders/{id}/audit", new AdmitOrder(), write: new("audit.write"))
            .Get("status", "/orders/{id}", AtomicOrder.Orders, new("audit.read"), o => o.Reserved)
            .GetMany("reserved", "/reserved", AtomicOrder.Orders,
                where: o => o.Reserved, select: o => new OrderRow(o.Id), read: new("audit.list")).Build();
        Assert.Equal("audit.write", Assert.Single(strict.Commands.Last().Operation.AuthorizationRequirements).Id);
        Assert.Equal("write", Assert.Single(strict.Commands.First().Operation.AuthorizationRequirements).Id);
        Assert.Equal("audit.read", Assert.Single(strict.Reads.Single().Operation.AuthorizationRequirements).Id);
        Assert.Equal("audit.list", Assert.Single(strict.Collections.Single().Operation.AuthorizationRequirements).Id);
        Assert.Equal("read", Assert.Single(inherited.Reads.Single().Operation.AuthorizationRequirements).Id);
        Assert.Same(Access, inherited.ResolveAuthorization());
        Assert.Throws<InvalidOperationException>(() => explicitGroup.ResolveAuthorization());
        Assert.Throws<InvalidOperationException>(() => Group().Get("status", "/orders/{id}", AtomicOrder.Orders, o => o.Reserved));
        Assert.Throws<ArgumentException>(() => new ShopApi(inherited, new IdentityServiceInvocationAuthorization("wrong", new("Tenant"))));
        Assert.Throws<ArgumentException>(() => inherited.ResolveAuthorization(new DenyRead("local", "local")));
        Assert.Throws<ArgumentException>(() => prefix.GetMany("x", "/x", AtomicOrder.Orders, new("read"),
            new("tenant", new("Id")), where: o => o.Reserved, select: o => new OrderRow(o.Id)));
    }

    public sealed record CheckedBody([property: System.ComponentModel.DataAnnotations.Required] string Name, int Count);
    public sealed record UnsupportedBody([property: System.ComponentModel.DataAnnotations.Range(1, 10)] int Count);

    [Fact]
    public void InvalidBodiesCannotCreateAProcessInput()
    {
        var calls = 0;
        var group = Defaults().Post("check", "/orders/{id}/check", new CheckOrder(),
            (string id, CheckedBody body) => { calls++; return new CheckInput(id, true); },
            validate: body => body.Count > 0).Build();
        var projection = group.Commands.Last().Responses;
        foreach (var body in new CheckedBody?[] { null, new(null!, 1), new("  ", 1), new("ok", 0) })
        {
            Assert.False(projection.TryBindInput("ready", body, out var input));
            Assert.Null(input);
            Assert.Throws<ArgumentException>(() => projection.BindInput("ready", body));
        }
        Assert.Equal(0, calls);
        Assert.Equal(new CheckInput("ready", true), projection.BindInput("ready", new CheckedBody("ok", 1)));
        Assert.Equal(1, calls);
        Assert.Throws<NotSupportedException>(() => Defaults().Post("check", "/orders/{id}/check", new CheckOrder(),
            (string id, UnsupportedBody _) => new CheckInput(id, true)));
    }

    public sealed record OrderRow(string Id);
    public sealed record ScopedRow(string Id, [property: System.Text.Json.Serialization.JsonPropertyName("tenant")] string Tenant);

    sealed class Lists : QueryModel
    {
        public Lists()
        {
            var input = Queries.WithInput<string>("owner");
            var scoped = new DomainModelBuilder().Entity<ScopedRow>("shop/scoped");
            Aliased = input.Array("shop/aliased", (q, tenant) => q.Source(scoped)
                .Where(o => tenant.Value == o.Tenant).Select(o => new OrderRow(o.Id)));
            Reserved = input.Array("shop/reserved", (q, tenant) => q.Source(AtomicOrder.Orders)
                .Where(o => o.Tenant == tenant.Value && o.Reserved).Select(o => new OrderRow(o.Id)));
            Available = input.Array("shop/available", (q, tenant) => q.Source(AtomicOrder.Orders)
                .Where(o => o.Tenant == tenant.Value && !o.Reserved).Select(o => new OrderRow(o.Id)));
            Unsafe = input.Array("shop/unsafe", (q, tenant) => q.Source(AtomicOrder.Orders)
                .Where(o => o.Tenant == tenant.Value || o.Reserved).Select(o => new OrderRow(o.Id)));
        }

        public RelationQuery<string, OrderRow[]> Aliased { get; }
        public RelationQuery<string, OrderRow[]> Reserved { get; }
        public RelationQuery<string, OrderRow[]> Available { get; }
        public RelationQuery<string, OrderRow[]> Unsafe { get; }
    }

    static ServiceSubjectGroup<Admission> Collection(RelationQuery<string, OrderRow[]> query) =>
        Group().GetMany("reserved", "/reserved", query, new("read"), new("1"), 10, 4096).Build();

    [Fact]
    public void CollectionsResolveEachDefaultOnceWithoutMutatingTheService()
    {
        var service = Service.Define(new("shop/orders"), new("7"), AtomicOrder.Source);
        var query = new Lists().Reserved;
        var custom = service.WithQueryDefaults(revision: new("8"))
            .WithQueryDefaults(limits: new(25, 4096)).Use(new ServiceDependencies()).Require(new("shop"));
        var prefix = Group(custom);
        var original = Group(service).GetMany("reserved", "/reserved", query, new("read")).Build();
        var inherited = prefix.GetMany("reserved", "/reserved", query, new("read")).Build();
        var revised = prefix.GetMany("reserved", "/reserved", query, new("read"), revision: new("9"), maximumRows: 1).Build();
        var smaller = prefix.GetMany("reserved", "/reserved", query, new("read"), maximumBytes: 100).Build();

        Check(original, "7", 10_000, 16 * 1024 * 1024);
        Check(inherited, "8", 25, 4096);
        Check(revised, "9", 1, 4096);
        Check(smaller, "8", 25, 100);
        Check(Collection(query), "1", 10, 4096);
        Assert.Equal(inherited.Declaration.Reference, smaller.Declaration.Reference);
        Assert.NotEqual(inherited.Declaration.Reference, revised.Declaration.Reference);

        static void Check(ServiceSubjectGroup<Admission> group, string revision, int rows, long bytes)
        {
            var selection = Assert.Single(new ShopApi(group).Plan.QueryDependencies.Queries);
            Assert.Equal(Assert.Single(group.Collections).Operation.Query, selection.Reference);
            Assert.Equal(revision, selection.Reference.RevisionId.Value);
            Assert.Equal(rows, selection.MaximumRows);
            Assert.Equal(bytes, selection.MaximumBytes);
        }
    }

    [Fact]
    public void EntityCollectionsKeepIndependentIdentitiesAndLimits()
    {
        var service = Service.Define(new("shop/orders"), new("7"), AtomicOrder.Source)
            .WithQueryDefaults(new("8"), new(20, 1024));
        var prefix = Group(service).GetMany("reserved", "/reserved", AtomicOrder.Orders, new("read"), Access,
            o => o.Reserved, o => new OrderRow(o.Id), revision: new("9"), maximumRows: 2);
        var group = prefix.GetMany("available", "/available", AtomicOrder.Orders, new("read"), Access,
            o => !o.Reserved, o => new OrderRow(o.Id), maximumBytes: 512).Build();
        var queries = new ShopApi(group).Plan.QueryDependencies.Queries;
        var local = Assert.Single(queries, q => q.Reference.RevisionId.Value == "9");
        var inherited = Assert.Single(queries, q => q.Reference.RevisionId.Value == "8");
        Assert.NotEqual(local.Reference.DefinitionId, inherited.Reference.DefinitionId);
        Assert.Equal((2, 1024L), (local.MaximumRows, local.MaximumBytes));
        Assert.Equal((20, 512L), (inherited.MaximumRows, inherited.MaximumBytes));
        Assert.Equal(Assert.Single(prefix.Build().Collections).Operation.Query, local.Reference);
    }

    [Fact]
    public void CollectionOverrideDoesNotChangeTheNextOperation()
    {
        var lists = new Lists();
        var service = Service.Define(new("shop/orders"), new("7"), AtomicOrder.Source)
            .WithQueryDefaults(new("8"), new(20, 1024));
        var group = Group(service)
            .GetMany("available", "/available", lists.Available, new("read"), revision: new("9"), maximumBytes: 512)
            .GetMany("reserved", "/reserved", lists.Reserved, new("read")).Build();
        var queries = new ShopApi(group).Plan.QueryDependencies.Queries;
        var local = Assert.Single(queries, q => q.Reference.RevisionId.Value == "9");
        var inherited = Assert.Single(queries, q => q.Reference.RevisionId.Value == "8");
        Assert.Equal((20, 512L), (local.MaximumRows, local.MaximumBytes));
        Assert.Equal((20, 1024L), (inherited.MaximumRows, inherited.MaximumBytes));
    }

    [Fact]
    public void RepeatedCollectionRequiresOneSelectionForTheSameQuery()
    {
        var query = new Lists().Reserved;
        var first = Group().GetMany("reserved", "/reserved", query, new("read"), new("1"), 10, 4096);
        ShopApi Second(string revision, int rows, long bytes) => new(first
            .GetMany("also", "/also", query, new("read"), new(revision), rows, bytes).Build());
        Assert.Single(Second("1", 10, 4096).Plan.QueryDependencies.Queries);
        foreach (var (revision, rows, bytes) in new[] { ("2", 10, 4096), ("1", 11, 4096), ("1", 10, 4097) })
        {
            var error = Assert.Throws<ServiceBindingValidationException>(() => Second(revision, rows, bytes));
            Assert.Contains(error.Validation.Diagnostics, d => d.Code == "services.api.querySelectionMismatch");
        }
    }

    sealed class WeakReader<TInput, TResult>(RelationQuery<TInput, TResult> query) : IRelationQueryReader<TInput, TResult>
    {
        public RelationQueryConsistency Consistency => RelationQueryConsistency.Eventual;
        public RelationQuery<TInput, TResult> Definition => query;
        public Task<TResult> ReadAsync(TInput input, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A weak reader must never execute.");
    }

    sealed class WeakReadStorage(IAtomicServicePersistence storage) : IAtomicServicePersistence
    {
        public IEntityRepository Repository(ValueContract observation) => storage.Repository(observation);
        public IAtomicProcessBinding BindAtomic<TInput, TResult>(ProcessModel<TInput, TResult> model,
            InteractionAuthorityScope scope, ServiceProcessOperation operation, IServiceInvocationAuthorization authorization,
            ParticipantGrant? participant = null) =>
            storage.BindAtomic(model, scope, operation, authorization, participant);
        public IRelationQueryReader<TInput, TResult> Query<TInput, TResult>(RelationQuery<TInput, TResult> query,
            int maximumRows, long maximumBytes, RelationQueryConsistency consistency)
        {
            Assert.Equal(RelationQueryConsistency.SingleSnapshot, consistency);
            return new WeakReader<TInput, TResult>(query);
        }
    }

    [Fact]
    public void CollectionRejectsWeakerConsistencyAtBindingBeforeOpeningStorage()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var persistence = new ShopStorage("orders").Mappings.Bind(db, "shop").ForServices();
        var weak = new WeakReadStorage((IAtomicServicePersistence)persistence);
        var error = Assert.Throws<ServiceBindingValidationException>(() =>
            Collection(new Lists().Reserved).BindAtomic(weak, Scope, Access));
        Assert.Contains(error.Validation.Diagnostics, d => d.Code == ServiceBindingDiagnosticCodes.QueryPlacementUnsupported);
    }

    [Fact]
    public void InvalidQuerySelectionsFailAtDeclaration()
    {
        var query = new Lists().Reserved;
        var service = Service.Define(new("shop/orders"), new("7"), AtomicOrder.Source);
        Assert.Throws<ArgumentException>(() => service.WithQueryDefaults(revision: default(ExecutionRevisionId)));
        Assert.Throws<ArgumentException>(() => Group(service).GetMany("r", "/r", query, new("read"), revision: default(ExecutionRevisionId)));
        foreach (var rows in new[] { -1, 0 })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceQueryLimits(rows, 128));
            Assert.Throws<ArgumentOutOfRangeException>(() => Group().GetMany("r", "/r", query, new("read"), maximumRows: rows));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceQueryLimits(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Group().GetMany("r", "/r", query, new("read"), maximumBytes: -1));
    }

    static async Task<WebApplication> HostCollection(NpgsqlDataSource db, ShopStorage storage,
        ServiceSubjectGroup<Admission> group, string grant, IServiceInvocationAuthorization? access = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddRequestOperationContext();
        builder.Services.AddFixedRequestIdentity(Identity(grant));
        builder.Services.AddKeyedSingleton("shop", db);
        builder.Services.AddCohesiveServices(ModelActivator.Create<ShopApplication>(services => services
            .AddSingleton(new ShopApi(group, access)).AddSingleton(storage)));
        var app = builder.Build();
        try
        {
            app.UseRequestOperationContext();
            app.UseAuthorization();
            await app.MapServicesAsync();
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CollectionBudgetsRejectOverflowInsteadOfReturningAPrefix()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "budget_orders_" + Guid.NewGuid().ToString("N");
        var storage = new ShopStorage(orders);
        var query = new Lists().Reserved;
        var service = Service.Define(new("shop/orders"), new("7"), AtomicOrder.Source)
            .WithQueryDefaults(limits: new(1, 4096));
        var context = OperationContext.Create().WithIdentityContext(Identity("read"));

        ServiceSubjectGroup<Admission> Select(int? rows = null, long? bytes = null) =>
            Group(service).GetMany("reserved", "/reserved", query, new("read"),
                maximumRows: rows, maximumBytes: bytes).Build();

        async Task AssertOverflow(ServiceSubjectGroup<Admission> group)
        {
            var resultType = Assert.Single(group.Collections).Endpoint.Operation.Results.Single(r => r.Kind == ApiResultKind.DomainError);
            Assert.Equal(typeof(ApiProblem), resultType.BodyType);
            Assert.Equal(422, resultType.Http!.StatusCode);
            var runtime = group.BindAtomic(storage.Mappings.Bind(db, "shop").ForServices(), Scope, Access);
            var result = await runtime.ReadCollectionAsync(context, "reserved");
            Assert.Equal(ApiResultKind.DomainError, result.Kind);
            var problem = Assert.IsType<ApiProblem>(result.Value);
            Assert.Equal("services.query.resultLimitExceeded", problem.Code);
            await using var app = await HostCollection(db, storage, group, "read");
            using var http = new HttpClient { BaseAddress = new(app.Urls.Single()) };
            using var response = await http.GetAsync("/reserved");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(problem, await response.Content.ReadFromJsonAsync<ApiProblem>());
        }

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('first','local',true,0),('second','local',true,0);
                """);
            await setup.ExecuteNonQueryAsync();
            await AssertOverflow(Select());
            await AssertOverflow(Select(rows: 2, bytes: 1));
            var exact = Select(rows: 2).BindAtomic(storage.Mappings.Bind(db, "shop").ForServices(), Scope, Access);
            var result = await exact.ReadCollectionAsync(context, "reserved");
            Assert.Equal(ApiResultKind.Success, result.Kind);
            Assert.Equal(2, Assert.IsType<OrderRow[]>(result.Value).Length);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void CollectionRequiresAnEnforcedOwnerPredicateAndScopeWidePolicy()
    {
        var lists = new Lists();
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(Collection(lists.Unsafe)));
        var good = Collection(lists.Reserved);
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(good,
            new IdentityServiceInvocationAuthorization("tenant", new("Id"))));
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(good, new DenyRead("local", "local")));
        _ = new ShopApi(good);
        var aliased = Collection(lists.Aliased);
        _ = new ShopApi(aliased, new IdentityServiceInvocationAuthorization("tenant", new("tenant")));
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(aliased));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task CollectionUsesOnlyAuthorizedScopeAndPreservesTypedArrays() =>
        CheckCollection(Collection(new Lists().Reserved));

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task EntityCollectionAppliesScopeBeforeBusinessPredicateAndProjection() =>
        CheckCollection(Group().GetMany("reserved", "/reserved", AtomicOrder.Orders, new("read"), Access,
            where: o => o.Reserved || o.Id == "other", select: o => new OrderRow(o.Id)).Build());

    [Fact]
    public void EntityCollectionUsesLogicalOwnerAndRejectsMismatchedPolicy()
    {
        var scoped = new DomainModelBuilder().Entity<ScopedRow>("shop/scoped");
        var access = new IdentityServiceInvocationAuthorization("tenant", new("tenant"));
        var group = Group().GetMany("list", "/list", scoped, new("read"), access,
            where: o => o.Id != "", select: o => new OrderRow(o.Id)).Build();
        _ = new ShopApi(group, access);
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(group));
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(group, new DenyRead("local", "local")));
    }

    static async Task CheckCollection(ServiceSubjectGroup<Admission> group)
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "collection_orders_" + Guid.NewGuid().ToString("N");
        var storage = new ShopStorage(orders);
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('ready','local',true,0),('other','elsewhere',true,0),('idle','local',false,0);
                """);
            await setup.ExecuteNonQueryAsync();
            foreach (var (logical, physical) in new[] { ("local", "foreign"), ("foreign", "local") })
            {
                var runtime = group.BindAtomic(storage.Mappings.Bind(db, "shop").ForServices(), Scope, Access);
                var context = OperationContext.Create().WithIdentityContext(Identity("read", logical, physical));
                var denied = await runtime.ReadCollectionAsync(context, "reserved");
                Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
                Assert.Null(denied.Value);
            }
            foreach (var grant in new[] { "write", "read" })
            {
                await using var app = await HostCollection(db, storage, group, grant);
                using var http = new HttpClient { BaseAddress = new(app.Urls.Single()) };
                using var response = await http.GetAsync("/reserved?owner=elsewhere");
                if (grant == "write")
                {
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                    continue;
                }
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(new OrderRow("ready"), Assert.Single((await response.Content.ReadFromJsonAsync<OrderRow[]>())!));
                await using var clear = db.CreateCommand($"UPDATE {orders} SET reserved=false WHERE tenant='local'");
                await clear.ExecuteNonQueryAsync();
                Assert.Empty((await http.GetFromJsonAsync<OrderRow[]>("/reserved"))!);
            }
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    sealed class ShopApi : ApiBindingModel
    {
        public ShopApi(ServiceSubjectGroup<Admission> group, IServiceInvocationAuthorization? authorization = null) =>
            Bindings.BindAtomic(Scope, authorization ?? Access, group);
    }

    sealed class ShopStorage : StorageModel
    {
        public ShopStorage(string orders) =>
            Mappings = Storage.Postgres(new("shop"), b =>
            {
                b.Entity(AtomicOrder.Stocks, PostgresEntityRepositoryMapping.For(AtomicOrder.Stocks).Table("public", "stock")
                    .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
                b.Entity(AtomicOrder.Orders, PostgresEntityRepositoryMapping.For(AtomicOrder.Orders).Table("public", orders)
                    .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
            }, "shop");

        public PostgresPersistenceBindings Mappings { get; }
    }

    sealed class ShopApplication : ApplicationModel
    {
        public required ShopApi Api { get; init; }
        public required ShopStorage Storage { get; init; }
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("Missing")]
    [InlineData("Reserved")]
    public void AtomicBindingRequiresTheExactStringOwnerBeforeOpeningStorage(string field)
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var persistence = new ShopStorage("orders").Mappings.Bind(db, "shop").ForServices();
        var command = Command("confirm", new AdmitOrder(), "write");
        var error = Assert.Throws<ServiceBindingValidationException>(() =>
            command.BindAtomic(persistence, Scope, new IdentityServiceInvocationAuthorization("tenant", new(field))));
        var diagnostic = Assert.Single(error.Validation.Diagnostics);
        Assert.Equal(ServiceBindingDiagnosticCodes.OwnershipFieldInvalid, diagnostic.Code);
        Assert.Contains(field, diagnostic.Message);
        Assert.Contains("confirm", diagnostic.Message);
        Assert.Contains(AtomicOrder.Orders.Definition.Name.Value, diagnostic.Message);
        command.BindAtomic(persistence, Scope, Access);
    }

    [Fact]
    public void InspectionRetainsTheBoundServiceAndExactProcessesWithoutStorage()
    {
        var group = Group().Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved).Build();
        IExecutionDocumentSource model = new ShopApi(group);
        var documents = model.ExecutionDocuments;
        Assert.Equal(3, documents.Count);
        Assert.Same(group.Declaration, Assert.Single(documents, d => d.Reference == group.Declaration.Reference));
        foreach (var command in group.Commands)
            Assert.Single(documents, d => d.Reference == command.Operation.Process);
    }

    [Fact]
    public void OptionalPredicateDiagnosticIdentifiesTheAuthoredField()
    {
        var model = new OptionalFlag();
        var error = Assert.Throws<ServiceBindingValidationException>(() =>
            Service.Define(new("shop/flag"), new("1"), model.Provenance).Operation("check").Run(model.Definition));
        Assert.Contains("Reserved", error.Message);
        Assert.Contains("compare with true", error.Message);
        Assert.Contains("== true", error.Message);
        Assert.Contains("guard the same Entity", error.Message);
        Assert.Contains("expr.result.typeMismatch", error.Message);
        Assert.All(error.Validation.Diagnostics, diagnostic => Assert.NotNull(diagnostic.Location));
    }

    [Fact]
    public void CreationOnlyOperationChecksOwnershipWithoutAnyPointRead()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var storage = new ShopStorage("orders").Mappings.Bind(db, "shop");
        var model = new OpenOrder();
        var declaration = Service.Define(new("shop/open"), new("1"), model.Provenance)
            .Operation("open").Run(model.Definition).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        var policy = new IdentityServiceInvocationAuthorization("tenant", new("tenant"));
        var error = Assert.Throws<ServiceBindingValidationException>(() =>
            storage.BindAtomicService(declaration, model.Definition, Scope, model.Dependencies, policy));
        Assert.Equal(ServiceBindingDiagnosticCodes.OwnershipFieldInvalid, Assert.Single(error.Validation.Diagnostics).Code);
        storage.BindAtomicService(declaration, model.Definition, Scope, model.Dependencies, Access);
    }

    sealed record Summary(string Id, string Owner);

    [Fact]
    public void ProtectedReadChecksItsOwnLogicalOwnerEvenWithMatchingPhysicalPartitionColumns()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var summary = new Cohesive.Transitions.Authoring.DomainModelBuilder().Entity<Summary>("shop/summary");
        var mappings = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.Entity(AtomicOrder.Orders, PostgresEntityRepositoryMapping.For(AtomicOrder.Orders).Table("public", "orders")
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
            b.Entity(summary, PostgresEntityRepositoryMapping.For(summary).Table("public", "summaries")
                .Identity(s => s.Id, "id").Partition(s => s.Owner, "tenant").Build());
        });
        var service = Service.Define(new("shop/summary-api"), new("1"), AtomicOrder.Source)
            .Subjects<Admission>(new("write"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NotFound(Admission.Missing).Conflict(Admission.Conflict))
            .Post("confirm", "/orders/{id}/confirm", new AdmitOrder())
            .Get("summary", "/orders/{id}", summary, new("read"), s => s.Id).Build();
        var persistence = mappings.Bind(db, "shop").ForServices();
        var error = Assert.Throws<ServiceBindingValidationException>(() => service.BindAtomic(persistence, Scope, Access));
        var diagnostic = Assert.Single(error.Validation.Diagnostics);
        Assert.Equal(ServiceBindingDiagnosticCodes.OwnershipFieldInvalid, diagnostic.Code);
        Assert.Contains("summary", diagnostic.Message);
        Assert.Contains("Tenant", diagnostic.Message);
        service.BindAtomic(persistence, Scope, new DenyRead("local", "local"));
    }

    [Fact]
    public void SubjectGroupFreezesRoutesAndRejectsInvalidRoutesOrNonAtomicCommands()
    {
        var builder = Group();
        var commands = builder.Build();
        var all = builder.Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved).Build();
        Assert.Empty(commands.Reads);
        var api = new ShopApi(all);
        Assert.Equal(3, api.Plan.Implementations.Length);
        Assert.All(api.Plan.Implementations, item => Assert.Same(all.Declaration, item.Service!.Declaration));
        Assert.Equal("read", Assert.Single(Assert.Single(all.Reads).Operation.AuthorizationRequirements).Id);
        Assert.All(all.Commands, c => Assert.Equal("write", Assert.Single(c.Operation.AuthorizationRequirements).Id));
        Assert.Throws<ArgumentException>(() => new ShopApi(Group().Get("status", "/orders/{wrong}",
            AtomicOrder.Orders, new("read"), o => o.Reserved).Build()));
        Assert.Throws<ServiceBindingValidationException>(() => new ShopApi(
            Group().Post("inspect", "/orders/{id}/inspect", new InspectOrder()).Build()));
    }

    [Fact]
    public void SharedPrefixKeepsCommandAndReadBranchesIndependent()
    {
        var prefix = Group();
        var read = prefix.Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved);
        var write = prefix.Post("retry", "/orders/{id}/retry", new AdmitOrder());
        var withRead = read.Build();
        Assert.Equal(2, withRead.Commands.Length);
        Assert.Equal("status", Assert.Single(withRead.Reads).Operation.Id);
        var withWrite = write.Build();
        Assert.Equal(new[] { "confirm", "create", "retry" }, withWrite.Commands.Select(c => c.OperationId));
        Assert.Empty(withWrite.Reads);
        Assert.Equal(Group().Build().Declaration.Reference, prefix.Build().Declaration.Reference);
    }

    [Fact]
    public void StandaloneReadRollsBackForeignContributionAndCanBeRegisteredFirst()
    {
        var group = Group().Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved).Build();
        var read = Assert.Single(group.Reads);
        var plan = new ServiceImplementationPlan();
        var foreign = new ApiDefinition(new[] { group.Commands[0].Responses.Endpoint });
        Assert.Throws<ServiceBindingValidationException>(() => plan.ImplementRead(foreign, read));
        plan.ImplementRead(new ApiDefinition(new[] { read.Endpoint }), read);
        Assert.Same(read.Endpoint.Operation, Assert.Single(plan.Definition.Endpoints).Operation);
        Assert.Equal(read.Observation, Assert.Single(plan.RepositoryRequirements));
    }

    sealed class NoStore : ProcessModel<string, Admission>
    {
        protected override ProcessAuthoringMetadata Metadata =>
            new ProcessAuthoringMetadata(new("shop/no-store"), new("1"), new("return"),
                ProcessRecoveryPolicy.ContinueAttempt, AtomicOrder.Source).RequireAtomicity();
        protected override Process<string, Admission> CreateDefinition() =>
            ProcessAuthoring.Create<string, Admission>(Metadata, p => p.Return(new("return"), p.Constant(Admission.Accepted)));
        protected override ProcessTask<Admission> Execute(ProcessContext process, string input) => throw new NotSupportedException();
    }

    [Fact]
    public async Task RepositoryFreeCommandHasTheSamePlacementDiagnosticAtAdmissionAndBinding()
    {
        var command = Command("empty", new NoStore(), "write");
        var storage = new ServiceStorageComposition(Array.Empty<IServiceStorageComposition>());
        var api = new OrderApi(command);
        var offline = Assert.Throws<ServiceBindingValidationException>(() => storage.Validate([api.Plan]));
        Assert.Equal("services.storage.atomicPlacement", Assert.Single(offline.Validation.Diagnostics).Code);

        // Direct binding can introduce a command that was absent from the validated plans.
        storage.Validate([]);
        using var services = new ServiceCollection().BuildServiceProvider();
        var persistence = await storage.BindAsync(services);
        var runtime = Assert.Throws<ServiceBindingValidationException>(() => command.BindAtomic(persistence, Scope, Access));
        Assert.Equal(Assert.Single(offline.Validation.Diagnostics), Assert.Single(runtime.Validation.Diagnostics));
    }

    [Fact]
    public void AtomicDependenciesCannotSpanStoresEvenWhenBothRepositoriesExist()
    {
        var orders = PostgresPersistenceBindings.Define(new("shop"), b => b.Entity(AtomicOrder.Orders,
            PostgresEntityRepositoryMapping.For(AtomicOrder.Orders).Table("public", "orders")
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build()));
        var stock = PostgresPersistenceBindings.Define(new("warehouse"), b => b.Entity(AtomicOrder.Stocks,
            PostgresEntityRepositoryMapping.For(AtomicOrder.Stocks).Table("public", "stock")
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Units, "units").Build()));
        var storage = new ServiceStorageComposition([new PostgresStorageComposition(orders), new PostgresStorageComposition(stock)]);
        var api = new ShopApi(Group().Build());
        var error = Assert.Throws<ServiceBindingValidationException>(() => storage.Validate([api.Plan]));
        Assert.Equal("services.storage.atomicPlacement", Assert.Single(error.Validation.Diagnostics).Code);
    }

    sealed class DenyRead(string logical, string partition) : IServiceInvocationAuthorization
    {
        public int ResourceChecks { get; private set; }

        public ValueTask<ScopeRef?> AdmitAsync(OperationContext context, ServiceOperation operation) =>
            ValueTask.FromResult<ScopeRef?>(new(logical, "tenant", PartitionKey: partition));

        public ValueTask<bool> AuthorizeResourceAsync(OperationContext context, ServiceOperation operation, EntitySnapshot snapshot)
        {
            ResourceChecks++;
            return ValueTask.FromResult(false);
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ApplicationCompositionSharesTheStoreAndProtectsStatusIndependently()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "subject_orders_" + Guid.NewGuid().ToString("N");
        var storage = new ShopStorage(orders);
        Assert.Same(storage.Mappings, Assert.Single(storage.Definition));
        var projections = 0;
        var group = Group()
            .Post("checked", "/orders/{id}/checked", new CheckOrder(),
                (string id, CheckedBody body) => new CheckInput(id, false), validate: body => body.Count > 0)
            .Post("check", "/orders/{id}/check", new CheckOrder(), (string id, CheckBody body) => new CheckInput(id, body.Reserved))
            .Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"),
            order => { projections++; return order.Reserved; }).Build();
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('ready','local',false,0),('other','elsewhere',false,0);
                """);
            await setup.ExecuteNonQueryAsync();
            foreach (var (logical, physical, checks) in new[] { ("local", "local", 1), ("other", "local", 0), ("local", "other", 0) })
            {
                var deny = new DenyRead(logical, physical);
                var runtime = group.BindAtomic(storage.Mappings.Bind(db, "shop").ForServices(), Scope, deny);
                var result = await runtime.ReadSubjectAsync(OperationContext.Create(), "status", "ready");
                Assert.Equal(checks == 1 ? ApiResultKind.NotFound : ApiResultKind.Forbidden, result.Kind);
                Assert.Null(result.Value);
                Assert.Equal(checks, deny.ResourceChecks);
                Assert.Equal(0, projections);
            }
            var denied = new DenyRead("local", "local");
            foreach (var (grant, access) in new (string Grant, IServiceInvocationAuthorization Access)[]
                     { ("write", Access), ("read", denied), ("read", Access) })
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Services.AddRequestOperationContext();
                builder.Services.AddFixedRequestIdentity(Identity(grant));
                builder.Services.AddKeyedSingleton("shop", db);
                builder.Services.AddCohesiveServices(ModelActivator.Create<ShopApplication>(services => services
                    .AddSingleton(new ShopApi(group, access)).AddSingleton(storage)));
                await using var app = builder.Build();
                app.UseRequestOperationContext();
                app.UseAuthorization();
                await app.MapServicesAsync();
                app.Urls.Add("http://127.0.0.1:0");
                await app.StartAsync();
                using var http = new HttpClient { BaseAddress = new(app.Urls.Single()) };
                if (access == denied)
                {
                    foreach (var subject in new[] { "ready", "missing" })
                    {
                        using var hidden = await http.GetAsync("/orders/" + subject);
                        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                        Assert.Empty(await hidden.Content.ReadAsByteArrayAsync());
                    }
                    Assert.Equal(1, denied.ResourceChecks);
                    Assert.Equal(0, projections);
                    continue;
                }
                await CheckBodyRoute(http, grant);
                using var command = await http.PostAsync("/orders/ready/confirm", null);
                Assert.Equal(grant == "write" ? HttpStatusCode.Accepted : HttpStatusCode.Forbidden, command.StatusCode);
                using var status = await http.GetAsync("/orders/ready");
                Assert.Equal(grant == "read" ? HttpStatusCode.OK : HttpStatusCode.Forbidden, status.StatusCode);
                if (grant == "read")
                {
                    Assert.Equal("true", await status.Content.ReadAsStringAsync());
                    using var other = await http.GetAsync("/orders/other");
                    Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
                }
                Assert.Equal(grant == "read" ? 1 : 0, projections);
            }
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void BodyProjectionKeepsRequestAndProcessContractsDistinct()
    {
        var group = Group().Post("check", "/orders/{id}/check", new CheckOrder(),
            (string id, CheckBody body) => new CheckInput(id, body.Reserved)).Build();
        var command = group.Commands.Single(c => c.OperationId == "check");
        var http = command.Responses.Endpoint.Operation;
        Assert.Equal(typeof(CheckBody), http.RequestType);
        Assert.Equal(typeof(CheckBody), http.Http!.Body!.BodyType);
        Assert.Contains(http.Results, r => r.Http!.StatusCode == 415);
        Assert.Contains(http.Results, r => r.Http!.StatusCode == 400);
        Assert.All(group.Commands.Where(c => c != command), c => Assert.Null(c.Responses.Endpoint.Operation.Http!.Body));
        Assert.Throws<ArgumentNullException>(() => Group().Post<CheckBody, CheckInput>(
            "missing", "/orders/{id}/check", new CheckOrder(), null!));
    }

    static async Task CheckBodyRoute(HttpClient http, string grant)
    {
        using var invalidCount = await http.PostAsJsonAsync("/orders/unknown/checked", new CheckedBody("ok", 0));
        Assert.Equal(grant == "write" ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden, invalidCount.StatusCode);
        if (grant == "write") Assert.Contains("services.input.invalid", await invalidCount.Content.ReadAsStringAsync());
        using var missing = await http.PostAsync("/orders/unknown/check", System.Net.Http.Json.JsonContent.Create(new CheckBody(false)));
        using var ready = await http.PostAsync("/orders/ready/check", System.Net.Http.Json.JsonContent.Create(new CheckBody(false)));
        if (grant != "write")
        {
            Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, ready.StatusCode);
            return;
        }
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, ready.StatusCode);
        Assert.Empty(await ready.Content.ReadAsByteArrayAsync());
        using var mismatch = await http.PostAsync("/orders/ready/check", System.Net.Http.Json.JsonContent.Create(new CheckBody(true)));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        foreach (var json in new[] { "{", "null" })
        {
            using var invalid = await http.PostAsync("/orders/ready/check", new StringContent(json, null, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var wrong = await http.PostAsync("/orders/ready/check", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrong.StatusCode);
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

internal sealed record CheckBody(bool Reserved);
internal sealed record CheckInput(string Id, bool Reserved);

[Process("shop/check", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class CheckOrder : ProcessModel<CheckInput, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, CheckInput input)
    {
        var found = await process.PointRead(AtomicOrder.Orders, input.Id);
        if (found.Entity == null)
            return Admission.Missing;
        if (found.Entity.Reserved != input.Reserved)
            return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/optional-flag", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OptionalFlag : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var found = await process.PointRead(AtomicOrder.Orders, input);
        if (found.Entity!.Reserved)
            return Admission.Accepted;
        return Admission.Missing;
    }
}
