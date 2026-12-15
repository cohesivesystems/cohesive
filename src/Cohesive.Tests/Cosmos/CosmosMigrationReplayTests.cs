using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cohesive.Adapters.Cosmos;
using Cohesive.Relations.TestFixtures;
using Cohesive.Storage.Materialization;
using Microsoft.Azure.Cosmos;
using static Cohesive.Tests.Storage.CosmosStorageCommitEvidenceTests;

namespace Cohesive.Tests.Cosmos;

public sealed class CosmosMigrationReplayTests
{
    readonly MigrationFixture fixture = new();
    readonly Store store = new();

    static ObservationValue Summary(string code = "WEST") =>
        ObservationValue.FromObject(new MigrationFixture.Summary("17", code));

    [Fact]
    public async Task Lost_create_response_can_be_reconciled_after_client_restart()
    {
        MaterializationGenerationId id;
        using (var client = CreateClient(new Handler(store)))
        {
            var generation = await CosmosMigrationGeneration.CreateAsync(client.GetDatabase("test"), fixture.Mapping);
            id = generation.Generation;
            store.LoseAcknowledgement = true;
            await Assert.ThrowsAsync<IOException>(() => generation.WriteAsync("17", Summary()));
        }

        using var restarted = CreateClient(new Handler(store));
        var reopened = await CosmosMigrationGeneration.OpenAsync(restarted.GetDatabase("test"), fixture.Mapping, id);
        var reordered = ObservationValue.FromJsonElement(JsonSerializer.SerializeToElement(new { RegionCode = "WEST", Id = "17" }));
        await reopened.WriteAsync("17", reordered);
        Assert.Equal(1, store.Reads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.WriteAsync("17", Summary("OTHER")));
        Assert.Equal("WEST", store.Item!["summary"]!["RegionCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task Empty_generation_is_bound_to_its_mapping_and_partition_policy()
    {
        using var client = CreateClient(new Handler(store));
        var db = client.GetDatabase("test");
        var generation = await CosmosMigrationGeneration.CreateAsync(db, fixture.Mapping);
        var wrong = new MaterializationGenerationId(generation.Generation.Value.Replace(fixture.Mapping.Fingerprint(), new string('0', 64)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CosmosMigrationGeneration.OpenAsync(db, fixture.Mapping, wrong));
        store.Metadata!["partitionKey"]!["paths"]![0] = "/other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => CosmosMigrationGeneration.OpenAsync(db, fixture.Mapping, generation.Generation));
    }

    [Fact]
    public async Task Canonical_size_limit_is_inclusive_and_checked_before_io()
    {
        using var client = CreateClient(new Handler(store));
        var generation = await CosmosMigrationGeneration.CreateAsync(client.GetDatabase("test"), fixture.Mapping);
        const int limit = 4096;
        var capacity = limit - """{"Id":"17","RegionCode":""}"""u8.Length;
        await Assert.ThrowsAsync<InvalidOperationException>(() => generation.WriteAsync("17", Summary(new string('a', capacity + 1))));
        Assert.Null(store.Item);
        await generation.WriteAsync("17", Summary(new string('a', capacity)));
        Assert.NotNull(store.Item);
    }

    [Theory]
    [InlineData("mapping", null)]
    [InlineData("mapping", "\"different\"")]
    [InlineData("id", null)]
    [InlineData("id", "\"wrong-address\"")]
    [InlineData("summary", null)]
    [InlineData("summary", "{}")]
    [InlineData("summary", "false")]
    [InlineData("mapping", "17")]
    [InlineData("summary", """{"Id":17,"RegionCode":"WEST"}""")]
    [InlineData("summary", """{"Id":null,"RegionCode":"WEST"}""")]
    [InlineData("summary", """{"Id":"17"}""")]
    public async Task Corrupt_conflict_reads_fail_closed(string field, string? replacement)
    {
        using var client = CreateClient(new Handler(store));
        var generation = await CosmosMigrationGeneration.CreateAsync(client.GetDatabase("test"), fixture.Mapping);
        await generation.WriteAsync("17", Summary());
        if (replacement is null) store.Item!.Remove(field);
        else store.Item![field] = JsonNode.Parse(replacement);
        await Assert.ThrowsAsync<InvalidOperationException>(() => generation.WriteAsync("17", Summary()));
        Assert.Equal(1, store.Reads);
    }

    sealed class Store
    {
        internal JsonObject? Metadata;
        internal JsonObject? Item;
        internal bool LoseAcknowledgement;
        internal int Reads;
    }

    // Preserve only provider state across SDK client lifetimes. A lost reply occurs after storing the request.
    sealed class Handler(Store store) : RequestHandler
    {
        public override async Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri.ToString();
            if (request.Method == HttpMethod.Post)
            {
                var body = (await JsonNode.ParseAsync(request.Content, cancellationToken: cancellationToken))!.AsObject();
                if (path == "dbs/test")
                {
                    Assert.Null(store.Metadata);
                    store.Metadata = body;
                    return Reply(HttpStatusCode.Created, body);
                }
                Assert.EndsWith("/colls/" + store.Metadata!["id"]!.GetValue<string>(), path);
                if (store.Item is not null) return new(HttpStatusCode.Conflict);
                store.Item = body;
                if (store.LoseAcknowledgement) throw new IOException("Reply lost after commit.");
                return Reply(HttpStatusCode.Created, body);
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("/colls/" + store.Metadata!["id"]!.GetValue<string>(), path);
            if (!path.Contains("/docs/", StringComparison.Ordinal)) return Reply(HttpStatusCode.OK, store.Metadata);
            store.Reads++;
            return Reply(HttpStatusCode.OK, store.Item!);
        }

        static ResponseMessage Reply(HttpStatusCode status, JsonObject body) =>
            new(status) { Content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body)) };
    }
}
