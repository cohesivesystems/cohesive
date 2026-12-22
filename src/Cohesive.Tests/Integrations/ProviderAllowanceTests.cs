using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Tests.Postgres;
using Npgsql;

namespace Cohesive.Tests.Integrations;

public sealed class ProviderAllowanceTests
{
    [Theory]
    [InlineData(0, 1, 100)]
    [InlineData(1, 0, 100)]
    [InlineData(1, 1, -1)]
    public void PositiveLimitsRequired(int quota, int concurrency, long price) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProviderAllowance(quota, concurrency, price));

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task SimultaneousChargesReplayAcrossStoresAndRefusalsReturnOnlySpend()
    {
        var connection = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!;
        await using var primary = NpgsqlDataSource.Create(connection);
        await using var replacement = NpgsqlDataSource.Create(connection);
        var a = new PostgresProviderSpendLedger(primary);
        var b = new PostgresProviderSpendLedger(replacement);
        await a.MigrateAsync();
        await b.MigrateAsync();
        var scope = Guid.NewGuid().ToString();
        var limits = new ProviderAllowance(4, 2, 60);
        Task<bool> Hold(string key, long cost, long period = 10, bool other = false) =>
            (other ? b : a).TryHoldAsync(scope, key, cost, period, limits, default).AsTask();
        var grants = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Hold(i.ToString(), 30, other: i % 2 == 0)));
        Assert.Equal(2, grants.Count(g => g));
        var key = Array.IndexOf(grants, true).ToString();
        Assert.True(await Hold(key, 30, other: true));
        Assert.False(await Hold("overflow", long.MaxValue));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Hold(key, 31));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            b.TryHoldAsync(scope, "bypass", 1, 10, new(99, 2, 200), default).AsTask());
        await Task.WhenAll(a.RefuseAsync(scope, key, default).AsTask(), b.RefuseAsync(scope, key, default).AsTask());
        Assert.False(await Hold("over", 31));
        Assert.True(await Hold("third", 20));
        Assert.True(await Hold("fourth", 1));
        Assert.False(await Hold("fifth", 1));
        Assert.True(await Hold("next", 60, 11));
        Assert.True(await Hold("fourth", 1, 11));
        await a.RefuseAsync(scope, "third", default);
        Assert.False(await Hold("no-credit", 1, 11));
        Assert.False(await Hold("stale", 1, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.RefuseAsync(scope, "unknown", default).AsTask());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task RacingOneKeyChargesOnce()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var ledger = new PostgresProviderSpendLedger(db);
        await ledger.MigrateAsync();
        var scope = Guid.NewGuid().ToString();
        Task<bool> Debit(string key) => ledger.TryHoldAsync(scope, key, 10, 1, new(2, 1, 20), default).AsTask();
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Debit("first"))), grant => Assert.True(grant));
        Assert.True(await Debit("second"));
        Assert.False(await Debit("third"));
    }
}
