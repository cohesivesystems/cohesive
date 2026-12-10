using Cohesive.Storage.Materialization;
using Elastic.Clients.Elasticsearch;

namespace Cohesive.Adapters.Elastic;

/// <summary>One complete ranked page per key, published by an atomic generation alias swap.
/// The alias and its generation-index namespace must be owned by this publication.</summary>
public sealed class ElasticPerInputPages<TRow>(ElasticsearchClient client, string alias) :
    ElasticPerInputDocuments<TRow[], ElasticPerInputPages<TRow>.Page>(client, alias, static (_, rows) => new(rows))
{
    /// <summary>Wire document containing one complete page.</summary>
    public sealed record Page(TRow[] Rows);
}
