using Cohesive.Model.Serialization;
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
    sealed class ChangingDirectory : ICurrentMembershipDirectory
    {
        long revision;

        public ValueTask<CurrentMembership?> FindAsync(PrincipalRef actor, ScopeRef scope, CancellationToken cancellationToken) =>
            ValueTask.FromResult<CurrentMembership?>(new(++revision, ["read"]));
    }

    static async Task WaitForLock(NpgsqlDataSource db, int pid, bool waiting = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var check = db.CreateCommand(waiting
            ? "SELECT cardinality(pg_blocking_pids($1)) > 0"
            : "SELECT EXISTS(SELECT FROM pg_stat_activity WHERE $1=ANY(pg_blocking_pids(pid)))");
        check.Parameters.AddWithValue(pid);
        while (!(bool)(await check.ExecuteScalarAsync(limit.Token))!)
            await Task.Delay(10, limit.Token);
    }

    [Fact]
    public async Task DirectoryIgnoresClaimGrantsAndRequiresAnEnlistedCommandOwner()
    {
        var directory = new ChangingDirectory();
        var access = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), directory);
        var context = OperationContext.Create().WithIdentityContext(Identity("write"));
        var group = Group().Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved).Build();
        Assert.Null(await access.AdmitAsync(context, group.Commands.First().Operation));
        var resolver = new ClaimsIdentityContextResolver(new("local", "tenant"), "site") { SelectScopeWithoutGrants = true };
        var identity = await resolver.ResolveAsync(new(new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.NameIdentifier, "alice"),
                new("site", "local")], "host"))));
        Assert.Empty(identity.Grants);
        Assert.True(identity.TryGetSingleEffectiveScope("tenant", out _));
        await using var db = NpgsqlDataSource.Create("Host=localhost");
        var persistence = new ShopStorage("orders").Mappings.Bind(db, "shop").ForServices();
        Assert.Throws<NotSupportedException>(() => group.BindAtomic(persistence, Scope, access));
        await using var other = NpgsqlDataSource.Create("Host=localhost");
        Assert.Throws<NotSupportedException>(() => group.BindAtomic(persistence, Scope,
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), new PostgresMembershipDirectory(other))));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CurrentMembershipChecksEachReadAndRejectsReusedAuthority()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "read_orders_" + Guid.NewGuid().ToString("N");
        var directory = new PostgresMembershipDirectory(db);
        var access = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), directory);
        var group = Group().Get("status", "/orders/{id}", AtomicOrder.Orders, new("read"), o => o.Reserved)
            .GetMany("list", "/reserved", new Lists().Reserved, new("read")).Build();
        var runtime = group.BindAtomic(new ShopStorage(orders).Mappings.Bind(db, "shop").ForServices(), Scope, access);
        var context = OperationContext.Create().WithIdentityContext(Identity("write"));
        var actor = Identity("write").Actor;
        var site = new ScopeRef("local", "tenant");
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        const string insert = "INSERT INTO cohesive_identity.membership(actor,scope_kind,scope_id,capabilities) VALUES ('alice','tenant','local','{read}')";
        const string remove = "DELETE FROM cohesive_identity.membership WHERE actor='alice' AND scope_kind='tenant' AND scope_id='local'";
        await Execute(PostgresMembershipDirectory.SchemaSql);
        try
        {
            await Execute($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('one','local',true,0);
                {insert};
                """);
            var initial = await directory.FindAsync(actor, site, default);
            Assert.NotNull(initial);
            Assert.Equal(ApiResultKind.Success, (await runtime.ReadSubjectAsync(context, "status", "one")).Kind);
            Assert.Equal(ApiResultKind.Success, (await runtime.ReadCollectionAsync(context, "list")).Kind);
            Assert.Null(await directory.FindAsync(actor with { Kind = PrincipalKind.ServiceAccount }, site, default));
            Assert.Null(await directory.FindAsync(actor, new("other", "tenant"), default));
            await Execute("UPDATE cohesive_identity.membership SET active=false WHERE actor='alice' AND scope_kind='tenant' AND scope_id='local'");
            Assert.Equal(ApiResultKind.Forbidden, (await runtime.ReadSubjectAsync(context, "status", "missing")).Kind);
            Assert.Equal(ApiResultKind.Forbidden, (await runtime.ReadCollectionAsync(context, "list")).Kind);
            await Execute($"{remove}; {insert}");
            // Hold both reads between their first and second membership observations.
            foreach (var collection in new[] { false, true })
            {
                await using var barrier = await db.OpenConnectionAsync();
                await using var held = await barrier.BeginTransactionAsync();
                await using var block = new NpgsqlCommand($"LOCK TABLE {orders} IN ACCESS EXCLUSIVE MODE", barrier);
                await block.ExecuteNonQueryAsync();
                var read = collection ? runtime.ReadCollectionAsync(context, "list")
                    : runtime.ReadSubjectAsync(context, "status", "one");
                await WaitForLock(db, barrier.ProcessID);
                await Execute(remove);
                await Execute(insert);
                await held.CommitAsync();
                Assert.Equal((ApiResultKind.Forbidden, (object?)null), await read);
            }
            Assert.NotEqual(initial.Revision, (await directory.FindAsync(actor, site, default))!.Revision);
        }
        finally
        {
            await Execute($"{remove}; DROP TABLE IF EXISTS {orders}");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task AdmissionRechecksMembershipAndLocksItThroughTheLastWrite()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "admission_orders_" + Guid.NewGuid().ToString("N");
        var access = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"), new PostgresMembershipDirectory(db));
        var runtime = Group().Build().BindAtomic(new ShopStorage(orders).Mappings.Bind(db, "shop").ForServices(), Scope, access);
        var context = OperationContext.Create().WithIdentityContext(Identity("write"));
        async Task<ApiResultKind> Confirm() => (await runtime.ExecuteProcessAsync(context, "confirm",
            new(new("instance"), new("attempt")), ObservationValue.FromString("one"))).Kind;
        await using var admin = await db.OpenConnectionAsync();
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, admin);
            await command.ExecuteNonQueryAsync();
        }
        const string who = "actor='alice' AND scope_kind='tenant' AND scope_id='local'";
        const string revoke = "UPDATE cohesive_identity.membership SET capabilities='{read}' WHERE " + who;
        await Execute(PostgresMembershipDirectory.SchemaSql);
        try
        {
            await Execute($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('one','local',false,0);
                INSERT INTO cohesive_identity.membership(actor,scope_kind,scope_id,capabilities) VALUES ('alice','tenant','local',ARRAY['write']);
                """);
            await using (var removal = await admin.BeginTransactionAsync())
            {
                await Execute(revoke);
                var attempt = Confirm();
                await WaitForLock(db, admin.ProcessID);
                await removal.CommitAsync();
                Assert.Equal(ApiResultKind.Forbidden, await attempt);
            }
            await using (var check = db.CreateCommand($"SELECT reserved FROM {orders}"))
                Assert.False((bool)(await check.ExecuteScalarAsync())!);
            await Execute("UPDATE cohesive_identity.membership SET capabilities='{write}' WHERE " + who);
            await using (var hold = await admin.BeginTransactionAsync())
            {
                await Execute($"SELECT * FROM {orders} FOR UPDATE");
                var attempt = Confirm();
                await WaitForLock(db, admin.ProcessID);
                await using var editor = await db.OpenConnectionAsync();
                await using var change = new NpgsqlCommand(revoke, editor);
                var edit = change.ExecuteNonQueryAsync();
                await WaitForLock(db, editor.ProcessID, waiting: true);
                await hold.CommitAsync();
                Assert.Equal(ApiResultKind.Success, await attempt);
                Assert.Equal(1, await edit);
                Assert.Equal(ApiResultKind.Forbidden, await Confirm());
            }
        }
        finally
        {
            await Execute($"DELETE FROM cohesive_identity.membership WHERE {who}; DROP TABLE IF EXISTS {orders}");
        }
    }
}
