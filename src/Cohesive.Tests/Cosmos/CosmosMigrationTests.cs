using Cohesive.Adapters.Cosmos;
using Cohesive.Relations.Migrations;
using Cohesive.Relations.TestFixtures;
using Microsoft.Azure.Cosmos;

namespace Cohesive.Tests.Cosmos;

public sealed class CosmosMigrationTests
{
    internal static async Task<List<KeyValuePair<string, ObservationValue>>> Read(CosmosMigrationGeneration generation, int limit = 1000)
    {
        List<KeyValuePair<string, ObservationValue>> rows = [];
        await foreach (var row in generation.ScanAsync(limit)) rows.Add(row);
        return rows;
    }

    [MigrationCosmosFact]
    public async Task Isolated_generations_accept_exact_replays_and_reject_conflicts()
    {
        using var client = MigrationCosmosFactAttribute.Client();
        var db = (await client.CreateDatabaseAsync($"migration-{Guid.NewGuid():N}")).Database;
        try
        {
            var fixture = new MigrationFixture();
            var first = await CosmosMigrationGeneration.CreateAsync(db, fixture.Mapping);
            var second = await CosmosMigrationGeneration.CreateAsync(db, fixture.Mapping);
            var expected = MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related);
            foreach (var (key, value) in expected.Rows)
            {
                await first.WriteAsync(key, value);
                await first.WriteAsync(key, value);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.WriteAsync("17",
                ObservationValue.FromObject(new MigrationFixture.Summary("17", "OTHER"))));
            expected.Verify(await Read(first));
            Assert.Empty(await Read(second));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Read(first, 1));
        }
        finally { await db.DeleteAsync(); }
    }
}

internal sealed class MigrationCosmosFactAttribute : FactAttribute
{
    internal const string Variable = "COHESIVE_MIGRATION_EMULATOR";
    public MigrationCosmosFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable))) Skip = "Requires the local Cosmos emulator.";
    }

    public static CosmosClient Client()
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(Variable)!);
        if (!endpoint.IsLoopback) throw new InvalidOperationException("Only a loopback emulator is supported.");
        return new(endpoint.AbsoluteUri, CosmosEntityStorageBindingTests.EmulatorKey, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            MaxRetryAttemptsOnRateLimitedRequests = 0,
            ServerCertificateCustomValidationCallback = (_, _, _) => true
        });
    }
}
