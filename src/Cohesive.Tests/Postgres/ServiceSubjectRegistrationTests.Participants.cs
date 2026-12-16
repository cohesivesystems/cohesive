using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal sealed record ConfirmBy(string Id, string Actor) : IActorCommand;

[Process("shop/confirm-by", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class ConfirmByUser : ProcessModel<ConfirmBy, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, ConfirmBy input)
    {
        var row = await process.PointRead(Orders, input.Id);
        if (row.Entity == null) return Admission.Missing;
        if (row.Entity.Reserved == true) return Admission.Accepted;
        var confirmed = await process.Transition(Confirm, input.Id);
        return Admission.Accepted;
    }
}

public sealed partial class ServiceSubjectRegistrationTests
{
    static ServiceSubjectGroup<Admission> ApprovalGroup(IdentityServiceInvocationAuthorization access,
        ParticipantGrant? grant = null) =>
        Service.Define(new("shop/approval"), new("1"), Source)
            .Subjects<Admission>(new("write"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NotFound(Admission.Missing).Conflict(Admission.Conflict),
                read: new("read"), access: access)
            .PostAs("approve", "/customers/{customer}/{id}", new ConfirmByUser(), ["customer", "id"],
                (SubjectRouteValues route, PrincipalRef actor, CheckBody _) => new ConfirmBy(route["id"], actor.Id),
                write: new("approve"), participant: grant ?? ParticipantGrant.On(Orders, Confirm, o => o.Id, new("request")))
            .Get("status", "/customers/{customer}/{id}", Orders, row => row.Reserved,
                ["customer", "id"], route => route["id"])
            .Build();

    [Fact]
    public void RouteAndActorOnlyBindAnObjectWithoutProjectingAnEmptyValidationShape()
    {
        var access = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), new ChangingDirectory());
        var group = Service.Define(new("shop/approval"), new("1"), Source)
            .Subjects<Admission>(new("approve"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NotFound(Admission.Missing).Forbidden(Admission.Conflict),
                access: access, inputs: InputValidator.Create(o => o.UseDataAnnotations()))
            .PostAs("approve", "/customers/{customer}/{id}", new ConfirmByUser(), ["customer", "id"],
                (route, actor) => new ConfirmBy(route["id"], actor.Id))
            .Build();
        var response = Assert.Single(group.Commands).Responses;
        var op = response.Endpoint.Operation;
        Assert.Equal(typeof(void), Assert.Single(op.Results, result => result.Kind == ApiResultKind.Forbidden).BodyType);
        var type = op.Http!.Body!.BodyType;
        foreach (var json in new[] { "{}", """{"actor":"mallory"}""" })
        {
            var body = System.Text.Json.JsonSerializer.Deserialize(json, type);
            Assert.True(response.TryBindActor(new(new Dictionary<string, object?> { ["id"] = "bob" }),
                new("alice", PrincipalKind.User), body, out var input));
            Assert.Equal(new ConfirmBy("bob", "alice"), input);
        }
        Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize("[]", type));
    }

    [Fact]
    public void ParticipantBindingRequiresExistingStateAndTheExactTransition()
    {
        var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), new ChangingDirectory());
        var group = ApprovalGroup(policy);
        var command = Assert.Single(group.Commands);
        Assert.Equal("Id", command.Participant!.Field);
        Assert.True(command.Participant.DistinctFromCaller);
        Assert.Throws<ArgumentException>(() => ApprovalGroup(Access));
        Assert.ThrowsAny<ArgumentException>(() => ParticipantGrant.On(Orders, Confirm, o => o.Id + "x", new("request")));
        using var source = NpgsqlDataSource.Create("Host=localhost");
        Assert.Throws<ArgumentException>(() => ApprovalGroup(policy, ParticipantGrant.On(Stocks, Reserve, s => s.Id,
            new("request"))).BindAtomic(new ShopStorage("orders").Mappings.Bind(
                source, "shop").ForServices(), Scope));
        Assert.Throws<InvalidOperationException>(() => command.Responses.BindInput("owner", new CheckBody(true)));
        Assert.True(command.Responses.TryBindActor(new(new Dictionary<string, object?> { ["id"] = "bob" }),
            new("alice", PrincipalKind.User), new CheckBody(false), out var projected));
        Assert.Equal(new ConfirmBy("bob", "alice"), projected);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ParticipantMustBeDistinctAndCurrentAtTheWriteButNotOnReplay()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "approval_" + Guid.NewGuid().ToString("N");
        var access = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), new PostgresMembershipDirectory(db));
        var runtime = ApprovalGroup(access).BindAtomic(new ShopStorage(orders).Mappings.Bind(db, "shop").ForServices(), Scope);
        var context = OperationContext.Create().WithIdentityContext(Identity("approve"));
        async Task<ApiResultKind> Approve(string id, string actor = "alice") =>
            (await runtime.ExecuteProcessAsync(context, "approve", new(new("approval"), new("one")),
                ObservationValue.FromObject(new ConfirmBy(id, actor)))).Kind;
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        await Execute(PostgresMembershipDirectory.SchemaSql);
        const string local = "scope_kind='tenant' AND scope_id='local'";
        try
        {
            await Execute($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('alice','local',false,0), ('bob','local',false,0);
                INSERT INTO cohesive_identity.membership(actor,scope_kind,scope_id,capabilities)
                VALUES ('alice','tenant','local',ARRAY['approve','request']), ('bob','tenant','local',ARRAY['request']);
                """);
            Assert.Equal(ApiResultKind.Forbidden, await Approve("alice"));
            Assert.Equal(ApiResultKind.Forbidden, await Approve("bob", "other"));
            await using (var admin = await db.OpenConnectionAsync())
            await using (var removal = await admin.BeginTransactionAsync())
            {
                await using var revoke = new NpgsqlCommand($"UPDATE cohesive_identity.membership SET active=false WHERE {local} AND actor='bob'", admin, removal);
                await revoke.ExecuteNonQueryAsync();
                var request = Approve("bob");
                await WaitForLock(db, admin.ProcessID);
                await removal.CommitAsync();
                Assert.Equal(ApiResultKind.Forbidden, await request);
            }
            await using var changed = db.CreateCommand($"SELECT count(*) FROM {orders} WHERE reserved");
            Assert.Equal(0L, await changed.ExecuteScalarAsync());
            await Execute($"UPDATE cohesive_identity.membership SET active=true WHERE {local} AND actor='bob'");
            Assert.Equal(ApiResultKind.Success, await Approve("bob"));
            Assert.Equal(1L, await changed.ExecuteScalarAsync());
            await Execute($"DELETE FROM cohesive_identity.membership WHERE {local} AND actor='bob'");
            Assert.Equal(ApiResultKind.Success, await Approve("bob"));
            await Execute($"DELETE FROM cohesive_identity.membership WHERE {local} AND actor='alice'");
            Assert.Equal(ApiResultKind.Forbidden, await Approve("bob"));
        }
        finally
        {
            await Execute($"DELETE FROM cohesive_identity.membership WHERE {local} AND actor IN ('alice','bob'); DROP TABLE IF EXISTS {orders}");
        }
    }
}
