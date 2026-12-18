using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class EntityAuditTests
{
    public sealed record Item(string Id, string Tenant, [property: JsonPropertyName("count")] int Units, string Note);
    public sealed record Delta(int Amount);

    public sealed record Flag(string Id, string Tenant, bool Enabled);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task RuntimeBindingRollsBackAllInstallsAndPreparedHostCanRetry()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var first = "audit_a_" + Guid.NewGuid().ToString("N");
        var last = "audit_z_" + Guid.NewGuid().ToString("N");
        var domain = new DomainModelBuilder();
        var item = domain.Entity<Item>("test/item");
        var flag = domain.Entity<Flag>("test/flag");
        var bindings = PostgresPersistenceBindings.Define(new("local"), storage =>
        {
            storage.Entity(EntityRuntime.For(item).Audit(a => a.Field(x => x.Units).RequireAllWriters()),
                PostgresEntityRepositoryMapping.For(item).Table("public", first).Identity(x => x.Id, "id")
                    .Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Column(x => x.Note, "note").Build());
            storage.Entity(EntityRuntime.For(flag).Audit(a => a.Field(x => x.Enabled)),
                PostgresEntityRepositoryMapping.For(flag).Table("public", last).Identity(x => x.Id, "id")
                    .Partition(x => x.Tenant, "tenant").Column(x => x.Enabled, "enabled").Build());
        });
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        try
        {
            await Execute($"CREATE TABLE {first}(id text, tenant text, units integer, note text, observation_version bigint)");
            var error = await Assert.ThrowsAsync<PostgresException>(() => bindings.BindAsync(db, "test"));
            Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
            await using var check = db.CreateCommand($"SELECT to_regclass('public.{first}__audit') IS NULL");
            Assert.Equal(true, await check.ExecuteScalarAsync());
            await Execute($"CREATE TABLE {last}(id text, tenant text, enabled boolean, observation_version bigint)");
            using var services = new ServiceCollection().BuildServiceProvider();
            var host = await bindings.PrepareAsync(services, db, "test");
            Assert.Equal(AuditWriterCoverage.AllWriters, host.Persistence.Audit(item).Coverage);
            await Execute($"INSERT INTO {last} VALUES ('x','a',true,0)");
            await Execute($"UPDATE {last} SET enabled=false");
            var rebound = await bindings.BindAsync(db, "test");
            Assert.True((await rebound.Audit(flag).ReadAsync("a", "x"))!.Opening["Enabled"].GetBoolean());
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {first}, {last}, {first}__audit, {last}__audit; " +
                $"DROP FUNCTION IF EXISTS {first}__audit(), {last}__audit();");
        }
    }

    [Fact]
    public void VisibilityAndRenderingSurvivePolicyRoundTrip()
    {
        var item = new DomainModelBuilder().Entity<Item>("test/item");
        var partial = EntityAudit.For(item).Field(x => x.Units, "Stock", "quantity");
        var policy = partial.Field(x => x.Note, "Description", "note").Format(" to ", ", ").Policy;
        Assert.Equal("count", Assert.Single(partial.Policy.Fields).Field);
        var restored = JsonSerializer.Deserialize<EntityAuditPolicy>(JsonSerializer.Serialize(policy))!;
        var row = JsonSerializer.SerializeToElement(new object[] { 1, "a" });
        var history = restored.Project("x", [row, row, JsonSerializer.SerializeToElement(new object[] { 2, "b" })])!;
        Assert.Equal(1, history.Opening["quantity"].GetInt32());
        var change = Assert.Single(history.Changes);
        Assert.Equal("Stock 1 to 2, Description a to b", change.Summary);
        Assert.Equal(2, change.Fields["quantity"].After.GetInt32());
        Assert.Throws<ArgumentException>(() => partial.Field(x => x.Note, name: "Quantity"));
        Assert.Throws<ArgumentException>(() => partial.Field(x => x.Units, name: "duplicate"));
        Assert.Throws<InvalidOperationException>(() => partial.Policy.Project("x", [row]));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task RepositoryAndLocalWritesShareOnePartitionedCommittedHistory()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "items_" + Guid.NewGuid().ToString("N");
        var item = new DomainModelBuilder().Entity<Item>("test/item");
        var mapping = PostgresEntityRepositoryMapping.For(item).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "units").Column(x => x.Note, "note").Build();
        var storage = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(item, mapping)).Bind(db, "test");
        var policy = EntityAudit.For(item).Field(x => x.Units, "Stock", "quantity");
        var adjust = storage.PrepareTransition(item, item.Transition<Delta, bool>(new("test/adjust"), new("1"),
            t => t.Requires((s, d) => s.Units + d.Amount >= 0, (_, _) => false)
                .Set(s => s.Units, (s, d) => s.Units + d.Amount).Return(true)));
        var context = OperationContext.Create();

        async Task Sql(string text)
        {
            await using var command = db.CreateCommand(text);
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            await Sql($"""
                CREATE TABLE {table}(id text, tenant text, units integer NOT NULL, note text NOT NULL,
                    observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('x','a',5,'private',0);
                """);
            var audit = await storage.InstallAuditAsync(policy);
            var repo = storage.Repository(item);
            await repo.Upsert(context, new Item("x", "b", 9, "private"));
            await repo.Upsert(context, new Item("x", "a", 6, "hidden"));
            Assert.Null(await audit.ReadAsync("c", "x"));
            Assert.Equal(9, (await audit.ReadAsync("b", "x"))!.Opening["quantity"].GetInt32());
            Assert.Equal("Stock 5 → 6", Assert.Single((await audit.ReadAsync("a", "x"))!.Changes).Summary);

            // A logical restore can import a writer equal to the next local transaction ID.
            // Preserve that committed row even while coalescing multiple new writes to this subject.
            await Sql($"""
                BEGIN;
                UPDATE {table} SET units=10 WHERE tenant='b';
                COMMIT;
                BEGIN;
                UPDATE {table}__audit SET writer=pg_current_xact_id()::text
                    WHERE position=(SELECT max(position) FROM {table}__audit WHERE scope='b');
                UPDATE {table} SET units=11 WHERE tenant='b';
                UPDATE {table} SET units=12 WHERE tenant='b';
                COMMIT;
                """);
            Assert.Equal(["Stock 9 → 10", "Stock 10 → 12"],
                (await audit.ReadAsync("b", "x"))!.Changes.Select(change => change.Summary));

            async Task<bool> Change(int first, int second) => await storage.InTransactionAsync(async tx =>
            {
                await adjust.ApplyAsync(tx, context, "a", "x", new(first), new("first"));
                var result = await adjust.ApplyAsync(tx, context, "a", "x", new(second), new("second"));
                if (result is not { Outcome: true }) throw new ApplicationException("Rejected");
                return true;
            });
            await Assert.ThrowsAsync<ApplicationException>(() => Change(1, -99));
            await Change(1, -1);
            await Sql($"UPDATE {table} SET note='private update' WHERE tenant='a'");
            Assert.Single((await audit.ReadAsync("a", "x"))!.Changes);
            await Change(1, 2);
            var restored = await storage.InstallAuditAsync(policy);
            var result = (await restored.ReadAsync("a", "x"))!;
            Assert.Equal(["Stock 5 → 6", "Stock 6 → 9"], result.Changes.Select(c => c.Summary));
            await using var raw = db.CreateCommand($"SELECT count(*) FROM {table}__audit WHERE jsonb_array_length(snapshot) <> 1 OR snapshot::text LIKE '%private%'");
            Assert.Equal(0L, await raw.ExecuteScalarAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => restored.ReadAsync("a", "x", 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.InstallAuditAsync(policy.Field(x => x.Note)));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.InstallAuditAsync(EntityAudit.For(item)));
            await Assert.ThrowsAsync<PostgresException>(() => Sql($"DELETE FROM {table} WHERE tenant='b'"));
            await Assert.ThrowsAsync<PostgresException>(() => Sql($"UPDATE {table} SET tenant='c' WHERE tenant='a'"));
            var activity = await storage.InstallAuditAsync(policy.WithAttribution());
            var action = new AuditAttribution("operator", "console", "adjust", Guid.NewGuid());
            context = context.WithAuditAttribution(action);
            var conflict = await Assert.ThrowsAsync<PostgresException>(() => storage.InTransactionAsync(async tx =>
            {
                await adjust.ApplyAsync(tx, context, "a", "x", new(1), new("first"));
                await adjust.ApplyAsync(tx, OperationContext.Create(), "a", "x", new(1), new("second"));
                return true;
            }));
            Assert.Contains("Conflicting audit actions", conflict.Message);
            await Change(-1, 2);
            await Sql($"UPDATE {table} SET units=11 WHERE tenant='a'");
            var rebound = await storage.InstallAuditAsync(policy.WithAttribution());
            Assert.Equal([null, null, action, null],
                (await rebound.ReadActivityAsync("a", "x"))!.Select(change => change.Attribution));
            Assert.Equal((await rebound.ReadActivityAsync("a", "x")), await activity.ReadActivityAsync("a", "x"));
            await Sql($"ALTER TABLE {table} DISABLE TRIGGER cohesive_entity_audit");
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.InstallAuditAsync(policy.WithAttribution()));
        }
        finally
        {
            await Sql($"DROP TABLE IF EXISTS {table}, {table}__audit; DROP FUNCTION IF EXISTS {table}__audit();");
        }
    }
}
