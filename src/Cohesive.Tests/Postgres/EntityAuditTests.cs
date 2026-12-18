using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class EntityAuditTests
{
    public sealed record Item(string Id, string Tenant, [property: JsonPropertyName("count")] int Units, string Note);
    public sealed record Delta(int Amount);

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
            await Sql($"ALTER TABLE {table} DISABLE TRIGGER cohesive_entity_audit");
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.InstallAuditAsync(policy));
        }
        finally
        {
            await Sql($"DROP TABLE IF EXISTS {table}, {table}__audit; DROP FUNCTION IF EXISTS {table}__audit();");
        }
    }
}
