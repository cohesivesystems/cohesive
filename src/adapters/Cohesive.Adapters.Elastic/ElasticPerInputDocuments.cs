using Cohesive.Storage.Materialization;
using Elastic.Clients.Elasticsearch;

namespace Cohesive.Adapters.Elastic;

/// <summary>Projects each input and its value to a typed document, published by an atomic generation alias swap.
/// The alias and its generation-index namespace must be owned by this publication.</summary>
public class ElasticPerInputDocuments<TValue, TDocument>(ElasticsearchClient client, string alias, Func<string, TValue, TDocument> project) :
    IPerInputIndexTarget<string, TValue> where TDocument : class
{
    /// <inheritdoc />
    public MaterializationTargetId Id { get; } = new(ElasticMaterializationPhysicalNames.RequireConcreteAlias(alias, nameof(alias)));
    readonly Func<string, TValue, TDocument> projectDocument = project ?? throw new ArgumentNullException(nameof(project));

    /// <summary>Reads through the published alias. A missing document returns null; a missing alias or failed request is an error.</summary>
    public async Task<TDocument?> ReadAsync(string input, CancellationToken ct = default)
    {
        var result = await client.GetAsync<TDocument>(Id.Value, input, ct);
        if (result.ApiCallDetails.HttpStatusCode == 404 && result.ElasticsearchServerError is null && !result.Found)
            return null;
        if (!result.IsValidResponse || result.Source is null)
            throw Failure(result.ApiCallDetails.HttpStatusCode, "read-document");
        return result.Source;
    }

    readonly ElasticsearchMaterializationTransport transport = new(client);

    string Index(MaterializationGenerationId generation) =>
        ElasticMaterializationPhysicalNames.RequireConcreteIndex($"{Id.Value}-{generation.Value}", nameof(generation));

    /// <inheritdoc />
    public async Task EnsureGenerationAsync(MaterializationGenerationId generation, CancellationToken ct)
    {
        var name = Index(generation);
        var exists = await client.Indices.ExistsAsync(name, ct);
        if (exists.Exists) return;
        if (exists.ApiCallDetails.HttpStatusCode != 404) throw Failure(exists.ApiCallDetails.HttpStatusCode, "inspect-index");
        var created = await client.Indices.CreateAsync(name, ct);
        if (!created.IsValidResponse && created.ElasticsearchServerError?.Error.Type != "resource_already_exists_exception")
            throw Failure(created.ApiCallDetails.HttpStatusCode, "create-index", created.ElasticsearchServerError?.Error.Type);
    }

    /// <inheritdoc />
    public async Task ReplaceAsync(MaterializationGenerationId generation, string input, TValue value, CancellationToken ct)
    {
        var result = await client.IndexAsync(projectDocument(input, value), i => i.Index(Index(generation)).Id(input), ct);
        if (!result.IsValidResponse) throw Failure(result.ApiCallDetails.HttpStatusCode, "write-page", result.ElasticsearchServerError?.Error.Type);
    }

    /// <inheritdoc />
    public async Task PromoteAsync(MaterializationGenerationId? previous, MaterializationGenerationId next, CancellationToken ct)
    {
        var state = await transport.InspectAliasesAsync([Id.Value], 64 * 1024, ct);
        if (state.Bindings.Any(b => b.Filter.Length != 0 || b.IsHidden == true || b.Routing != null
            || b.SearchRouting != null || b.IndexRouting != null))
            throw new InvalidOperationException($"Unexpected routing or filter on index alias '{Id.Value}'.");
        var bound = state.Bindings.Select(binding => binding.Index).ToArray();
        if (bound is [var current] && current == Index(next)) return;
        if (previous.HasValue ? bound.Length != 1 || bound[0] != Index(previous.Value) : bound.Length != 0)
            throw new InvalidOperationException($"Unexpected active index for '{Id.Value}'.");
        var result = previous is { } old
            ? await client.Indices.UpdateAliasesAsync(u => u.Actions(
                a => a.Remove(r => r.Index(Index(old)).Alias(Id.Value).MustExist(true)),
                a => a.Add(r => r.Index(Index(next)).Alias(Id.Value))), ct)
            : await client.Indices.UpdateAliasesAsync(u => u.Actions(a => a.Add(r => r.Index(Index(next)).Alias(Id.Value))), ct);
        if (!result.IsValidResponse || !result.Acknowledged) throw Failure(result.ApiCallDetails.HttpStatusCode, "promote-index", result.ElasticsearchServerError?.Error.Type);
    }

    static ElasticMaterializationTransportException Failure(int? status, string operation, string? errorType = null) =>
        new(status, "elasticsearch.perInputIndex", errorType == "cluster_block_exception" ||
            status is null || ElasticMaterializationRetryPolicy.IsRetryableStatus(status.Value),
            $"Elasticsearch did not acknowledge {operation} (status {status?.ToString() ?? "unavailable"}).");
}
