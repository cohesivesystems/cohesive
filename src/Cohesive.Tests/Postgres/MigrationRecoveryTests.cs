using System.Data;
using System.Diagnostics;
using Cohesive.Adapters.Cosmos;
using Cohesive.Relations.Migrations;
using Cohesive.Relations.TestFixtures;
using Cohesive.Storage.Materialization;
using Cohesive.Tests.Cosmos;
using Npgsql;
using Xunit.Abstractions;
using static Cohesive.Relations.TestFixtures.MigrationFixture;

namespace Cohesive.Tests.Postgres;

public sealed class MigrationRecoveryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Over_budget_root_is_rejected_before_write()
    {
        var run = new MigrationRun("mapping", "plan", "cut", new("candidate"));
        var written = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.TransferAsync(Pages(),
            (_, _, _) => { written++; return Task.CompletedTask; }, (_, _) => Task.CompletedTask));
        Assert.Equal(1000, written);

        static async IAsyncEnumerable<MigrationReference> Pages()
        {
            await Task.Yield();
            foreach (var page in Enumerable.Range(0, 1001).Chunk(100))
                yield return new(System.Collections.Immutable.ImmutableDictionary.CreateRange(
                    page.Select(i => KeyValuePair.Create(i.ToString(), ObservationValue.FromInt64(i)))), []);
        }
    }

    [MigrationStoresFact]
    public async Task Replay_after_acknowledgement_before_checkpoint_preserves_parity() =>
        await Exercise(101, shared: true, interrupt: true);

    [MigrationStoresFact]
    public async Task Qualify_shared_and_distinct_customers()
    {
        foreach (var shared in new[] { true, false })
        {
            await Exercise(10, shared, interrupt: false);
            for (var run = 0; run < 3; run++) await Exercise(1000, shared, interrupt: false);
        }
    }

    async Task Exercise(int count, bool shared, bool interrupt)
    {
        var fixture = new MigrationFixture();
        var native = PostgresMigrationTests.Compile(fixture);
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable(MigrationPostgresFactAttribute.Variable));
        await connection.OpenAsync();
        await using var setup = connection.CreateCommand();
        setup.CommandText = """
            CREATE TEMP TABLE orders (n integer PRIMARY KEY, customer text NOT NULL);
            CREATE TEMP TABLE customers ("Id" text COLLATE "C" PRIMARY KEY, "RegionId" text COLLATE "C" NOT NULL);
            CREATE TEMP TABLE regions ("Id" text COLLATE "C" PRIMARY KEY, "Code" text COLLATE "C" NOT NULL);
            INSERT INTO regions VALUES ('R','WEST'),('S','SOUTH');
            """;
        await setup.ExecuteNonQueryAsync();
        setup.CommandText = "INSERT INTO orders SELECT n, CASE WHEN $1 THEN '1' ELSE n::text END FROM generate_series(1,$2) n";
        setup.Parameters.AddWithValue(shared);
        setup.Parameters.AddWithValue(count);
        await setup.ExecuteNonQueryAsync();
        setup.Parameters.Clear();
        setup.CommandText = """INSERT INTO customers SELECT DISTINCT customer, CASE WHEN customer::int%2=0 THEN 'S' ELSE 'R' END FROM orders""";
        await setup.ExecuteNonQueryAsync();
        await using var cut = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        using var client = MigrationCosmosFactAttribute.Client();
        var db = (await client.CreateDatabaseAsync($"migration-{Guid.NewGuid():N}")).Database;
        try
        {
            var target = await CosmosMigrationGeneration.CreateAsync(db, fixture.Mapping);
            var run = new MigrationRun(fixture.Mapping.Fingerprint(), native.Artifact.Fingerprint.Value,
                Guid.NewGuid().ToString("N"), target.Generation);
            MigrationCheckpoint? saved = null;
            double charge = 0;
            var writes = 0;
            async Task Write(string key, ObservationValue value, CancellationToken token)
            {
                charge += await target.WriteAsync(key, value, token);
                if (++writes == 101 && interrupt) throw new IOException("Injected interruption");
            }
            Task Save(MigrationCheckpoint position, CancellationToken token)
            {
                saved = position;
                return Task.CompletedTask;
            }
            async IAsyncEnumerable<MigrationReference> Pages()
            {
                for (var offset = 0; ; offset += 100)
                {
                    await using var page = new NpgsqlCommand("SELECT n, customer FROM orders WHERE n > $1 ORDER BY n LIMIT 100", connection, cut);
                    page.Parameters.AddWithValue(offset);
                    List<ObservationValue> roots = [];
                    await using (var reader = await page.ExecuteReaderAsync())
                        while (await reader.ReadAsync())
                            roots.Add(ObservationValue.FromObject(new Order(reader.GetInt32(0).ToString(), reader.GetString(1))));
                    if (roots.Count == 0) yield break;
                    yield return await native.ReadAsync(cut, roots);
                }
            }
            using var resumed = interrupt ? MigrationCosmosFactAttribute.Client() : null;
            if (interrupt)
            {
                await Assert.ThrowsAsync<IOException>(() => run.TransferAsync(Pages(), Write, Save));
                Assert.Equal(100, saved!.Roots);
                target = await CosmosMigrationGeneration.OpenAsync(resumed!.GetDatabase(db.Id), fixture.Mapping, saved.Run.Generation);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    (run with { Cut = "different" }).TransferAsync(Pages(), Write, Save, saved));
            }
            var clock = Stopwatch.StartNew();
            var baseline = GC.GetTotalMemory(true);
            var peak = baseline;
            using var sampler = new Timer(_ => RecordPeak(ref peak, GC.GetTotalMemory(false)), null, 0, 10);
            var position = await run.TransferAsync(Pages(), Write, Save, saved);
            Measure("transfer", charge);
            Assert.Equal(count + (interrupt ? 1 : 0), writes);
            baseline = GC.GetTotalMemory(true);
            peak = baseline;
            clock.Restart();
            var expected = await ReadReference();
            var receipt = run.Verify(position, expected, await CosmosMigrationTests.Read(target));
            Assert.Equal(count, receipt.Roots);
            Measure("verification", target.ReadRequestUnits);

            void Measure(string phase, double units)
            {
                var elapsed = clock.Elapsed;
                var bytes = Math.Max(peak, GC.GetTotalMemory(false)) - baseline;
                output.WriteLine($"{phase} shared={shared} roots={count} seconds={elapsed.TotalSeconds:F3} rows/s={count / elapsed.TotalSeconds:F1} heapDelta={bytes} RU={units:F1} throttleRetries=0");
                Assert.True(elapsed < TimeSpan.FromMinutes(1));
                Assert.True(bytes <= 128L * 1024 * 1024);
            }

            async Task<MigrationReference> ReadReference()
            {
                await using var command = new NpgsqlCommand("SELECT n,customer FROM orders ORDER BY n; SELECT * FROM customers; SELECT * FROM regions", connection, cut);
                await using var reader = await command.ExecuteReaderAsync();
                List<ObservationValue> roots = [];
                while (await reader.ReadAsync())
                    roots.Add(ObservationValue.FromObject(new Order(reader.GetInt32(0).ToString(), reader.GetString(1))));
                await reader.NextResultAsync();
                Dictionary<string, ObservationValue> customers = [];
                while (await reader.ReadAsync())
                    customers.Add(reader.GetString(0), ObservationValue.FromObject(new Customer(reader.GetString(0), reader.GetString(1))));
                await reader.NextResultAsync();
                Dictionary<string, ObservationValue> regions = [];
                while (await reader.ReadAsync())
                    regions.Add(reader.GetString(0), ObservationValue.FromObject(new Region(reader.GetString(0), reader.GetString(1))));
                fixture.Related[fixture.Sales.GetShape<Customer>()] = customers;
                fixture.Related[fixture.Sales.GetShape<Region>()] = regions;
                return MigrationReference.Evaluate(fixture.Mapping, roots, fixture.Related);
            }
        }
        finally
        {
            try { await db.DeleteAsync(); }
            catch (Exception error) { output.WriteLine($"Cleanup failed for {db.Id}: {error.Message}"); }
        }
    }

    static void RecordPeak(ref long peak, long sample)
    {
        var current = Volatile.Read(ref peak);
        while (sample > current)
        {
            if (Interlocked.CompareExchange(ref peak, sample, current) == current) return;
            current = Volatile.Read(ref peak);
        }
    }

    sealed class MigrationStoresFactAttribute : FactAttribute
    {
        public MigrationStoresFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(MigrationPostgresFactAttribute.Variable))
                || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(MigrationCosmosFactAttribute.Variable)))
                Skip = "Requires local PostgreSQL and Cosmos emulator.";
        }
    }
}
