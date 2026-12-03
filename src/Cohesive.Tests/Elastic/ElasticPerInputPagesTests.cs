using Cohesive.Adapters.Elastic;
using Cohesive.Storage.Materialization;
using Elastic.Clients.Elasticsearch;

namespace Cohesive.Tests.Elastic;

public sealed class ElasticPerInputPagesTests
{
    sealed class NativeFactAttribute : FactAttribute
    {
        public NativeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("COHESIVE_ELASTIC_TEST_URL") is null)
                Skip = "Requires a disposable Elasticsearch node.";
        }
    }

    public sealed record WarehousePage(string Location, int[] Items);

    [NativeFact]
    public async Task ProjectsWarehouseDocumentAndReadsTheActiveGeneration()
    {
        var client = new ElasticsearchClient(new Uri(Environment.GetEnvironmentVariable("COHESIVE_ELASTIC_TEST_URL")!));
        var alias = "warehouse-" + Guid.NewGuid().ToString("N");
        var target = new ElasticPerInputDocuments<int[], WarehousePage>(client, alias, (key, rows) => new(key, rows));
        var first = new MaterializationGenerationId("one");
        var next = new MaterializationGenerationId("two");
        await Assert.ThrowsAsync<ElasticMaterializationTransportException>(() => target.ReadAsync("A"));
        await target.EnsureGenerationAsync(first, default);
        await target.ReplaceAsync(first, "A", [3, 2], default);
        await target.PromoteAsync(null, first, default);
        var external = await client.GetAsync<WarehousePage>(alias, "A");
        Assert.Equal("A", external.Source!.Location);
        Assert.Equal([3, 2], external.Source.Items);
        Assert.Null(await target.ReadAsync("unknown"));
        await target.EnsureGenerationAsync(next, default);
        await target.ReplaceAsync(next, "A", [1], default);
        var before = await target.ReadAsync("A");
        Assert.Equal([3, 2], before!.Items);
        await target.PromoteAsync(first, next, default);
        var after = await target.ReadAsync("A");
        Assert.Equal([1], after!.Items);
    }

    [NativeFact]
    public async Task EmptyGenerationCutoverReplaysAndRejectsStalePublisher()
    {
        var client = new ElasticsearchClient(new Uri(Environment.GetEnvironmentVariable("COHESIVE_ELASTIC_TEST_URL")!));
        var alias = "pages-" + Guid.NewGuid().ToString("N");
        var target = new ElasticPerInputPages<int>(client, alias);
        var one = new MaterializationGenerationId("g1");
        var two = new MaterializationGenerationId("g2");
        await target.EnsureGenerationAsync(one, default);
        await target.EnsureGenerationAsync(two, default);
        await target.ReplaceAsync(one, "A", [1, 2], default);
        await target.PromoteAsync(null, one, default);
        var live = await client.GetAsync<ElasticPerInputPages<int>.Page>(alias, "A");
        Assert.Equal([1, 2], live.Source!.Rows);
        await target.PromoteAsync(one, two, default);
        await target.PromoteAsync(one, two, default);
        Assert.False((await client.GetAsync<ElasticPerInputPages<int>.Page>(alias, "A")).Found);
        await Assert.ThrowsAsync<InvalidOperationException>(() => target.PromoteAsync(null, one, default));
    }
}
