using Cohesive.Adapters.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresPartitionInitializationTests
{
    [Fact]
    public async Task ValidateDeclarationsBeforeOpeningAConnection()
    {
        await using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var store = PostgresAtomicProcessTests.Storage(db, "stock", "orders");
        await Assert.ThrowsAsync<ArgumentException>(() => store.InitializePartitionAsync("west",
            p => p.Ensure(Orders, new("policy", "east", false))));
        await Assert.ThrowsAsync<ArgumentException>(() => store.InitializePartitionAsync("west",
            p => p.Ensure(Orders, new("policy", p.Key, true)).Ensure(Orders, new("policy", p.Key, false))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitializePartitionAsync("west", _ => { }));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            store.InitializePartitionAsync("west", _ => throw new Exception("Should not run"), new(true)));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ValidatePartitionRowAsync(Orders, " ", "policy"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ValidatePartitionRowAsync(Orders, "east", ""));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ValidatePartitionRowAsync(Orders, "east", "policy", new(true)));
        var services = new ServiceCollection();
        services.AddPostgresPartition("west", _ => { });
        Assert.Throws<ArgumentException>(() => services.AddPostgresPartition("west", _ => { }));
        services.AddSingleton(store);
        services.AddSingleton(store);
        using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetServices<IHostedService>().ToArray());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ConcurrentHostsAndRestartsPreservePriorStateAndVersion()
    {
        await using var db = Database();
        var table = "init_" + Guid.NewGuid().ToString("N");
        var store = PostgresAtomicProcessTests.Storage(db, "unused", table);
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text, tenant text, reserved boolean NOT NULL, observation_version bigint NOT NULL,
                PRIMARY KEY(tenant,id))
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            PostgresPartitionInitialization? captured = null;
            var starters = Enumerable.Range(0, 8).Select(_ => store.InitializePartitionAsync("west",
                p => p.Ensure(Orders, new("policy", p.Key, false))));
            Assert.Equal(1, (await Task.WhenAll(starters)).Sum());

            await store.ValidatePartitionRowAsync(Orders, "west", "policy");
            var checks = new Cohesive.Cli.ApplicationPreflight()
                .Add("other", ct => store.ValidatePartitionRowAsync(Orders, "east", "policy", ct))
                .Add("wrong-id", ct => store.ValidatePartitionRowAsync(Orders, "west", "private-key", ct));
            foreach (var result in await checks.EvaluateAsync())
            {
                Assert.Equal("postgres.partitionRowMissing", result.Code);
                Assert.Contains("AddPostgresPartition", result.Message);
                Assert.DoesNotContain("private-key", result.Message);
                Assert.DoesNotContain("east", result.Message);
            }
            await using var count = db.CreateCommand($"SELECT COUNT(*) FROM {table}");
            Assert.Equal(1L, await count.ExecuteScalarAsync());

            await using var pause = db.CreateCommand($"""
                UPDATE {table} SET reserved = true, observation_version = 9 WHERE tenant='west' RETURNING xmin
                """);
            var fence = await pause.ExecuteScalarAsync();
            await store.ValidatePartitionRowAsync(Orders, "west", "policy");
            Assert.Equal(0, await store.InitializePartitionAsync("west", p =>
            {
                captured = p;
                p.Ensure(Orders, new("policy", p.Key, false));
            }));
            Assert.Throws<InvalidOperationException>(() => captured!.Ensure(Orders, new("late", "west", false)));
            Assert.Equal(1, await store.InitializePartitionAsync("east",
                p => p.Ensure(Orders, new("policy", p.Key, false))));
            await using var check = db.CreateCommand($"""
                SELECT tenant,reserved,observation_version,xmin FROM {table} ORDER BY tenant
                """);
            await using var rows = await check.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal("east", rows.GetString(0));
            Assert.False(rows.GetBoolean(1));
            Assert.Equal(1, rows.GetInt64(2));
            Assert.True(await rows.ReadAsync());
            Assert.Equal("west", rows.GetString(0));
            Assert.True(rows.GetBoolean(1));
            Assert.Equal(9, rows.GetInt64(2));
            Assert.Equal(fence, rows.GetValue(3));
            Assert.False(await rows.ReadAsync());
        }
        finally { await Drop(db, table); }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ExistingRowsCannotHideAMissingPartitionKeyConstraint()
    {
        await using var db = Database();
        var table = "init_" + Guid.NewGuid().ToString("N");
        var store = PostgresAtomicProcessTests.Storage(db, "unused", table);
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text, tenant text, reserved boolean NOT NULL, observation_version bigint NOT NULL);
            INSERT INTO {table} VALUES ('policy','west',true,9)
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                store.InitializePartitionAsync("west", p => p.Ensure(Orders, new("policy", p.Key, false))));
            Assert.Equal("42P10", error.SqlState);
        }
        finally { await Drop(db, table); }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task StartupPrecedesWorkersAndRollsBackAllRowsOnFailure()
    {
        await using var db = Database();
        var table = "init_" + Guid.NewGuid().ToString("N");
        var store = PostgresAtomicProcessTests.Storage(db, "unused", table);
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text CHECK(id <> 'z'), tenant text, reserved boolean, observation_version bigint NOT NULL,
                PRIMARY KEY(tenant,id))
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            async Task<long> Count()
            {
                await using var count = db.CreateCommand($"SELECT count(*) FROM {table}");
                return (long)(await count.ExecuteScalarAsync())!;
            }

            var started = false;
            IHost HostFor(string second)
            {
                var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
                builder.Services.AddSingleton(store);
                builder.Services.AddSingleton<IHostedService>(new FirstWorker(async () =>
                {
                    started = true;
                    Assert.Equal(2, await Count());
                }));
                builder.Services.AddPostgresPartition("west", partition => partition
                    .Ensure(Orders, new("a", partition.Key, false))
                    .Ensure(Orders, new(second, partition.Key, false)));
                return builder.Build();
            }

            using (var broken = HostFor("z"))
            {
                var failure = await Assert.ThrowsAsync<PostgresException>(() => broken.StartAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                Assert.False(started);
                Assert.Equal(0, await Count());
            }

            using var healthy = HostFor("b");
            await healthy.StartAsync();
            Assert.True(started);
            await healthy.StopAsync();
        }
        finally { await Drop(db, table); }
    }

    sealed class FirstWorker(Func<Task> observe) : IHostedService
    {
        public Task StartAsync(CancellationToken token) => observe();
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }

    static NpgsqlDataSource Database() =>
        NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);

    static async Task Drop(NpgsqlDataSource db, string table)
    {
        await using var drop = db.CreateCommand($"DROP TABLE {table}");
        await drop.ExecuteNonQueryAsync();
    }
}
