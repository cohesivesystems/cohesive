using Cohesive.Adapters.Cosmos;
using Cohesive.Adapters.Postgres;
using Cohesive.Execution;
using Cohesive.Storage;
using Cohesive.Tests.Postgres;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class EntityAuditConformanceTests
{
    public sealed record Stock(string Id, string Tenant, int Units, string Note);
    static readonly OperationContext Context = OperationContext.Create();
    static readonly DomainEntity<Stock> Item = new DomainModelBuilder().Entity<Stock>("test/stock");
    static readonly EntityRuntime<Stock> Runtime = EntityRuntime.For(Item)
        .Audit(a => a.Field(x => x.Units, "Stock", "quantity").WithAttribution());
    static readonly Stock Existing = new("x", "a", 5, "private");

    // Identical observations on a pre-enrollment row, a fresh partition, and a failed commit.
    static async Task Verify(IEntityRepository writer, IEntityAuditReader reader, Func<Task> abort)
    {
        Assert.Null(await reader.ReadAsync("b", "x"));
        Assert.Equal(5, (await reader.ReadAsync("a", "x"))!.Opening["quantity"].GetInt32());
        var start = await writer.Upsert(Context, Existing with { Units = 6 });
        var first = new AuditAttribution("operator-a", "console", "adjust", Guid.NewGuid());
        var second = new AuditAttribution("auto", "import", "override", Guid.NewGuid());
        await writer.Upsert(Context.WithAuditAttribution(first), Existing with { Units = 6, Note = "private edit" });
        await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() =>
            writer.Upsert(Context, Existing with { Units = 7 }, start.ConcurrencyToken));
        await writer.Upsert(Context, Existing with { Tenant = "b", Units = 9 });
        await abort();
        Assert.Equal(6, (await writer.TryGetEntity<Stock>(Context, "x", new(partitionKey: "a")))!.Units);
        await writer.Upsert(Context.WithAuditAttribution(second), Existing with { Units = 8 });
        var result = await reader.ReadAsync("a", "x");
        Assert.Single(result!.Opening);
        Assert.Equal(5, result.Opening["quantity"].GetInt32());
        Assert.Equal(["Stock 5 → 6", "Stock 6 → 8"], result.Changes.Select(c => c.Summary));
        var activity = await reader.ReadActivityAsync("a", "x");
        Assert.Null(activity![0].Attribution);
        Assert.Equal(second, activity[1].Attribution);
        var publicHistory = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.DoesNotContain(second.ChangeId.ToString(), publicHistory);
        Assert.DoesNotContain("Attribution", publicHistory);
        Assert.Null(await reader.ReadActivityAsync("missing", "x"));
        var delta = Assert.Single(result.Changes[1].Fields).Value;
        Assert.Equal(6, delta.Before.GetInt32());
        Assert.Equal(8, delta.After.GetInt32());
        var other = await reader.ReadAsync("b", "x");
        Assert.Equal(9, other!.Opening["quantity"].GetInt32());
        Assert.Empty(other.Changes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync("a", "x", 2));

        var fence = (await writer.TryGet(Context, "x", new(partitionKey: "a")))!.ConcurrencyToken;
        async Task<bool> Contend(int units, AuditAttribution actor)
        {
            try
            {
                await writer.Upsert(Context.WithAuditAttribution(actor), Existing with { Units = units }, fence);
                return true;
            }
            catch (ObservationConcurrencyConflictException) { return false; }
        }
        var winners = await Task.WhenAll(Contend(10, first), Contend(11, second));
        Assert.Single(winners, won => won);
        var changed = await reader.ReadAsync("a", "x");
        Assert.Equal(3, changed!.Changes.Count);
        Assert.Equal(winners[0] ? 10 : 11, changed.Changes.Last().Fields["quantity"].After.GetInt32());
        Assert.Equal(winners[0] ? first : second, (await reader.ReadActivityAsync("a", "x"))!.Last().Attribution);
    }

    [Fact]
    public async Task AttributionIsExplicitAndCannotBeReplaced()
    {
        var action = new AuditAttribution("driver", "console", "adjust", Guid.NewGuid());
        var context = Context.WithAuditAttribution(action);
        Assert.Null(Context.GetAuditAttribution());
        Assert.Same(action, context.GetAuditAttribution());
        Assert.Throws<InvalidOperationException>(() =>
            context.WithAuditAttribution(new("other", "console", "adjust", action.ChangeId)));
        Assert.Throws<ArgumentException>(() => new AuditAttribution("", "api", "adjust", Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => new AuditAttribution("person", "api", "adjust", Guid.Empty));
        var repo = new InMemoryEntityOutboxRepository(EntityRuntime.For(Item).Audit(a => a.Field(x => x.Units)),
            EntityPartitionKeyPolicy.FromField(nameof(Stock.Tenant)));
        await repo.Upsert(context, Existing);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.Audit.ReadActivityAsync("a", "x"));
    }

    [Fact]
    public void RuntimeRequiresOnePolicyOnTheExactEntity()
    {
        var plain = EntityRuntime.For(Item);
        var foreign = new DomainModelBuilder().Entity<Stock>("test/stock");
        var active = plain.Audit(a => a.Field(x => x.Units));
        Assert.Null(plain.AuditPolicy);
        Assert.Single(active.AuditPolicy!.Fields);
        Assert.Throws<InvalidOperationException>(() => active.Audit(a => a.Field(x => x.Note)));
        Assert.Throws<ArgumentException>(() => plain.Audit(a => a));
        Assert.Throws<ArgumentException>(() => plain.Audit(_ => EntityAudit.For(foreign).Field(x => x.Units)));
        var placement = EntityPartitionKeyPolicy.FromField(nameof(Stock.Tenant));
        var unconfigured = new InMemoryEntityOutboxRepository(plain, placement);
        Assert.Throws<InvalidOperationException>(() => unconfigured.Audit);
        var direct = plain.Audit(a => a.Field(x => x.Units).RequireAllWriters());
        Assert.Throws<NotSupportedException>(() => new InMemoryEntityOutboxRepository(direct, placement));
    }

    [Fact]
    public async Task Memory()
    {
        var repo = new InMemoryEntityOutboxRepository(Runtime, EntityPartitionKeyPolicy.FromField(nameof(Stock.Tenant)));
        await repo.Upsert(Context, Existing);
        Assert.Same(Runtime.AuditPolicy, repo.Audit.Policy);
        await Verify(repo, repo.Audit, async () =>
        {
            var stale = new EntityConcurrencyToken("stale");
            await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() =>
                repo.Upsert(Context, Existing with { Units = 99 }, stale));
        });
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Postgres()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "stock_" + Guid.NewGuid().ToString("N");
        var mapping = PostgresEntityRepositoryMapping.For(Item).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "units").Column(x => x.Note, "note").Build();
        var plain = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(Item, mapping)).Bind(db, "test");
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(Runtime, mapping));
        Assert.Throws<InvalidOperationException>(() => bindings.Bind(db, "test"));
        Assert.Throws<InvalidOperationException>(() => plain.Audit(Item));
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text, tenant text, units integer NOT NULL, note text NOT NULL,
                observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            await plain.Repository(Item).Upsert(Context, Existing);
            var storage = await bindings.BindAsync(db, "test");
            var repo = storage.Repository(Item);
            var reader = storage.Audit(Item);
            Assert.Same(Runtime.AuditPolicy, reader.Policy);
            Assert.Throws<ArgumentException>(() => storage.Audit(new DomainModelBuilder().Entity<Stock>("test/stock")));
            Assert.Equal(AuditWriterCoverage.AllWriters, reader.Coverage);
            await Verify(repo, reader, async () =>
            {
                await using var sql = db.CreateCommand($"BEGIN; UPDATE {table} SET units=99 WHERE tenant='a'; ROLLBACK");
                await sql.ExecuteNonQueryAsync();
            });
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}, {table}__audit; DROP FUNCTION IF EXISTS {table}__audit();");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [CosmosRepositoryConformanceTests.CosmosTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Cosmos(bool editBeforeFirstRead) => CosmosRepositoryConformanceTests.WithContainer(async container =>
    {
        const string scope = "a";
        var placement = EntityPartitionKeyPolicy.FromField(nameof(Stock.Tenant));
        var original = new CosmosEntityOutboxRepository(Item.Definition, container, partitionKeyPolicy: placement);
        await original.Upsert(Context, Existing);
        var direct = EntityRuntime.For(Item).Audit(a => a.Field(x => x.Units).RequireAllWriters());
        Assert.Throws<NotSupportedException>(() => new CosmosEntityOutboxRepository(direct, container, placement));
        var repo = new CosmosEntityOutboxRepository(Runtime, container, placement);
        Assert.Same(Runtime.AuditPolicy, repo.Audit.Policy);
        if (editBeforeFirstRead) await repo.Upsert(Context, Existing with { Units = 6 });
        Assert.Equal(AuditWriterCoverage.Repository, repo.Audit.Coverage);
        await Verify(repo, repo.Audit, async () =>
        {
            var prior = await repo.TryGet(Context, "x", new(partitionKey: scope));
            var batch = container.CreateTransactionalBatch(new(scope));
            await repo.EnlistReplaceAsync(Context, batch, new(Item.Definition.CreateSnapshot("x",
                Existing with { Units = 99 }), prior!.ConcurrencyToken));
            batch.CreateItem(new { id = "x", partitionKey = scope });
            using var result = await batch.ExecuteAsync();
            Assert.Equal(System.Net.HttpStatusCode.Conflict, result.StatusCode);
        });
        var policy = EntityAudit.For(Item).Field(x => x.Units, "Stock", "quantity");
        var rebound = original.WithAudit(policy.Format(" to ", ", "));
        Assert.Equal("Stock 6 to 8", (await rebound.Audit.ReadAsync(scope, "x"))!.Changes[1].Summary);
        var drift = original.WithAudit(policy.Field(x => x.Note));
        await Assert.ThrowsAsync<InvalidOperationException>(() => drift.Audit.ReadAsync(scope, "x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => drift.Upsert(Context, Existing));

        using var stored = container.GetItemQueryIterator<System.Text.Json.JsonElement>(
            "SELECT * FROM c WHERE c.documentKind = 'entity-audit-v1'");
        var count = 0;
        while (stored.HasMoreResults)
        {
            foreach (var doc in await stored.ReadNextAsync())
            {
                Assert.Equal(1, doc.GetProperty("envelope").GetArrayLength());
                Assert.DoesNotContain("private", doc.GetRawText());
                count++;
            }
        }
        Assert.Equal(5, count);
    });
}
