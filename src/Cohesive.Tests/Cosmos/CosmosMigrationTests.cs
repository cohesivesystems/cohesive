using Cohesive.Adapters.Cosmos;
using Cohesive.Relations.Migrations;
using Cohesive.Relations.TestFixtures;
using Microsoft.Azure.Cosmos;
using Xunit.Abstractions;

namespace Cohesive.Tests.Cosmos;

public sealed class CosmosMigrationTests(ITestOutputHelper output)
{
    internal static async Task<List<KeyValuePair<string, ObservationValue>>> Read(CosmosMigrationGeneration generation, int limit = MigrationReference.DefaultMaximumRoots)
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
                await first.WriteAsync(key, value);
            using var restarted = MigrationCosmosFactAttribute.Client();
            var reopened = await CosmosMigrationGeneration.OpenAsync(restarted.GetDatabase(db.Id), fixture.Mapping, first.Generation);
            await reopened.WriteAsync("17", expected.Rows["17"]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.WriteAsync("17",
                ObservationValue.FromObject(new MigrationFixture.Summary("17", "OTHER"))));
            expected.Verify(await Read(reopened));
            Assert.Empty(await Read(second));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Read(first, 1));
            await db.GetContainer(second.Generation.Value).CreateItemAsync(
                new { id = "malformed", mapping = fixture.Mapping.Fingerprint() }, new PartitionKey("malformed"));
            var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => Read(second));
            Assert.Contains("summary", invalid.Message);
            await second.DeleteAsync();
            var missing = await Assert.ThrowsAsync<CosmosException>(() =>
                CosmosMigrationGeneration.OpenAsync(db, fixture.Mapping, second.Generation));
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            try { await db.DeleteAsync(); }
            catch (Exception error) { output.WriteLine($"Cleanup failed for {db.Id}: {error.Message}"); }
        }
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
