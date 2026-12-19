using System.Text.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Storage;
using Cohesive.Tests.Postgres;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class EntityHistoryTests
{
    public sealed record Stock(string Id, string Tenant, int Units, string Label, string PrivateNote);
    public sealed record UnitsAdded(int Amount);
    public sealed record Add(int Amount);
    static readonly DomainEntity<Stock> Item = new DomainModelBuilder().Entity<Stock>("history/stock");
    static readonly Transition<Stock, Add, bool> Adjust = Item.Transition<Add, bool>(
        new("stock/adjust"), new("1"), t => t.Set(s => s.Units, (s, d) => s.Units + d.Amount).Return(true));
    static readonly Transition<Stock, UnitsAdded, bool> Added = Item.Transition<UnitsAdded, bool>(
        new("stock/added"), new("1"), t => t.Set(s => s.Units, (s, e) => s.Units + e.Amount).Return(true));
    static readonly Transition<Stock, string, bool> Rename = Item.Transition<string, bool>(
        new("stock/rename"), new("1"), t => t.Set(s => s.Label, (_, value) => value).Return(true));
    static readonly EntityRuntime<Stock> Source = EntityRuntime.For(Item).EventSourced()
        .Record(Adjust, (_, d) => new UnitsAdded(d.Amount), Added);

    static EntityRuntime<Stock> Model(bool attributed) => Source.Audit(a =>
        (attributed ? a.WithAttribution() : a).Field(x => x.Units, name: "quantity").Field(x => x.Label));

    static OperationContext Actor(Guid id) => OperationContext.Create()
        .WithAuditAttribution(new("operator", "console", "stock", id));

    sealed record Step(string Name, int Amount);

    static readonly Transition<Stock, Add, bool> Take = Item.Transition<Add, bool>(
        new("stock/take"), new("1"), t => t
            .Requires((s, d) => s.Units >= d.Amount, (_, _) => false)
            .Set(s => s.Units, (s, d) => s.Units - d.Amount).Return(true));

    static HistoricalSimulation<Stock, Step> Simulation(EntityHistory<Stock> history) =>
        history.Simulation<Step>((tenant, id) => new(id, tenant, -1, "", ""), step => step.Name, maximumSteps: 3);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task SimulateFromAnAliasedHistoricalFieldWithoutWriting() => WithDatabase(async (db, _, mapping) =>
    {
        var model = Model(true);
        var storage = await Bind(db, mapping, model);
        var history = storage.History(model);
        await Change(storage, Actor(Guid.NewGuid()), "a", "x", 1);
        await Change(storage, Actor(Guid.NewGuid()), "a", "x", 10);
        var add = Simulation(history).Command("add", Adjust, step => new(step.Amount));
        var plan = add.Command("take", Take, step => new(step.Amount));
        Step[] steps = [new("add", 1), new("take", 8), new("take", 7)];
        Assert.False(add.Supports(steps[1]));
        Assert.True(plan.Supports(steps[1]));
        var traces = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => plan.RunAsync("a", "x", 1, steps)));
        foreach (var trace in traces)
        {
            Assert.Equal([7, 7, 0], trace!.Select(s => s.State.Units));
            Assert.Equal([true, false, true], trace!.Select(s => s.IsAccepted));
            Assert.All(trace!, x => Assert.Equal(("x", "a", "old", ""), (x.State.Id, x.State.Tenant, x.State.Label, x.State.PrivateNote)));
        }
        var opening = await plan.RunAsync("a", "x", 0, steps);
        Assert.Equal(6, opening![0].State.Units);
        Assert.Null(await plan.RunAsync("a", "x", 3, steps));
        Assert.Equal(16, (await history.AtRevisionAsync("a", "x", 2))!.LastChange(s => s.Units).After);
        Assert.Equal(2, (await storage.ReadEventsAsync(model.EventsOf(Added), "a")).Count);
    });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task RejectUnsupportedDependenciesAndInvalidPlans() => WithDatabase(async (db, _, mapping) =>
    {
        var model = Model(true);
        var storage = await Bind(db, mapping, model);
        var plan = Simulation(storage.History(model)).Command("add", Adjust, step => new(step.Amount));
        var hidden = Item.Transition<Add, bool>(new("stock/secret"), new("1"), t => t
            .Requires((s, _) => s.PrivateNote == "ok", (_, _) => false)
            .Set(s => s.Units, (_, d) => d.Amount).Return(true));
        var changeHidden = Item.Transition<string, bool>(new("stock/change-secret"), new("1"), t => t
            .Set(s => s.PrivateNote, (_, value) => value).Return(true));
        Assert.Throws<NotSupportedException>(() => plan.Command("secret", hidden, step => new(step.Amount)));
        Assert.Throws<NotSupportedException>(() => plan.Command("hide", changeHidden, step => step.Name));
        Assert.Throws<ArgumentException>(() => plan.Command("add", Take, step => new(step.Amount)));
        await Assert.ThrowsAsync<ArgumentException>(() => plan.RunAsync("a", "x", 0, [new("bad", 0)]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => plan.RunAsync("a", "x", 0, []));
        Step step = new("add", 1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => plan.RunAsync("a", "x", 0, [step, step, step, step]));
        await Assert.ThrowsAsync<OperationCanceledException>(() => plan.RunAsync("a", "x", 0, [step], new(true)));
    });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task EnrollWithoutRelabelingEarlierEvents() => WithDatabase(async (db, table, mapping) =>
    {
        var old = Model(false);
        var storage = await Bind(db, mapping, old);
        Assert.Throws<InvalidOperationException>(() => storage.History(old));
        var id = Guid.NewGuid();
        await Change(storage, Actor(id), "a", "x", 1);
        var model = Model(true);
        storage = await Bind(db, mapping, model);
        var history = storage.History(model);
        Assert.Null(await history.AtRevisionAsync("a", "missing", 0));
        Assert.Null(await history.AtRevisionAsync("a", "x", -1));
        Assert.Null(await history.AtRevisionAsync("a", "x", 2));
        var opening = (await history.AtRevisionAsync("a", "x", 0))!.LastChange(s => s.Units);
        Assert.Equal(0, opening.Revision);
        Assert.Equal(5, opening.After);
        Assert.Null(await opening.EventAsync(Added));
        await Assert.ThrowsAsync<ArgumentException>(() => opening.EventAsync(Adjust));
        var first = (await history.AtRevisionAsync("a", "x", 1))!;
        Assert.Throws<ArgumentException>(() => first.LastChange(s => s.PrivateNote));
        Assert.Throws<ArgumentException>(() => first.LastChange(s => s.Units + 1));
        var oldChange = first.LastChange(s => s.Units);
        Assert.Equal(6, oldChange.After);
        Assert.Null(await oldChange.EventAsync(Added));
        await Assert.ThrowsAsync<InvalidOperationException>(() => history.AtRevisionAsync("a", "x", 1, maximumSnapshots: 1));
        await using var unchanged = db.CreateCommand($"SELECT count(*) FROM {table}__events WHERE change_id IS NOT NULL");
        Assert.Equal(0L, await unchanged.ExecuteScalarAsync());
        await Change(storage, Actor(id), "a", "x", 3);
        var bound = await Bind(db, mapping, model);
        var latest = (await bound.History(model).AtRevisionAsync("a", "x", 2))!.LastChange(s => s.Units);
        Assert.Equal(3, (await latest.EventAsync(Added))!.Payload.Amount);
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => latest.EventAsync(Added, cancelled));
        Assert.Null(await oldChange.EventAsync(Added));
    });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task MatchTheFieldChangeWithinOneSubjectAndPartition() => WithDatabase(async (db, table, mapping) =>
    {
        var model = Model(true);
        var storage = await Bind(db, mapping, model);
        var id = Guid.NewGuid();
        var shared = Actor(id);
        await Change(storage, shared, "a", "y", 9);
        await Change(storage, shared, "b", "x", 8);
        await Change(storage, shared, "a", "x", 3);
        var rename = storage.PrepareTransition(Item, Rename);
        await storage.InTransactionAsync(async tx =>
        {
            await rename.ApplyAsync(tx, Actor(Guid.NewGuid()), "a", "x", "new", new("rename"));
            return true;
        });
        await Change(storage, Actor(Guid.NewGuid()), "a", "x", 7);
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ReadEventsAsync(model.EventsOf(Added), "a", 1));
        var history = storage.History(model);
        var revision = (await history.AtRevisionAsync("a", "x", 2))!;
        var change = revision.LastChange(s => s.Units);
        Assert.Equal(1, change.Revision);
        Assert.Equal(8, change.After);
        var fact = await change.EventAsync(Added);
        Assert.Equal(3, fact!.Payload.Amount);
        Assert.Equal(2, fact.Position);
        var label = revision.LastChange(s => s.Label);
        Assert.Equal("new", label.After);
        Assert.Null(await label.EventAsync(Added));
        var latest = (await history.AtRevisionAsync("a", "x", 3))!.LastChange(s => s.Units);
        Assert.Equal(7, (await latest.EventAsync(Added))!.Payload.Amount);
        var timeline = await storage.Audit(Item).ReadAsync("a", "x");
        Assert.DoesNotContain(id.ToString(), JsonSerializer.Serialize(timeline));
        Assert.DoesNotContain(id.ToString(), JsonSerializer.Serialize(fact));
        await using var metadata = db.CreateCommand($"SELECT convert_from(body, 'UTF8') FROM {table}__events WHERE scope='a' AND subject='x' AND position=2");
        var encoded = Assert.IsType<string>(await metadata.ExecuteScalarAsync());
        Assert.Contains(id.ToString(), encoded);
        Assert.DoesNotContain("operator", encoded);
    });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task RejectRollbackAmbiguityAndIndexDrift() => WithDatabase(async (db, table, mapping) =>
    {
        var model = Model(true);
        var storage = await Bind(db, mapping, model);
        var actor = Actor(Guid.NewGuid());
        var history = storage.History(model);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Change(storage, actor, "a", "x", 10, abort: true));
        Assert.Null(await history.AtRevisionAsync("a", "x", 1));
        await Change(storage, actor, "a", "x", 1);
        var change = (await history.AtRevisionAsync("a", "x", 1))!.LastChange(s => s.Units);
        Assert.Equal(1, (await change.EventAsync(Added))!.Payload.Amount);
        await Change(storage, actor, "a", "x", 2);
        await Assert.ThrowsAsync<EntityStreamIntegrityException>(() => change.EventAsync(Added));

        // Simulate a corrupt lookup pointing at another intact event without changing its digest.
        await Change(storage, Actor(Guid.NewGuid()), "a", "x", 4);
        await using var corrupt = db.CreateCommand($"""
            BEGIN; SET LOCAL session_replication_role=replica;
            UPDATE {table}__events SET change_id=CASE WHEN position=4 THEN
                (SELECT change_id FROM {table}__events WHERE scope='a' AND subject='x' AND position=2) END
              WHERE scope='a' AND subject='x';
            COMMIT;
            """);
        await corrupt.ExecuteNonQueryAsync();
        var mismatch = await Assert.ThrowsAsync<EntityStreamIntegrityException>(() => change.EventAsync(Added));
        Assert.Contains("indexed change ID", mismatch.Message);
    });

    static Task<PostgresPersistenceRegistration> Bind(NpgsqlDataSource db, PostgresEntityRepositoryMapping mapping,
        EntityRuntime<Stock> model) =>
        PostgresPersistenceBindings.Define(new("local"), b => b.Entity(model, mapping)).BindAsync(db, "test");

    static Task Change(PostgresPersistenceRegistration storage, OperationContext context, string partition,
        string id, int amount, bool abort = false) => storage.InTransactionAsync(async tx =>
    {
        var command = storage.PrepareTransition(Item, Adjust);
        await command.ApplyAsync(tx, context, partition, id, new(amount), new("add"));
        if (abort) throw new OperationCanceledException("injected");
        return true;
    });

    static async Task WithDatabase(Func<NpgsqlDataSource, string, PostgresEntityRepositoryMapping, Task> test)
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "hist_" + Guid.NewGuid().ToString("N");
        var table = schema + ".stock";
        var mapping = PostgresEntityRepositoryMapping.For(Item).Table(schema, "stock")
            .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant")
            .Column(s => s.Units, "units").Column(s => s.Label, "label").Column(s => s.PrivateNote, "note").Build();
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {table}(id text, tenant text, units integer NOT NULL, label text NOT NULL,
                note text NOT NULL, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            INSERT INTO {table} VALUES ('x','a',5,'old','private',1),('y','a',5,'old','private',1),('x','b',5,'old','private',1)
            """);
        await setup.ExecuteNonQueryAsync();
        try { await test(db, table, mapping); }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
