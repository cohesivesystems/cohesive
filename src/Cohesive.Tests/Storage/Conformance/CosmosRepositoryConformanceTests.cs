using Cohesive.Adapters.Cosmos;
using Cohesive.ExecutionKernel.TestFixtures.Storage;
using Cohesive.Storage;
using Microsoft.Azure.Cosmos;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class CosmosRepositoryConformanceTests
{
    const string ConnectionVariable = "COSMOS_ENTITY_TRANSITION_OPERATION_CONNECTION_STRING";

    [CosmosTheory]
    [MemberData(nameof(EntityRepositoryConformance.AllCases), MemberType = typeof(EntityRepositoryConformance))]
    public Task Conforms(RepositoryProbe probe) => WithContainer(async container =>
    {
        var repository = Repository(container, RunControlFixture.Entity);
        await EntityRepositoryConformance.Verify(repository, probe);
    });

    [CosmosTheory]
    [InlineData(RepositoryProbe.DirectOutbox)]
    [InlineData(RepositoryProbe.OperationReceipt)]
    [InlineData(RepositoryProbe.ReceiptRace)]
    public Task EntityAuditCommitsOnceWithReceiptsAndOutbox(RepositoryProbe probe) => WithContainer(async container =>
    {
        var control = new DomainModelBuilder().Entity<RunControl>("adoption/run-control");
        var repository = Repository(container, control.Definition).WithAudit(EntityAudit.For(control).Field(x => x.Status));
        await EntityRepositoryConformance.Verify(repository, probe);
        var timeline = await repository.Audit.ReadAsync("tenant/a", "run/1");
        // The receipt probe advances the entity again before replaying the original receipt.
        string[] expected = probe == RepositoryProbe.OperationReceipt
            ? ["Status scheduled → running", "Status running → completed"]
            : ["Status scheduled → running"];
        Assert.Equal(expected, timeline!.Changes.Select(c => c.Summary));
    });

    static CosmosEntityOutboxRepository Repository(Container container, Cohesive.Transitions.Model.EntityDefinition entity)
    {
        var policy = new EntityPartitionKeyPolicy("adoption tenant",
            static (_, row) => row.Observation.GetField(nameof(RunControl.Tenant)).GetRequiredString(),
            static (_, _) => "tenant/a");
        return new CosmosEntityOutboxRepository(entity, container, partitionKeyPolicy: policy,
            itemIdSelector: static row => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(row.EntityId.Value))));
    }

    internal static async Task WithContainer(Func<Container, Task> test)
    {
        var serializerOptions = EntityStorageJson.CreateOptions();
        // Cosmos adds service-owned fields such as _rid and _ts to its outer item document.
        serializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip;
        using var client = new CosmosClient(Environment.GetEnvironmentVariable(ConnectionVariable), new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            // Explicit storage-only profile: plain observation JSON cannot retain binary values or scalar kinds.
            // Relation bindings that expect raw scalar paths cannot consume these tagged observation bodies.
            Serializer = new CosmosSystemTextJsonSerializer(serializerOptions),
            // Local emulator certificates are self-signed. Remote test services retain normal validation.
            HttpClientFactory = static () => new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = static (request, _, _, errors) =>
                    errors == System.Net.Security.SslPolicyErrors.None || request.RequestUri?.IsLoopback == true
            })
        });
        var database = (await client.CreateDatabaseAsync("cohesive-conformance-" + Guid.NewGuid().ToString("N"))).Database;
        try
        {
            var container = (await database.CreateContainerAsync(new ContainerProperties("entities", "/partitionKey"))).Container;
            await test(container);
        }
        finally { await database.DeleteAsync(); }
    }

    [Fact]
    public void DefaultProfileRejectsBinaryObservationBodies()
    {
        var serializer = new CosmosSystemTextJsonSerializer();
        Assert.Throws<InvalidOperationException>(() => serializer.ToStream(RunControlFixture.Write(RunControlFixture.Initial()).Entity));
    }

    internal sealed class CosmosTheoryAttribute : TheoryAttribute
    {
        public CosmosTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = $"Set {ConnectionVariable} to run Cosmos repository conformance.";
        }
    }
}
