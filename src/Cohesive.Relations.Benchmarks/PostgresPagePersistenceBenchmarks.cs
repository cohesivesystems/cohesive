using System.Collections.Immutable;
using System.Text;
using BenchmarkDotNet.Attributes;
using Cohesive.Adapters.Postgres;
using Cohesive.Prelude;
using Npgsql;

namespace Cohesive.Relations.Benchmarks;

/// <summary>Isolate submission count for the same ordered PostgreSQL page inserts, always rolled back.</summary>
[MemoryDiagnoser, InvocationCount(32, 1)]
public class PostgresPagePersistenceBenchmarks
{
    readonly PostgresProcessDurableStoreOptions options = new(
        authorityId: "benchmark/authority", schema: $"page_bench_{Guid.NewGuid():N}");
    NpgsqlDataSource source = null!;
    NpgsqlConnection connection = null!;
    PostgresProcessDurableStoreSql sql = null!;
    PostgresProcessDurablePage[] pages = null!;

    /// <summary>One missing page, a typical multi-page update, or multiple bounded batches.</summary>
    [Params(1, 8, 20)]
    public int PageCount { get; set; }

    /// <summary>Create the real schema and repeated JSON payloads with unique content.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var dsn = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Supply a disposable PostgreSQL test connection.");
        source = NpgsqlDataSource.Create(dsn);
        new PostgresProcessDurableStore(source, options).EnsureCreatedAsync(OperationContext.Create())
            .GetAwaiter().GetResult();
        connection = source.OpenConnection();
        sql = new(options);
        pages = Enumerable.Range(0, PageCount).Select(index =>
        {
            var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(
                $"{{\"activation\":{index},\"receipt\":\"accepted\"}}", 1024)));
            return new PostgresProcessDurablePage(
                PostgresProcessDurableStorePaging.Fingerprint(content), ImmutableArray.Create(content));
        }).OrderBy(page => page.Fingerprint, StringComparer.Ordinal).ToArray();
    }

    /// <summary>One network submission per page with identical SQL and result shape.</summary>
    [Benchmark(Baseline = true)]
    public Task Serial() => InsertAsync(1);

    /// <summary>Submit the same page commands in the adapter's bounded groups.</summary>
    [Benchmark]
    public Task Batched() => InsertAsync(PostgresProcessDurableStore.MaximumPagesPerBatch);

    async Task InsertAsync(int limit)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        foreach (var group in pages.Chunk(limit))
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            foreach (var page in group)
                batch.BatchCommands.Add(sql.InsertPage(options.AuthorityId, page));
            if (await batch.ExecuteNonQueryAsync() != group.Length)
                throw new InvalidOperationException("Missing benchmark page.");
        }
        await transaction.RollbackAsync();
    }

    /// <summary>Remove the isolated schema and release the connection pool.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        using var drop = new NpgsqlCommand($"DROP SCHEMA {options.QualifiedSchema} CASCADE", connection);
        drop.ExecuteNonQuery();
        connection.Dispose();
        source.Dispose();
    }
}
