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
