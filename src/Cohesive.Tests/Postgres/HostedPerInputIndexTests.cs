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

    sealed class Reader(NpgsqlDataSource db, string table) : IRelationQueryReader<string, Row[]>
    {
        public RelationQuery<string, Row[]> Definition { get; } = Query();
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
