using Cohesive.Adapters.Postgres;
using Cohesive.Storage;
using Cohesive.Tests.Postgres;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class EntityEventTests
{
    public sealed record Item(string Id, string Tenant, int Units, string Note);
    public sealed record Delta(int Amount);
    public sealed record StockAdded(int Units);
    static readonly DomainEntity<Item> Entity = new DomainModelBuilder().Entity<Item>("test/item");
    static readonly OperationContext Context = OperationContext.Create();
    static readonly Transition<Item, Delta, bool> Adjust = Entity.Transition<Delta, bool>(
        new("stock/adjust"), new("1"), t => t.Requires((s, d) => d.Amount > 0, (_, _) => false)
            .Set(s => s.Units, (s, d) => s.Units + d.Amount).Return(true));
    static readonly Transition<Item, StockAdded, bool> Added = Entity.Transition<StockAdded, bool>(
        new("stock/added"), new("1"), t => t.Set(s => s.Units, (s, e) => s.Units + e.Units).Return(true));

    [Fact]
    public void ParameterlessCommandCanSelectFromPriorState()
    {
        var clear = Entity.Transition<bool>(new("stock/clear"), new("1"), t => t.Set(x => x.Units, 0).Return(true));
        var mapped = EntityRuntime.For(Entity).EventSourced().Record(clear, (s, _) => new StockAdded(0 - s.Units), Added);
        Assert.Equal(Added.Reference, Assert.Single(mapped.Events!.Reducers));
    }

    [Fact]
    public void RegistrationRequiresOnePureEvolutionPerCommand()
    {
        var runtime = EntityRuntime.For(Entity).EventSourced();
        Assert.Throws<ArgumentException>(() => runtime.Record(Adjust, (_, input) => input, Adjust));
        Assert.Throws<InvalidOperationException>(() => runtime.Recoverable());
        var mapped = runtime.Record(Adjust, (_, d) => new StockAdded(d.Amount), Added);
        Assert.Empty(runtime.Events!.Reducers);
        Assert.Equal(Added.Reference, Assert.Single(mapped.Events!.Reducers));
        Assert.Throws<ArgumentException>(() => mapped.Record(Adjust, (_, d) => new StockAdded(d.Amount), Added));
        Assert.Throws<NotSupportedException>(() => new InMemoryEntityOutboxRepository(mapped, EntityPartitionKeyPolicy.FromField("Tenant")));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ChangesAreAuthoritative() => Verify(false);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task FactsAreAuthoritative() => Verify(true);

    static async Task Verify(bool facts)
    {
        var runtime = EntityRuntime.For(Entity).EventSourced().Audit(a => a.Field(x => x.Units, "Stock"));
        if (facts) runtime = runtime.Record(Adjust, (_, d) => new StockAdded(d.Amount), Added);
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "item_" + Guid.NewGuid().ToString("N");
        var mapping = PostgresEntityRepositoryMapping.For(Entity).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "units").Column(x => x.Note, "note").Build();
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(runtime, mapping));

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
            var adjust = storage.PrepareTransition(Entity, Adjust);
            var repository = storage.Repository(Entity);
            async Task<Item?> Read() => await repository.TryGetEntity<Item>(Context, "x", new(partitionKey: "a"));
            Task Change(int amount, bool abort = false) => storage.InTransactionAsync(async tx =>
            {
                var result = await adjust.ApplyAsync(tx, Context, "a", "x", new(amount), new("adjust"));
                if (abort) throw new OperationCanceledException("injected");
                return true;
            });
            var before = (await repository.TryGet(Context, "x", new(partitionKey: "a")))!;
            await Assert.ThrowsAsync<OperationCanceledException>(() => Change(99, true));
            Assert.Equal(5, (await Read())!.Units);
            if (facts)
            {
                var invalid = EntityRuntime.For(Entity).EventSourced().Record(Adjust, (_, d) => new StockAdded(d.Amount + 1), Added);
                var wrong = await PostgresPersistenceBindings.Define(new("local"), b => b.Entity(invalid, mapping)).BindAsync(db, "test");
                var operation = wrong.PrepareTransition(Entity, Adjust);
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.InTransactionAsync(async tx =>
                {
                    await operation.ApplyAsync(tx, Context, "a", "x", new(1), new("bad"));
                    return true;
                }));
                Assert.Contains("does not reproduce", error.Message);
            }
            await Change(1);
            await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() =>
                repository.Upsert(Context, new EntityWriteRequest(before.Entity, before.ConcurrencyToken)));
            await Change(2);
            Assert.Equal(8, (await Read())!.Units);
            Assert.Equal(2, (await storage.Audit(Entity).ReadAsync("a", "x"))!.Changes.Count);
            await using var bodies = db.CreateCommand($"SELECT convert_from(body,'UTF8') FROM {table}__events WHERE position=2");
            var text = Assert.IsType<string>(await bodies.ExecuteScalarAsync());
            Assert.DoesNotContain("secret", text);
            Assert.Equal(facts, text.Contains("stock/added", StringComparison.Ordinal));
            await Assert.ThrowsAsync<PostgresException>(() => Execute($"UPDATE {table} SET units=99"));
            await Assert.ThrowsAsync<PostgresException>(() => Execute($"DELETE FROM {table}__events"));
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table}; COMMIT");
            Assert.Equal(8, (await Read())!.Units);
            var recovery = storage.Recovery(Entity);
            Assert.Equal(1, await recovery.RestoreAsync("a", ["x"]));
            Assert.Equal(0, await recovery.RestoreAsync("a", ["x"]));
            Assert.Equal(2, (await storage.Audit(Entity).ReadAsync("a", "x"))!.Changes.Count);
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table}__events WHERE position=2; COMMIT");
            await Assert.ThrowsAsync<EntityStreamIntegrityException>(() => Read());
            await Assert.ThrowsAsync<EntityStreamIntegrityException>(() => recovery.RestoreAsync("a", ["x"]));
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {table}, {table}__audit, {table}__events; DROP FUNCTION IF EXISTS {table}__audit(), {table}__events()");
        }
    }
}
