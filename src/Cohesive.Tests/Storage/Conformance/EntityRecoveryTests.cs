using Cohesive.Adapters.Cosmos;
using Cohesive.Adapters.Postgres;
using Cohesive.Storage;
using Cohesive.Tests.Postgres;
using Cohesive.Transitions.Authoring;
using Microsoft.Azure.Cosmos;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class EntityRecoveryTests
{
    public sealed record Item(string Id, string Tenant, int Units, string Note);
    public sealed record Delta(int Amount);

    static readonly DomainEntity<Item> Entity = new DomainModelBuilder().Entity<Item>("test/item");
    static readonly EntityRuntime<Item> Runtime = EntityRuntime.For(Entity).Recoverable()
        .Audit(a => a.Field(x => x.Units, "Stock"));
    static readonly OperationContext Context = OperationContext.Create();
    static readonly Item Original = new("x", "a", 5, "secret");
    static readonly EntityPartitionKeyPolicy Placement = EntityPartitionKeyPolicy.FromField(nameof(Item.Tenant));

    [Fact]
    public void RecoveryIsAnExplicitDurableRequirement()
    {
        var plain = EntityRuntime.For(Entity).Audit(a => a.Field(x => x.Units));
        Assert.False(plain.RequiresRecovery);
        Assert.True(Runtime.RequiresRecovery);
        Assert.Same(plain.AuditPolicy, plain.Recoverable().AuditPolicy);
        Assert.Throws<NotSupportedException>(() => new InMemoryEntityOutboxRepository(Runtime, Placement));
    }

    static async Task Verify(IEntityRepository writer, IEntityRecovery recovery, IEntityAuditReader audit,
        Func<bool, Task> adjust, Func<Task> lose, Func<Task> gap)
    {
        async Task<Item?> Read(string partition = "a") =>
            await writer.TryGetEntity<Item>(Context, "x", new(partitionKey: partition));

        await writer.Upsert(Context, Original with { Tenant = "b", Units = 77 });
        await writer.Upsert(Context, Original with { Note = "private edit" });
        await adjust(true);
        Assert.Equal(5, (await Read())!.Units);
        await adjust(false);
        var changed = Original with { Units = 6, Note = "private edit" };
        Assert.Equal(changed, await Read());
        await Assert.ThrowsAsync<ArgumentException>(() => recovery.RestoreAsync("a", ["x", "x"]));
        await lose();
        Assert.Null(await Read());
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RestoreAsync("a", ["x", "absent"]));
        Assert.Null(await Read());
        Assert.Equal(1, await recovery.RestoreAsync("a", ["x"]));
        Assert.Equal(changed, await Read());
        Assert.Equal(77, (await Read("b"))!.Units);
        var token = (await writer.TryGet(Context, "x", new(partitionKey: "a")))!.ConcurrencyToken;
        Assert.Equal(0, await recovery.RestoreAsync("a", ["x"]));
        Assert.Equal(token, (await writer.TryGet(Context, "x", new(partitionKey: "a")))!.ConcurrencyToken);
        Assert.Equal("Stock 5 → 6", Assert.Single((await audit.ReadAsync("a", "x"))!.Changes).Summary);
        await writer.Upsert(Context, changed with { Units = 7 }, token);
        Assert.Equal(2, (await audit.ReadAsync("a", "x"))!.Changes.Count);
        await lose();
        await gap();
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RestoreAsync("a", ["x"]));
        Assert.Null(await Read());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LocalTransitionsAndAuditShareRecoveryTransaction()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "item_" + Guid.NewGuid().ToString("N");
        var mapping = PostgresEntityRepositoryMapping.For(Entity).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "units").Column(x => x.Note, "note").Build();
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(Runtime, mapping));

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        await Execute($"""
            CREATE TABLE {table}(id text, tenant text, units integer NOT NULL, note text NOT NULL,
                observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            INSERT INTO {table} VALUES ('x','a',5,'secret',1)
            """);
        try
        {
            await bindings.BindAsync(db, "test");
            var storage = await bindings.BindAsync(db, "test");
            var adjust = storage.PrepareTransition(Entity, Entity.Transition<Delta, bool>(new("test/adjust"), new("1"),
                t => t.Set(s => s.Units, (s, d) => s.Units + d.Amount).Return(true)));
            async Task Change(bool abort)
            {
                var task = storage.InTransactionAsync(async tx =>
                {
                    var result = await adjust.ApplyAsync(tx, Context, "a", "x", new(1), new("adjust"));
                    Assert.Equal(6, result!.State.Units);
                    if (abort) throw new OperationCanceledException("injected");
                    return true;
                });
                if (abort) await Assert.ThrowsAsync<OperationCanceledException>(() => task);
                else await task;
            }
            var immutable = await Assert.ThrowsAsync<PostgresException>(() => Execute($"DELETE FROM {table}__recovery"));
            Assert.Contains("append-only", immutable.MessageText);
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; UPDATE {table} SET units=100; COMMIT");
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.Recovery(Entity).RestoreAsync("a", ["x"]));
            var stale = await Assert.ThrowsAsync<PostgresException>(() => Execute($"UPDATE {table} SET units=101"));
            Assert.Contains("Stale entity projection", stale.MessageText);
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; UPDATE {table} SET units=5; COMMIT");
            await Verify(storage.Repository(Entity), storage.Recovery(Entity), storage.Audit(Entity), Change,
                () => Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table} WHERE tenant='a'; COMMIT"),
                () => Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table}__recovery WHERE scope='a' AND position=2; COMMIT"));
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {table}, {table}__audit, {table}__recovery; DROP FUNCTION IF EXISTS {table}__audit(), {table}__recovery()");
        }
    }

    [CosmosRepositoryConformanceTests.CosmosTheory]
    [InlineData(102)]
    public Task ResumePartitionEnrollmentAcrossPages(int count) =>
        CosmosRepositoryConformanceTests.WithContainer(async container =>
        {
            var old = new CosmosEntityOutboxRepository(Entity.Definition, container, partitionKeyPolicy: Placement);
            for (var i = 0; i < count; i++)
                await old.Upsert(Context, Original with { Id = $"item-{i}" });
            var repo = new CosmosEntityOutboxRepository(Runtime, container, Placement);
            Assert.True(await repo.EnrollRecoveryAsync("a", "item-0"));
            Assert.Equal(count - 1, await repo.EnrollRecoveryPartitionAsync("a"));
            Assert.Equal(0, await repo.EnrollRecoveryPartitionAsync("a"));
            Assert.Equal(0, await repo.Recovery.RestoreAsync("a", ["item-0", $"item-{count - 1}"]));
        });

    [CosmosRepositoryConformanceTests.CosmosTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EnrolledBatchAndAuditShareRecoveryStream(bool existing) =>
        CosmosRepositoryConformanceTests.WithContainer(async container =>
        {
            var repo = new CosmosEntityOutboxRepository(Runtime, container, Placement);
            if (existing)
            {
                await new CosmosEntityOutboxRepository(Entity.Definition, container, partitionKeyPolicy: Placement)
                    .Upsert(Context, Original);
                await Assert.ThrowsAsync<InvalidOperationException>(() => repo.Upsert(Context, Original));
                Assert.Equal(0, await repo.EnrollRecoveryPartitionAsync("b"));
                Assert.Equal(1, await repo.EnrollRecoveryPartitionAsync("a"));
            }
            else await repo.Upsert(Context, Original);
            Assert.False(await repo.EnrollRecoveryAsync("a", "x"));
            Assert.Equal(0, await repo.EnrollRecoveryPartitionAsync("a"));
            var pk = new PartitionKey("a");
            await container.PatchItemAsync<object>("x", pk, [PatchOperation.Set("/recoveryPosition", 2)]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.Recovery.RestoreAsync("a", ["x"]));
            await container.PatchItemAsync<object>("x", pk, [PatchOperation.Set("/recoveryPosition", 1)]);
            async Task Change(bool abort)
            {
                var prior = await repo.TryGet(Context, "x", new(partitionKey: "a"));
                var batch = container.CreateTransactionalBatch(pk);
                await repo.EnlistReplaceAsync(Context, batch, new(Entity.Definition.CreateSnapshot("x",
                    Original with { Units = 6, Note = "private edit" }), prior!.ConcurrencyToken));
                if (abort) batch.CreateItem(new { id = "x", partitionKey = "a" });
                using var response = await batch.ExecuteAsync();
                Assert.Equal(!abort, response.IsSuccessStatusCode);
                if (abort) Assert.Equal(System.Net.HttpStatusCode.Conflict, response[^1].StatusCode);
            }
            async Task Gap()
            {
                using var pages = container.GetItemQueryIterator<string>(
                    "SELECT VALUE c.id FROM c WHERE IS_DEFINED(c.recoveryStream) AND c.position=2",
                    requestOptions: new QueryRequestOptions { PartitionKey = pk });
                var id = Assert.Single(await pages.ReadNextAsync());
                await container.DeleteItemAsync<object>(id, pk);
            }
            await Verify(repo, repo.Recovery, repo.Audit, Change, () => container.DeleteItemAsync<object>("x", pk), Gap);
        });
}
