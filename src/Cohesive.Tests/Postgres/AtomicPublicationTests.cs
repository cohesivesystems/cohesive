using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Cohesive.Processes.Authoring;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Storage;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal sealed partial class ReactionCommands
{
    void Declare()
    {
        Process.Atomic<string, bool>("Receive", async (process, id) =>
        {
            var row = await process.PointRead(Orders, id);
            if (row.Entity == null) return false;
            if (row.Entity.Reserved) return true;
            var confirmed = await process.Transition(Confirm, id);
            return confirmed;
        }, id: "shop/receive");
    }
}

public sealed partial class AtomicPublicationTests
{
    public record StockChanged(int Before, int After);

    static readonly TransitionChange<Stock, Unit, bool, StockChanged> Change = Reserve.WhenChanged(
        s => s.Units, Stocks.Event<StockChanged>(), (a, b) => new StockChanged(a.Units, b.Units));

    static PostgresPersistenceBindings Bindings(string schema, PostgresSchemaInitialization mode) =>
        PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table(schema, "stock")
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(Orders, PostgresEntityRepositoryMapping.For(Orders).Table(schema, "orders")
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
            b.PublishChanges(Stocks, Change, "local", mode);
        });

    static PreparedAtomicProcess<string, bool> Prepare(PostgresPersistenceRegistration storage, string partition = "local") =>
        storage.PrepareAtomic(new ReservationCommands().ReserveAndConfirm, new("shop", partition),
            (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5));

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task EventStartsAtomicProcessWithOriginalRoutingAfterReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var context = OperationContext.Create(cancellationToken: ct);
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "reaction_" + Guid.NewGuid().ToString("N");
        async Task Sql(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await Sql($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.stock(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            CREATE TABLE {schema}.orders(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            INSERT INTO {schema}.stock VALUES ('sku','local',4,0);
            INSERT INTO {schema}.orders VALUES ('one','local',false,0), ('two','local',false,0),
                ('new','local',false,0), ('past','local',false,0);
            """);
        try
        {
            var storage = await Bindings(schema, PostgresSchemaInitialization.CreateIfMissing).BindAsync(db, "shop");
            var store = storage.Publications(Change);
            var producer = Prepare(storage);
            var commands = new ReactionCommands();
            var source = Change.Subscribe("reaction").Where(x => x.After > 0);
            var target = storage.PrepareAtomic(commands.Receive, new("shop", "local"),
                (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5));
            Assert.Throws<ArgumentException>(() => source.After(new("past")).Start(commands.Receive, (e, _) => e.Value));
            var simple = source.Start(commands.Receive, (e, _) => e.Value);
            await using var bad = new ServiceCollection().AddPostgresProcessSubscription(simple, _ => store, _ => producer)
                .BuildServiceProvider();
            Assert.Throws<ArgumentException>(() => bad.GetRequiredService<IHostedService>());
            async Task Run(string route, TaskCompletionSource<EmissionId> called, Func<Task> work)
            {
                var reaction = source.Start(commands.Receive, route, (id, _, configured) =>
                {
                    called.TrySetResult(id);
                    return configured;
                });
                await using var host = new ServiceCollection()
                    .AddPostgresProcessSubscription(reaction, _ => store, _ => target).BuildServiceProvider();
                var worker = host.GetRequiredService<IHostedService>();
                await worker.StartAsync(ct);
                try { await work(); }
                finally { await worker.StopAsync(ct); }
            }
            async Task Wait(string id)
            {
                await using var check = db.CreateCommand($"SELECT reserved FROM {schema}.orders WHERE id=$1");
                check.Parameters.AddWithValue(id);
                while (!Equals(await check.ExecuteScalarAsync(ct), true)) await Task.Delay(20, ct);
            }
            Assert.True((await producer.ExecuteAsync(context, "past")).RequireResult());
            var first = new TaskCompletionSource<EmissionId>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Run("old", first, async () =>
            {
                Assert.True((await producer.ExecuteAsync(context, "one")).RequireResult());
                await first.Task.WaitAsync(ct);
                // Missing target returns false. It must remain eligible on a different host.
                await Task.Delay(200, ct);
            });
            await Sql($"INSERT INTO {schema}.orders VALUES ('old','local',false,0)");
            var second = new TaskCompletionSource<EmissionId>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Run("new", second, async () =>
            {
                Assert.Equal(await first.Task, await second.Task.WaitAsync(ct));
                await Wait("old");
                Assert.True((await producer.ExecuteAsync(context, "two")).RequireResult());
                await Wait("new");
                while ((await store.ReadPolicyVersionsAsync("reaction", ct)).Length != 1) await Task.Delay(20, ct);
            });
            var retained = Assert.Single(await store.ReadPolicyVersionsAsync("reaction", ct));
            Assert.Equal(2, retained.Revision);
            Assert.Equal(2, retained.After);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PreviewRollbackRetryAndRestartShareTheSameFact()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "change_" + Guid.NewGuid().ToString("N");
        async Task Execute(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync();
        }

        await Execute($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.stock(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            CREATE TABLE {schema}.orders(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            INSERT INTO {schema}.stock VALUES ('sku','local',3,0);
            INSERT INTO {schema}.orders VALUES ('already','local',true,0), ('one','local',false,0), ('two','local',false,0);
            """);
        try
        {
            var bindings = Bindings(schema, PostgresSchemaInitialization.CreateIfMissing);
            Assert.Throws<InvalidOperationException>(() => bindings.Bind(db, "shop"));
            var storage = await bindings.BindAsync(db, "shop");
            Assert.Throws<ArgumentException>(() => Prepare(storage, "wrong"));
            Assert.Throws<NotSupportedException>(() => storage.PrepareTransition(Stocks, Reserve));
            var command = Prepare(storage);
            var store = storage.Publications(Change);
            var subscription = Change.Subscribe("consumer").WhereEquals(e => e.Before, 3);
            var (result, proposed) = Change.Execute(new("sku", "local", 3), default, new("preview"));
            Assert.Empty(result.Decision.Emissions);
            Assert.True(subscription.MatchesPreview(proposed));
            Assert.Empty(await store.Repository.ReadOutbox(OperationContext.Create()));

            // The first update succeeds, but the second participant refuses the order.
            Assert.True((await command.ExecuteAsync(OperationContext.Create(), "already")).IsTransitionRejected);
            await using var units = db.CreateCommand($"SELECT units FROM {schema}.stock");
            Assert.Equal(3, await units.ExecuteScalarAsync());
            Assert.Empty(await store.Repository.ReadOutbox(OperationContext.Create()));

            // Fail the outbox insert after both writes have succeeded.
            await using var find = db.CreateCommand($"SELECT tablename FROM pg_tables WHERE schemaname='{schema}' AND tablename LIKE '%_emissions'");
            var emissions = Assert.IsType<string>(await find.ExecuteScalarAsync());
            await Execute($"ALTER TABLE {schema}.{emissions} ADD CONSTRAINT block CHECK (false)");
            var failure = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(async () =>
                await command.ExecuteAsync(OperationContext.Create(), "one"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
            Assert.Empty(await store.Repository.ReadOutbox(OperationContext.Create()));
            Assert.Equal(3, await units.ExecuteScalarAsync());
            await Execute($"ALTER TABLE {schema}.{emissions} DROP CONSTRAINT block");

            Assert.True((await command.ExecuteAsync(OperationContext.Create(), "one")).RequireResult());
            var row = Assert.Single(await store.Repository.ReadOutbox(OperationContext.Create()));
            var original = Assert.Single(row.Commit.Envelopes);
            Assert.True(subscription.TryRead(original, out var committed));
            Assert.Equal(proposed!.Fact, committed);
            Assert.Equal(new StockChanged(3, 2), committed);
            Assert.Equal(Reserve.Reference, Assert.IsType<TransitionInteractionOrigin>(original.Context.Origin).Definition);
            Assert.Equal(1, row.Commit.Entity.Entity.Version);

            var reopened = await Bindings(schema, PostgresSchemaInitialization.ValidateOnly).BindAsync(db, "shop");
            var retry = Prepare(reopened);
            Assert.True((await retry.ExecuteAsync(OperationContext.Create(), "one")).IsTransitionRejected);
            Assert.True((await retry.ExecuteAsync(OperationContext.Create(), "two")).RequireResult());
            var retained = reopened.Publications(Change);
            var filtered = new List<(EmissionId Id, StockChanged Fact)>();
            await foreach (var rowEvent in retained.ReadHistoryAsync(subscription)) filtered.Add(rowEvent);
            Assert.Equal((original.Context.EmissionId, committed), Assert.Single(filtered));
            var history = new List<(EmissionId Id, StockChanged Fact)>();
            await foreach (var rowEvent in retained.ReadHistoryAsync(Change.Event)) history.Add(rowEvent);
            Assert.Equal(2, history.Count);
            Assert.Equal(new StockChanged(2, 1), history[1].Fact);
            Assert.NotEqual(history[0].Id, history[1].Id);
            Assert.Equal(1, await units.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"DROP SCHEMA {schema} CASCADE");
        }
    }
}
