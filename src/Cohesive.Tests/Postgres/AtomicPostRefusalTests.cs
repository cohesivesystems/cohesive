using System.Net;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Processes.Authoring;
using Cohesive.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal sealed partial class RefusalCommands
{
    void Declare()
    {
        Process.Atomic<string, Admission>("StrictRefusal", async (process, id) =>
        {
            var first = await process.Transition(Reserve, "first");
            var second = await process.Transition(Reserve, "second");
            var last = await process.Transition(Reserve, id);
            return Admission.Accepted;
        }, id: "shop/strict-refusal");

        Process.Atomic<string, Admission>("FailedTerminal", async (process, id) =>
        {
            var first = await process.Transition(Reserve, "first");
            var second = await process.Transition(Reserve, "second");
            var applied = await process.TryTransition(Reserve, id);
            if (!applied)
                return process.Fail(Admission.Conflict);
            return Admission.Accepted;
        }, id: "shop/failed-terminal");

        Process.Atomic<string, Admission>("HandledConflict", async (process, id) =>
        {
            var first = await process.Transition(Reserve, "first");
            var second = await process.Transition(Reserve, "second");
            var applied = await process.TryTransition(Reserve, id);
            if (!applied)
                return Admission.Conflict;
            return Admission.Accepted;
        }, id: "shop/handled-conflict");
    }
}

public sealed class AtomicPostRefusalTests
{
    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task StrictRefusalAndFailedTerminalRollBackButOnlyStrictRefusalMapsToConflict()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "refusal_" + Guid.NewGuid().ToString("N");
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.TransitionReceipts(new("public", stock + "_receipts", "local"));
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
        }).Bind(db, authority: "shop");
        var commands = new RefusalCommands();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.Services.AddScoped(_ => OperationContext.Create().WithIdentityContext(
            new IdentityContext(new PrincipalRef("alice", PrincipalKind.User))));
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        var faults = new List<Exception>();
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            catch (Exception error)
            {
                faults.Add(error);
                throw;
            }
        });
        var reads = 0;
        void Map(string name, ProcessModel<string, Admission> model)
        {
            var command = storage.PrepareAtomic(model, new InteractionAuthorityScope("shop", "local"),
                (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5), receipts: AtomicReceiptPolicy.StateOnly);
            app.MapAtomicPost("/" + name + "/{id}", command, name, "1", "shop.reserve",
                (_, _) => ValueTask.FromResult(true), Admission.Missing, Admission.Conflict, "NoStock",
                "inventory", (_, _) =>
                {
                    reads++;
                    return Task.FromResult(Results.Ok());
                }, [200], Admission.Accepted);
        }
        Map("strict", commands.StrictRefusal);
        Map("failed", commands.FailedTerminal);
        Map("handled", commands.HandledConflict);
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('first','local',2,0), ('second','local',2,0), ('empty','local',0,0);
                """);
            await setup.ExecuteNonQueryAsync();
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            await using var rows = db.CreateCommand(
                $"SELECT string_agg(id || '=' || units || '/' || observation_version, ',' ORDER BY id) FROM {stock}");
            async Task Check(string route, HttpStatusCode status, string body, string persisted)
            {
                using var response = await client.PostAsync(route + "/empty", null);
                Assert.Equal(status, response.StatusCode);
                Assert.Equal(body, await response.Content.ReadAsStringAsync());
                Assert.Equal(persisted, await rows.ExecuteScalarAsync());
                Assert.Equal(0, reads);
            }

            const string conflict = """{"code":"NoStock"}""";
            const string original = "empty=0/0,first=2/0,second=2/0";
            await Check("strict", HttpStatusCode.Conflict, conflict, original);
            await Check("failed", HttpStatusCode.InternalServerError, "", original);
            var fault = Assert.IsType<InvalidOperationException>(Assert.Single(faults));
            Assert.Equal("The process ended with Failed.", fault.Message);
            await Check("handled", HttpStatusCode.Conflict, conflict, "empty=0/0,first=1/1,second=1/1");
        }
        finally
        {
            await app.StopAsync();
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {stock}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
