using Cohesive.Adapters.Postgres;
using Cohesive.Execution;
using Cohesive.Model.Expressions;
using Cohesive.Storage;
using Cohesive.Relations.Authoring;
using Cohesive.Tests.Postgres;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class EntityEventTests
{
    public sealed record Item(string Id, string Tenant, int Units, string Note);
    public sealed record Delta(int Amount);
    public sealed record StockAdded(int Units);
    public sealed record AddedRow(string Subject, int Units);
    static readonly DomainEntity<Item> Entity = new DomainModelBuilder().Entity<Item>("test/item");
    static readonly OperationContext Context = OperationContext.Create();
    static readonly Transition<Item, Delta, bool> Adjust = Entity.Transition<Delta, bool>(
        new("stock/adjust"), new("1"), t => t.Requires((s, d) => d.Amount > 0, (_, _) => false)
            .Set(s => s.Units, (s, d) => s.Units + d.Amount).Return(true));
    static readonly Transition<Item, StockAdded, bool> Added = Entity.Transition<StockAdded, bool>(
        new("stock/added"), new("1"), t => t.Set(s => s.Units, (s, e) => s.Units + e.Units).Return(true));

    [Fact]
    public void EventRelationBindsOnlyRegisteredFactsAndUsesUtc()
    {
        var runtime = EntityRuntime.For(Entity).EventSourced().Record(Adjust, (_, d) => new StockAdded(d.Amount), Added);
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(Adjust));
        var facts = runtime.EventsOf(Added);
        Assert.Throws<ArgumentException>(() => facts.SumByUtcDay(x => x.Units + 1));
        var sum = facts.SumByUtcDay(x => x.Units);
        var day = new DateOnly(2027, 1, 1);
        var old = new RecordedEvent<StockAdded>("a", "x", 2, null, new(int.MaxValue));
        var recent = old with { Subject = "y", OccurredAt = new DateTimeOffset(2027, 1, 2, 1, 0, 0, TimeSpan.FromHours(2)) };
        Assert.Throws<InvalidOperationException>(() => sum.Evaluate([old], "a"));
        Assert.Equal([new DailyEventTotal(day, 2L * int.MaxValue)],
            sum.Evaluate([old, recent, old with { Partition = "b" }], "a", day));
        Assert.Throws<ArgumentException>(() => sum.Evaluate([old, old], "a", day));
    }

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
    public Task DailySumMigratesRetainedFactsAndSurvivesRetryAndRollback()
    {
        var runtime = EntityRuntime.For(Entity).EventSourced().Record(Adjust, (_, d) => new StockAdded(d.Amount), Added);
        return VerifyDailySum(runtime, Adjust, runtime.EventsOf(Added), amount => new Delta(amount));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task TypedFactsSupportQueryAndIncrementalDailySum()
    {
        var added = Entity.Event<StockAdded>();
        var adjust = Entity.Transition<Delta, bool>(new("receive"), new("1"), t => t
            .Set(s => s.Units, (s, d) => s.Units + d.Amount)
            .Emit(added, e => e.Map(f => f.Units, d => d.Amount)).Return(true));
        var runtime = EntityRuntime.For(Entity).EventSourced().Record(adjust);
        return VerifyDailySum(runtime, adjust, runtime.EventsOf(added), amount => new Delta(amount));
    }

    public sealed record Shipment(int Shipped, int Damaged, string PrivateNote);
    public sealed record Arrival(Shipment Shipment);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ComputedFactsSupportQueryAndIncrementalDailySum()
    {
        var added = Entity.Event<StockAdded>();
        var receive = Entity.Transition<Arrival, bool>(new("unload"), new("1"), t => t
            .Set(s => s.Units, (s, c) => s.Units + (c.Shipment.Shipped - c.Shipment.Damaged))
            .Emit(added, e => e.Map(f => f.Units, c => c.Shipment.Shipped - c.Shipment.Damaged))
            .Return(true));
        var runtime = EntityRuntime.For(Entity).EventSourced().Record(receive);
        return VerifyDailySum(runtime, receive, runtime.EventsOf(added),
            amount => new Arrival(new Shipment(amount + 3, 3, "internal")));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task SharedLocalFeedsStoredFactsAndIncrementalDailySum()
    {
        var added = Entity.Event<StockAdded>();
        var receive = Entity.Transition<Arrival, bool>(new("unload"), new("1"), t =>
        {
            var units = t.Let("units", (s, c) => c.Shipment.Shipped - c.Shipment.Damaged);
            t.Set(s => s.Units, (s, c) => s.Units + units.Value)
                .Emit(added, e => e.Map(f => f.Units, units))
                .Return(true);
        });
        var runtime = EntityRuntime.For(Entity).EventSourced().Record(receive);
        return VerifyDailySum(runtime, receive, runtime.EventsOf(added),
            amount => new Arrival(new Shipment(amount + 3, 3, "internal")));
    }

    static async Task VerifyDailySum<TInput>(EntityRuntime<Item> runtime, Transition<Item, TInput, bool> producer,
        EntityEventRelation<Item, StockAdded> events, Func<int, TInput> input)
    {
        var sum = events.SumByUtcDay(x => x.Units);
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "ev_" + Guid.NewGuid().ToString("N");
        var table = schema + ".items";
        var mapping = PostgresEntityRepositoryMapping.For(Entity).Table(schema, "items")
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "units").Column(x => x.Note, "note").Build();
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(runtime, mapping));
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        await Execute($"CREATE SCHEMA {schema}");
        try
        {
            await Execute($"""
                CREATE TABLE {table}(id text, tenant text, units integer NOT NULL, note text NOT NULL,
                    observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('x','a',5,'secret',1),('x','b',5,'other',1)
                """);
            var storage = await bindings.BindAsync(db, "test");
            var adjust = storage.PrepareTransition(Entity, producer);
            Task Change(string partition, int amount, bool abort = false) => storage.InTransactionAsync(async tx =>
            {
                await adjust.ApplyAsync(tx, Context, partition, "x", input(amount), new("adjust"));
                if (abort) throw new OperationCanceledException("injected");
                return true;
            });
            await Change("a", 3);
            await Change("a", 2);
            await Execute($"ALTER TABLE {table}__events DROP COLUMN occurred_at");
            storage = await bindings.BindAsync(db, "test");
            adjust = storage.PrepareTransition(Entity, producer);
            var old = await storage.ReadEventsAsync(events, "a");
            Assert.Equal([3, 2], old.Select(e => e.Payload.Units));
            Assert.All(old, e => Assert.Null(e.OccurredAt));
            var query = RelationQuery.Expression().Source<RecordedEvent<StockAdded>>()
                .Where(e => e.Position > 2).Select(e => new AddedRow(e.Subject, e.Payload.Units))
                .BuildArrayQuery(new("test/stock-events"), new("StockEvents"));
            Assert.Equal([new AddedRow("x", 2)], await storage.QueryEventsAsync(events, "a", query));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ReadEventsAsync(events, "a", 1));
            var day = new DateOnly(2001, 2, 3);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => storage.MaterializeAsync(sum, "daily"));
            Assert.Contains("undated", failure.MessageText);
            var target = await storage.MaterializeAsync(sum, "daily", day);
            Assert.Equal([new DailyEventTotal(day, 5)], await target.ReadAsync("a"));
            Assert.Empty(await target.ReadAsync("b"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.MaterializeAsync(sum, "daily", day.AddDays(1)));
            await Execute($"ALTER TABLE {table}__events ALTER COLUMN occurred_at SET DEFAULT TIMESTAMPTZ '2027-02-03 23:59:59-04'");
            await Change("a", 7);
            await Change("b", 1);
            await Assert.ThrowsAsync<OperationCanceledException>(() => Change("a", 100, abort: true));
            var next = new DateOnly(2027, 2, 4);
            DailyEventTotal[] expected = [new(day, 5), new(next, 7)];
            Assert.Equal(expected, await target.ReadAsync("a"));
            Assert.Equal([new DailyEventTotal(next, 1)], await target.ReadAsync("b"));
            Assert.Equal(expected, sum.Evaluate(await storage.ReadEventsAsync(events, "a"), "a", day));
            await Assert.ThrowsAsync<InvalidOperationException>(() => target.ReadAsync("a", 1));
            await target.CatchUpAsync();
            await target.RebuildAsync();
            Assert.Equal(expected, await target.ReadAsync("a"));
            // An interrupted rebuild must never expose partial totals. The live trigger
            // continues to count appends and the next bind resumes the missing prefix.
            await Execute($"""
                CREATE FUNCTION {schema}.abort_scan() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'interrupted backfill'; END; $$;
                CREATE TRIGGER abort_scan BEFORE INSERT ON {schema}.daily__applied
                    FOR EACH ROW WHEN (pg_trigger_depth() = 0) EXECUTE FUNCTION {schema}.abort_scan()
                """);
            var interrupted = await Assert.ThrowsAsync<PostgresException>(() => target.RebuildAsync());
            Assert.Contains("interrupted backfill", interrupted.MessageText);
            await Assert.ThrowsAsync<InvalidOperationException>(() => target.ReadAsync("a"));
            await Change("b", 2);
            await Execute($"DROP TRIGGER abort_scan ON {schema}.daily__applied");
            var restart = await bindings.BindAsync(db, "test");
            var rebound = await restart.MaterializeAsync(sum, "daily", day);
            Assert.Equal(expected, await rebound.ReadAsync("a"));
            Assert.Equal([new DailyEventTotal(next, 3)], await rebound.ReadAsync("b"));
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table}__events WHERE scope='a' AND position=2; COMMIT");
            var gap = await Assert.ThrowsAsync<PostgresException>(() => rebound.RebuildAsync());
            Assert.Contains("Incomplete entity event stream", gap.MessageText);
            await Assert.ThrowsAsync<InvalidOperationException>(() => rebound.ReadAsync("b"));
        }
        finally
        {
            await Execute($"DROP SCHEMA {schema} CASCADE");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ChangesAreAuthoritative() => Verify(History.Patches);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task FactsAreAuthoritative() => Verify(History.Explicit);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task DerivedFactsAreAuthoritative() => Verify(History.Derived);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task FinalValuesAreAuthoritative() => Verify(History.Final);

    public sealed record StockReceived(int PreviousUnits, int NewUnits);

    enum History { Patches, Explicit, Derived, Final }

    static async Task Verify(History history)
    {
        var derived = history is History.Derived or History.Final;
        var runtime = EntityRuntime.For(Entity).EventSourced().Audit(a => a.Field(x => x.Units, "Stock"));
        var derivedAdjust = Entity.Transition<Delta, bool>(new("stock/receive"), new("1"), t => t
            .Set(s => s.Units, (s, d) => s.Units + d.Amount)
            .Emit(Entity.Event(new("stock/added"), new("1"))).Return(true));
        if (history == History.Final)
            derivedAdjust = Entity.Transition<Delta, bool>(new("stock/receive"), new("1"), t => t
                .Set(s => s.Units, (s, d) => s.Units + d.Amount)
                .Emit(Entity.Event<StockReceived>(new("stock/received"), new("1")), e => e
                    .Before(f => f.PreviousUnits, s => s.Units)
                    .After(f => f.NewUnits, s => s.Units)).Return(true));
        var notice = InteractionContractAuthoring.CreateDomainEvent<StockAdded>(new("notify"), new("1"));
        var withNotice = Entity.Transition<Delta, bool>(new("stock/notify"), new("1"), t => t
            .Set(s => s.Units, (s, d) => s.Units + d.Amount)
            .Emit(Entity.Event(new("stock/added"), new("1")))
            .Emit(notice, (_, d) => new StockAdded(d.Amount)).Return(true));
        if (derived) runtime = runtime.Record(derivedAdjust).Record(withNotice);
        else if (history == History.Explicit) runtime = runtime.Record(Adjust, (_, d) => new StockAdded(d.Amount), Added);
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
            Assert.Throws<NotSupportedException>(() => storage.PrepareTransition(Entity, withNotice));
            Assert.Throws<NotSupportedException>(() => storage.PrepareStateOnlyTransition(Entity, derivedAdjust));
            if (!derived)
                Assert.Throws<NotSupportedException>(() => storage.PrepareTransition(Entity, derivedAdjust));
            var adjust = storage.PrepareTransition(Entity, derived ? derivedAdjust : Adjust);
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
            if (history == History.Explicit)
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
            Assert.Equal(history is History.Explicit or History.Derived, text.Contains("stock/added", StringComparison.Ordinal));
            Assert.Equal(history == History.Final, text.Contains("stock/received", StringComparison.Ordinal));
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

    public sealed record Receipt(int Units, int Damaged);
    public sealed record Rename(int Cases);
    public sealed record Wider(long Units);
    public sealed record OptionalReceipt(int Units, string? Note);

    static Transition<Item, Delta, bool> Receive(EntityEvent<Item, StockAdded> added) =>
        Entity.Transition<Delta, bool>(new("receive"), new("1"), t => t
            .Set(s => s.Units, (s, c) => s.Units + c.Amount)
            .Emit(added, e => e.Map(x => x.Units, c => c.Amount)).Return(true));

    static Transition<Item, Receipt, bool> Receive(EntityEvent<Item, Receipt> added) =>
        Entity.Transition<Receipt, bool>(new("receive"), new("2"), t => t
            .Set(s => s.Units, (s, c) => s.Units + c.Units - c.Damaged)
            .Emit(added).Return(true));

    [Fact]
    public void RevisionChecksProtectHistoricalFieldsAndRequireDeclaredDefaults()
    {
        var old = Entity.Event<StockAdded>(new("stock/received"), new("1"));
        var current = Entity.Event<Receipt>(old.Id, new("2"));
        var producer = Receive(old);
        var runtime = EntityRuntime.For(Entity).EventSourced().Retain(producer).Record(Receive(current));
        Assert.False(runtime.Events!.RecordsEmission(producer.Reference, producer.DerivedEvent!.Contract.Reference));
        var source = runtime.EventsOf(current);
        Assert.Equal("Damaged", Assert.Single(source.CompareRevision(old).Required));
        Assert.Contains("Damaged", Assert.Throws<ArgumentException>(() => source.IncludeRevision(old)).Message);
        Assert.Throws<ArgumentException>(() => source.IncludeRevision(old, d => d.Default(x => x.Units, 1)));
        var combined = source.IncludeRevision(old, d => d.Default(x => x.Damaged, 0));
        Assert.Single(source.Revisions);
        Assert.Equal(2, combined.Revisions.Length);
        Assert.Throws<ArgumentException>(() => combined.IncludeRevision(old));
        Assert.Throws<ArgumentException>(() => source.IncludeRevision(current));
        Assert.Throws<ArgumentException>(() => source.IncludeRevision(Entity.Event<StockAdded>(old.Id, new("unknown"))));
        var unrelated = Entity.Event<StockAdded>(new("stock/unrelated"), new("1"));
        var other = Entity.Transition<Delta, bool>(new("other"), new("1"), t => t
            .Set(s => s.Units, (s, c) => s.Units + c.Amount)
            .Emit(unrelated, e => e.Map(x => x.Units, c => c.Amount)).Return(true));
        Assert.Throws<ArgumentException>(() => runtime.Record(other).EventsOf(current).IncludeRevision(unrelated));
    }

    [Fact]
    public void RevisionComparisonDistinguishesOptionalFieldsRenamesAndTypeChanges()
    {
        var old = Entity.Event<StockAdded>(new("stock/received"), new("1"));
        var next = Entity.Event<OptionalReceipt>(old.Id, new("2"));
        var renamed = Entity.Event<Rename>(old.Id, new("3"));
        var wider = Entity.Event<Wider>(old.Id, new("4"));
        var runtime = EntityRuntime.For(Entity).EventSourced().Retain(Receive(old))
            .Record(Entity.Transition<OptionalReceipt, bool>(new("receive"), new("2"), t => t
                .Set(s => s.Units, (s, c) => s.Units + c.Units).Emit(next).Return(true)))
            .Record(Entity.Transition<Rename, bool>(new("receive"), new("3"), t => t
                .Set(s => s.Units, (s, c) => s.Units + c.Cases).Emit(renamed).Return(true)))
            .Record(Entity.Transition<Wider, bool>(new("receive"), new("4"), t => t
                .Set(s => s.Units, (s, c) => s.Units + 1).Emit(wider).Return(true)));
        Assert.True(runtime.EventsOf(next).CompareRevision(old).IsCompatible);
        var prior = runtime.EventsOf(old).Definition;
        var entry = new EntityStreamEntry(2, 2, null, [], prior.Evolution,
            PortableValue.Concrete(prior.Payload, ObservationValue.FromObject(new StockAdded(3))));
        var optional = runtime.EventsOf(next).IncludeRevision(old);
        Assert.Equal(2, optional.Revisions.Length);
        Assert.True(optional.Project(entry).TryGetProperty("Units", out var units));
        Assert.Equal(3, units.GetInt64());
        Assert.Equal("Units", Assert.Single(runtime.EventsOf(renamed).CompareRevision(old).Removed));
        Assert.Equal("Units", Assert.Single(runtime.EventsOf(wider).CompareRevision(old).Changed));
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(renamed).IncludeRevision(old, d => d.Default(x => x.Cases, 0)));
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(wider).IncludeRevision(old));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task MixedRevisionsReplayOriginalRulesAndProjectOnlyOnRead()
    {
        var old = Entity.Event<StockAdded>(new("stock/received"), new("1"));
        var current = Entity.Event<Receipt>(old.Id, new("2"));
        var receive = Receive(old);
        var revised = Receive(current);
        var original = EntityRuntime.For(Entity).EventSourced().Record(receive);
        var json = receive.DerivedEvent!.ToJson();
        var archived = DerivedEntityEvent.FromJson(json);
        var runtime = EntityRuntime.For(Entity).EventSourced().Retain(archived).Record(revised);
        // Nonzero on purpose. Replaying the projected record would yield the wrong stock.
        var events = runtime.EventsOf(current).IncludeRevision(archived, d => d.Default(x => x.Damaged, 1));
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "ev_" + Guid.NewGuid().ToString("N");
        var table = schema + ".items";
        var mapping = PostgresEntityRepositoryMapping.For(Entity).Table(schema, "items")
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "units").Column(x => x.Note, "note").Build();
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(runtime, mapping));
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        await Execute($"CREATE SCHEMA {schema}");
        try
        {
            await Execute($"""
                CREATE TABLE {table}(id text, tenant text, units integer NOT NULL, note text NOT NULL,
                    observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('x','a',5,'secret',1)
                """);
            var first = await PostgresPersistenceBindings.Define(new("local"), b => b.Entity(original, mapping)).BindAsync(db, "test");
            var add = first.PrepareTransition(Entity, receive);
            await first.InTransactionAsync(async tx =>
            {
                await add.ApplyAsync(tx, Context, "a", "x", new(3), new("first"));
                return true;
            });
            var storage = await bindings.BindAsync(db, "test");
            Assert.Throws<NotSupportedException>(() => storage.PrepareTransition(Entity, receive));
            var totals = await storage.MaterializeAsync(events.SumByUtcDay(x => x.Damaged), "damage");
            Assert.Equal(1, (await totals.ReadAsync("a")).Sum(t => t.Total));
            var adjust = storage.PrepareTransition(Entity, revised);
            await storage.InTransactionAsync(async tx =>
            {
                await adjust.ApplyAsync(tx, Context, "a", "x", new(7, 2), new("second"));
                return true;
            });
            Assert.Equal(3, (await totals.ReadAsync("a")).Sum(t => t.Total));
            await totals.RebuildAsync();
            Assert.Equal(3, (await totals.ReadAsync("a")).Sum(t => t.Total));
            Assert.Single(await storage.ReadEventsAsync(runtime.EventsOf(old), "a"));
            Assert.Single(await storage.ReadEventsAsync(runtime.EventsOf(current), "a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ReadEventsAsync(events, "a", 1));
            var rows = await storage.ReadEventsAsync(events, "a", 2);
            Assert.Equal([new Receipt(3, 1), new Receipt(7, 2)], rows.Select(x => x.Payload));
            Assert.Equal([2L, 3L], rows.Select(x => x.Position));
            var query = RelationQuery.Expression().Source<RecordedEvent<Receipt>>()
                .Where(e => e.Payload.Damaged == 1).Select(e => new AddedRow(e.Subject, e.Payload.Units))
                .BuildArrayQuery(new("test/historical-receipts"), new("Receipts"));
            Assert.Equal([new AddedRow("x", 3)], await storage.QueryEventsAsync(events, "a", query));
            var changed = runtime.EventsOf(current).IncludeRevision(old, d => d.Default(x => x.Damaged, 0));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                storage.MaterializeAsync(changed.SumByUtcDay(x => x.Damaged), "damage"));
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table}; COMMIT");
            var restored = DerivedEntityEvent.FromJson(json);
            var fresh = EntityRuntime.For(Entity).EventSourced().Record(revised).Retain(restored);
            var restart = await PostgresPersistenceBindings.Define(new("local"), b => b.Entity(fresh, mapping))
                .BindAsync(db, "test");
            var history = fresh.EventsOf(current).IncludeRevision(restored, d => d.Default(x => x.Damaged, 1));
            Assert.Equal(rows, await restart.ReadEventsAsync(history, "a"));
            var recovered = await restart.Repository(Entity).TryGetEntity<Item>(Context, "x", new(partitionKey: "a"));
            Assert.Equal(13, recovered!.Units);

            // Original units are 5, 8 and 13. Reading the reporting default as a
            // historical write would yield 12 at the final position.
            var plan = Expr.Gt(Expr.Field("Units"), Expr.Const(12)).Differentiate();
            var points = await restart.ReadProjectionHistoryAsync(fresh, "a", "x", plan, 3);
            Assert.Equal([1L, 2L, 3L], points.Select(p => p.Position));
            Assert.Equal([false, false, true], points.Select(p => p.Value.GetBoolean()));
            Assert.IsType<ObservationChange.Replace>(points[0].Change);
            Assert.IsType<ObservationChange.Unchanged>(points[1].Change);
            Assert.Equal(points[2].Value, ObservationValue.Changes.Apply(points[1].Value, points[2].Change));
            Assert.Empty(await restart.ReadProjectionHistoryAsync(fresh, "b", "x", plan));
            await Assert.ThrowsAsync<InvalidOperationException>(() => restart.ReadProjectionHistoryAsync(fresh, "a", "x", plan, 2));
            Assert.Throws<InvalidOperationException>(() => { _ = restart.ReadProjectionHistoryAsync(original, "a", "x", plan); });
            var invalid = Expr.Div(Expr.Const(1), Expr.Sub(Expr.Field("Units"), Expr.Const(8))).Differentiate();
            await Assert.ThrowsAsync<PortableExpressionEvaluationException>(() =>
                restart.ReadProjectionHistoryAsync(fresh, "a", "x", invalid));
            await Execute($"BEGIN; SET LOCAL session_replication_role=replica; DELETE FROM {table}__events WHERE position=2; COMMIT");
            await Assert.ThrowsAsync<EntityStreamIntegrityException>(() =>
                restart.ReadProjectionHistoryAsync(fresh, "a", "x", plan));
        }
        finally
        {
            await Execute($"DROP SCHEMA {schema} CASCADE");
        }
    }
}
