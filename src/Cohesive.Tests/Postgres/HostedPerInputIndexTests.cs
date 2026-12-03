using System.Runtime.CompilerServices;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Storage.Materialization;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class HostedPerInputIndexTests
{
    public sealed record Stock(string Location, int Units);
    public sealed record Row(int Units);

    sealed class Reader(NpgsqlDataSource db, string table, RelationQuery<string, Row[]>? query = null) : IRelationQueryReader<string, Row[]>
    {
        public RelationQuery<string, Row[]> Definition { get; } = query ?? Query();
        public RelationQueryConsistency Consistency => RelationQueryConsistency.SingleSnapshot;
        static RelationQuery<string, Row[]> Query()
        {
            var q = RelationQuery.Expression();
            var location = q.Parameter<string>("location");
            return q.Source<Stock>().Where(s => s.Location == location.Value).Select(s => new Row(s.Units))
                .BuildArrayQuery(new("test/index"), new("Rows"), location);
        }

        public async Task<Row[]> ReadAsync(string key, CancellationToken ct = default)
        {
            await using var cmd = db.CreateCommand($"SELECT units FROM {table} WHERE location=$1");
            cmd.Parameters.AddWithValue(key);
            return await cmd.ExecuteScalarAsync(ct) is int units ? [new(units)] : [];
        }

        public async IAsyncEnumerable<string> Keys([EnumeratorCancellation] CancellationToken ct)
        {
            await using var cmd = db.CreateCommand($"SELECT location FROM {table}");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) yield return r.GetString(0);
        }
    }

    sealed class Target : IPerInputIndexTarget<string, Row[]>
    {
        public MaterializationTargetId Id { get; } = new(Guid.NewGuid().ToString("N"));
        public Dictionary<(string, string), Row[]> Values { get; } = [];
        public string? Active { get; private set; }
        public bool LoseReplaceAck { get; set; }
        public bool LosePromotionAck { get; set; }
        public Task EnsureGenerationAsync(MaterializationGenerationId generation, CancellationToken ct) => Task.CompletedTask;
        public Task ReplaceAsync(MaterializationGenerationId generation, string key, Row[] rows, CancellationToken ct)
        {
            Values[(generation.Value, key)] = rows;
            if (LoseReplaceAck)
            {
                LoseReplaceAck = false;
                throw new IOException("lost replacement acknowledgment");
            }
            return Task.CompletedTask;
        }

        public Task PromoteAsync(MaterializationGenerationId? previous, MaterializationGenerationId next, CancellationToken ct)
        {
            Assert.True(Active == previous?.Value || Active == next.Value);
            Active = next.Value;
            if (LosePromotionAck)
            {
                LosePromotionAck = false;
                throw new IOException("lost promotion acknowledgment");
            }
            return Task.CompletedTask;
        }
    }

    sealed class NativeFactAttribute : FactAttribute
    {
        public NativeFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")))
                Skip = "Requires a disposable PostgreSQL database.";
        }
    }

    public sealed record Detail(string ParentLocation);

    [NativeFact]
    public async Task CapturesOldAndNewParentsAndDiscardsRolledBackWrites()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var parent = "p_" + Guid.NewGuid().ToString("N");
        var leaf = "l_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {parent}(location text, units int); "
            + $"INSERT INTO {parent} VALUES ('A',1),('B',2),('U',3); CREATE TABLE {leaf}(parent_location text)");
        await setup.ExecuteNonQueryAsync();
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var stocks = q.Source<Stock>().Where(s => s.Location == location.Value);
        var details = q.Source<Detail>();
        var query = stocks.Join(details, (s,d) => s.Location == d.ParentLocation)
            .Select((s,d) => new Row(s.Units)).BuildArrayQuery(new("test/join"), new("Rows"), location);
        var reader = new Reader(db, parent, query);
        var target = new Target();
        var binding = Materialization.DefinePerInput(new("pages"), query).PrepareIndex(reader, reader.Keys, target);
        Assert.Equal(new("ParentLocation","Location","Location"), binding.JoinKey<Detail, Stock>());
        Assert.Throws<NotSupportedException>(() => binding.JoinKey<Stock, Detail>());
        using var worker = new PostgresPerInputIndex<Row[]>(db, binding).Fixed<Stock>()
            .WatchThrough<Detail, Stock>(new("public", leaf), new("public", parent));
        await worker.InitializeAsync();
        target.Values.Clear();
        await using var change = db.CreateCommand($"INSERT INTO {leaf} VALUES ('A'); UPDATE {leaf} SET parent_location='B'");
        await change.ExecuteNonQueryAsync();
        await using var rollback = db.CreateCommand($"BEGIN; UPDATE {leaf} SET parent_location='U'; ROLLBACK");
        await rollback.ExecuteNonQueryAsync();
        while (await worker.RunOnceAsync()) { }
        Assert.Equal(["A","B"], target.Values.Keys.Select(k => k.Item2).Order());
        target.Values.Clear();
        await using var truncate = db.CreateCommand($"TRUNCATE {leaf}");
        await truncate.ExecuteNonQueryAsync();
        while (await worker.RunOnceAsync()) { }
        Assert.Equal("B", Assert.Single(target.Values.Keys).Item2);
    }

    [NativeFact]
    public async Task ReplicatedWritesEnrollOnlyThisPublicationsTriggersAcrossReattach()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "s_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {table}(location text PRIMARY KEY,units int NOT NULL); "
            + $"INSERT INTO {table} VALUES('A',1); CREATE FUNCTION {table}_ordinary() RETURNS trigger LANGUAGE plpgsql "
            + "AS $$ BEGIN RAISE EXCEPTION 'ordinary trigger reached in replica session'; END $$; "
            + $"CREATE TRIGGER ordinary AFTER UPDATE ON {table} FOR EACH ROW EXECUTE FUNCTION {table}_ordinary()");
        await setup.ExecuteNonQueryAsync();
        var reader = new Reader(db, table);
        var target = new Target();
        var localOnly = new Target();
        PostgresPerInputIndex<Row[]> Build(Target t) =>
            new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new("pages"), reader.Definition)
                .PrepareIndex(reader, reader.Keys, t)).Watch<Stock>(new("public", table));
        using var existing = Build(target);
        using var second = Build(localOnly);
        await existing.InitializeAsync();
        await second.InitializeAsync();
        using var enrolled = Build(target).IncludeReplicatedWrites();
        await enrolled.InitializeAsync();
        Assert.Throws<InvalidOperationException>(() => enrolled.IncludeReplicatedWrites());
        using var restarted = Build(target);
        await restarted.InitializeAsync();
        await using var apply = db.CreateCommand($"BEGIN; SET LOCAL session_replication_role=replica; UPDATE {table} SET units=2; COMMIT");
        await apply.ExecuteNonQueryAsync();
        Assert.True(await restarted.RunOnceAsync());
        Assert.Equal(2, Assert.Single(target.Values[("g1","A")]).Units);
        Assert.False(await second.RunOnceAsync());
        await using var truncate = db.CreateCommand($"BEGIN; SET LOCAL session_replication_role=replica; TRUNCATE {table}; COMMIT");
        await truncate.ExecuteNonQueryAsync();
        Assert.True(await restarted.RunOnceAsync());
        Assert.Empty(target.Values[("g1","A")]);
        Assert.False(await second.RunOnceAsync());
    }

    [NativeFact]
    public async Task OppositeMovesEnqueueTheirKeysInTheSameOrder()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var parent = "p_" + Guid.NewGuid().ToString("N");
        var leaf = "l_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {parent}(location text, units int); "
            + $"INSERT INTO {parent} VALUES ('A',1),('C',2); CREATE TABLE {leaf}(id int PRIMARY KEY,parent_location text); "
            + $"INSERT INTO {leaf} VALUES(1,'A'),(2,'C')");
        await setup.ExecuteNonQueryAsync();
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var stocks = q.Source<Stock>().Where(s => s.Location == location.Value);
        var query = stocks.Join(q.Source<Detail>(), (s,d) => s.Location == d.ParentLocation)
            .Select((s,d) => new Row(s.Units)).BuildArrayQuery(new("test/opposite"), new("Rows"), location);
        var reader = new Reader(db, parent, query);
        var target = new Target();
        using var worker = new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new("pages"), query)
            .PrepareIndex(reader, reader.Keys, target)).Fixed<Stock>()
            .WatchThrough<Detail, Stock>(new("public", leaf), new("public", parent));
        await worker.InitializeAsync();
        target.Values.Clear();

        // Pause writer one immediately before it queues C. Writer two will then either
        // hold C while waiting for A (old order), or wait on A before touching C.
        await using var one = await db.OpenConnectionAsync();
        await using var two = await db.OpenConnectionAsync();
        await using var gate = await db.OpenConnectionAsync();
        var dirtySchema = await new NpgsqlCommand($"SELECT n.nspname FROM pg_trigger t "
            + $"JOIN pg_proc p ON p.oid=t.tgfoid JOIN pg_namespace n ON n.oid=p.pronamespace "
            + $"WHERE t.tgrelid='{leaf}'::regclass AND (t.tgtype::int & 1)=1", gate).ExecuteScalarAsync();
        var key = one.ProcessID;
        await using var install = new NpgsqlCommand($"""
            CREATE FUNCTION {dirtySchema}.pause_writer() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF pg_backend_pid()={one.ProcessID} AND NEW.key='C' THEN
                    PERFORM pg_advisory_xact_lock({key});
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER pause BEFORE INSERT ON {dirtySchema}.dirty
                FOR EACH ROW EXECUTE FUNCTION {dirtySchema}.pause_writer();
            SELECT pg_advisory_lock({key});
            """, gate);
        await install.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitUntilBlocked(int pid)
        {
            await using var check = db.CreateCommand($"SELECT cardinality(pg_blocking_pids({pid}))>0");
            while (await check.ExecuteScalarAsync(deadline.Token) is false)
                await Task.Delay(10, deadline.Token);
        }
        await using var forward = new NpgsqlCommand($"UPDATE {leaf} SET parent_location='C' WHERE id=1", one);
        await using var reverse = new NpgsqlCommand($"UPDATE {leaf} SET parent_location='A' WHERE id=2", two);
        var first = forward.ExecuteNonQueryAsync(deadline.Token);
        await WaitUntilBlocked(one.ProcessID);
        var second = reverse.ExecuteNonQueryAsync(deadline.Token);
        try { await WaitUntilBlocked(two.ProcessID); }
        finally { await new NpgsqlCommand($"SELECT pg_advisory_unlock({key})", gate).ExecuteNonQueryAsync(); }
        var changed = await Task.WhenAll(first, second);
        Assert.Equal([1, 1], changed);
        while (await worker.RunOnceAsync(deadline.Token)) { }
        Assert.Equal(["A","C"], target.Values.Keys.Select(k => k.Item2).Order());
    }

    [NativeFact]
    public async Task RetainsPausedCheckpointAndReplaysAcknowledgedEffectsAcrossWorkerRestart()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "s_" + Guid.NewGuid().ToString("N");
        await Sql($"CREATE TABLE {table}(location text PRIMARY KEY,units int NOT NULL); INSERT INTO {table} VALUES('A',1),('B',2)");
        var source = new Reader(db, table);
        var first = new Target();
        var other = new Target();
        PostgresPerInputIndex<Row[]> Build(Target target, string id = "pages") =>
            new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new(id), source.Definition)
                .PrepareIndex(source, source.Keys, target)).Watch<Stock>(new SqlQualifiedTable("public", table));

        using var worker = Build(first);
        await worker.InitializeAsync();
        Assert.Equal("g1", first.Active);
        using var isolated = Build(other);
        await isolated.InitializeAsync();
        Assert.True(await worker.BeginAsync(20));
        Assert.False(await worker.BeginAsync(20));
        first.LoseReplaceAck = true;
        await Assert.ThrowsAsync<IOException>(() => worker.RunOnceAsync());
        Assert.Equal(0, (await worker.StatusAsync()).Completed);
        Assert.True(await worker.RunOnceAsync());
        Assert.True(await worker.SetRateAsync(0));
        var paused = await worker.StatusAsync();
        Assert.Equal(1, paused.Completed);
        await Sql($"UPDATE {table} SET location='C', units=3 WHERE location='A'");
        using var restarted = Build(first);
        await restarted.InitializeAsync();
        Assert.Equal(paused, await restarted.StatusAsync());
        while (await restarted.RunOnceAsync()) { }
        Assert.Empty(first.Values[("g1", "A")]);
        Assert.Equal(3, Assert.Single(first.Values[("g2", "C")]).Units);
        Assert.Equal(paused, await restarted.StatusAsync());
        Assert.Null((await isolated.StatusAsync()).Building);
        using var drift = Build(first, "different");
        await Assert.ThrowsAsync<InvalidOperationException>(() => drift.InitializeAsync());

        Assert.True(await restarted.SetRateAsync(1000));
        first.LosePromotionAck = true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (true)
            {
                await restarted.RunOnceAsync(deadline.Token);
                await Task.Delay(1, deadline.Token);
            }
        });
        Assert.Equal("g2", first.Active);
        Assert.False(await restarted.SetRateAsync(0));
        Assert.Equal(1, (await restarted.StatusAsync()).Active);
        using var recovered = Build(first);
        await recovered.InitializeAsync();
        Assert.True(await recovered.RunOnceAsync());
        Assert.Equal(2, (await recovered.StatusAsync()).Active);
        Assert.False(await recovered.SetRateAsync(1));
        Assert.Equal("g1", other.Active);
        await Sql($"TRUNCATE {table}");
        while (await recovered.RunOnceAsync()) { }
        Assert.Empty(first.Values[("g2", "B")]);
        Assert.Empty(first.Values[("g2", "C")]);

        async Task Sql(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
