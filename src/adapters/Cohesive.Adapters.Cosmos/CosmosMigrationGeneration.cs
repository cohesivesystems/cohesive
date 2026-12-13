using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Migrations;
using Cohesive.Storage.Materialization;
using Microsoft.Azure.Cosmos;

namespace Cohesive.Adapters.Cosmos;

/// <summary>One isolated, create-only migration container. The caller owns the client and excludes other writers during scans.</summary>
public sealed class CosmosMigrationGeneration
{
    const string PartitionPath = "/id";
    const int MaximumSummaryBytes = 4 * 1024;
    readonly Container container;
    readonly SchemaMappingDocument mapping;
    readonly string fingerprint;

    CosmosMigrationGeneration(Container container, SchemaMappingDocument mapping, string fingerprint)
    {
        this.container = container;
        this.mapping = mapping;
        this.fingerprint = fingerprint;
    }

    /// <summary>Accumulated scan request charge on this single-reader generation.</summary>
    public double ReadRequestUnits { get; private set; }

    /// <summary>Fresh physical container identity, unique within the supplied database.</summary>
    public MaterializationGenerationId Generation => new(container.Id);

    /// <summary>Allocates an isolated container with the encoded logical identity as partition key.</summary>
    /// <param name="database">Caller-owned database with permission to create containers.</param>
    /// <param name="mapping">Pinned mapping for all writes and reads.</param>
    /// <param name="cancellationToken">Cancels allocation.</param>
    /// <returns>A new empty generation. Retirement remains the database owner's responsibility.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="CosmosException">Container creation failed.</exception>
    public static async Task<CosmosMigrationGeneration> CreateAsync(Database database, SchemaMappingDocument mapping,
        CancellationToken cancellationToken = default)
    {
        var fingerprint = mapping.Fingerprint();
        var response = await database.CreateContainerAsync(new ContainerProperties($"{Prefix(fingerprint)}{Guid.NewGuid():N}", PartitionPath),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(response.Container, mapping, fingerprint);
    }

    static string Prefix(string fingerprint) => $"migration-{fingerprint}-";

    /// <summary>Reopens a generation created for this exact mapping without provisioning a replacement.</summary>
    /// <param name="database">Original caller-owned database.</param>
    /// <param name="mapping">Pinned mapping used at allocation.</param>
    /// <param name="generation">Persisted container identity returned by <see cref="Generation"/>.</param>
    /// <param name="cancellationToken">Cancels metadata lookup.</param>
    /// <returns>A handle for resuming writes or scanning the existing generation.</returns>
    /// <exception cref="InvalidOperationException">The identity, partition policy, TTL or uniqueness policy is incompatible.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="CosmosException">The container is missing or metadata lookup failed.</exception>
    public static async Task<CosmosMigrationGeneration> OpenAsync(Database database, SchemaMappingDocument mapping,
        MaterializationGenerationId generation, CancellationToken cancellationToken = default)
    {
        var fingerprint = mapping.Fingerprint();
        var prefix = Prefix(fingerprint);
        if (generation.Value is not { } id || !id.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(id.AsSpan(prefix.Length), "N", out var suffix) || id != $"{prefix}{suffix:N}")
            throw new InvalidOperationException("Generation identity does not match the mapping fingerprint.");
        var container = database.GetContainer(id);
        var properties = (await container.ReadContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Resource;
        if (properties.Id != id || properties.PartitionKeyPaths.Count != 1 || properties.PartitionKeyPath != PartitionPath
            || properties.DefaultTimeToLive is not null || properties.UniqueKeyPolicy.UniqueKeys.Count != 0)
            throw new InvalidOperationException("Expected an isolated /id generation without TTL or additional unique keys.");
        return new(container, mapping, fingerprint);
    }

    /// <summary>Deletes this entire generation. The owner must first retire all readers and writers and exclude container reuse.</summary>
    /// <param name="cancellationToken">Cancels the deletion request.</param>
    /// <returns>Completes when Cosmos acknowledges deletion.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="CosmosException">Deletion failed or the generation no longer exists.</exception>
    public async Task DeleteAsync(CancellationToken cancellationToken = default) =>
        await container.DeleteContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>Creates a summary or confirms an equivalent replay after an ambiguous acknowledgement.</summary>
    /// <param name="key">Logical root identity.</param>
    /// <param name="value">Complete target observation up to 4 KiB canonical JSON.</param>
    /// <param name="cancellationToken">Cancels the write or replay read.</param>
    /// <returns>Request units consumed by the write and any conflict read.</returns>
    /// <exception cref="InvalidOperationException">Identity, size or replay content differs from the contract.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="CosmosException">A provider operation failed.</exception>
    public async Task<double> WriteAsync(string key, ObservationValue value, CancellationToken cancellationToken = default)
    {
        var summary = Admit(value);
        if (summary.Key != key) throw new InvalidOperationException("Summary identity differs from root.");
        var id = Address(key);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("id", id);
            writer.WriteString("mapping", fingerprint);
            writer.WritePropertyName("summary");
            writer.WriteRawValue(summary.Json.Span);
            writer.WriteEndObject();
        }
        stream.Position = 0;
        var partition = new PartitionKey(id);
        using var response = await container.CreateItemStreamAsync(stream, partition, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Conflict)
        {
            response.EnsureSuccessStatusCode();
            return response.Headers.RequestCharge;
        }
        using var existing = await container.ReadItemStreamAsync(id, partition, cancellationToken: cancellationToken).ConfigureAwait(false);
        existing.EnsureSuccessStatusCode();
        using var document = await ParseAsync(existing.Content, cancellationToken).ConfigureAwait(false);
        var stored = Decode(document.RootElement);
        if (stored.Key != key || !stored.Json.Span.SequenceEqual(summary.Json.Span))
            throw new InvalidOperationException($"Conflicting summary replay for '{key}'.");
        return response.Headers.RequestCharge + existing.Headers.RequestCharge;
    }

    /// <summary>Enumerates the entire candidate container independently of the expected keys.</summary>
    /// <remarks>Streaming validation can yield a prefix before a malformed document or item beyond
    /// the ceiling raises an error. Accept the generation only after successful exhaustion.</remarks>
    /// <param name="maximumItems">Inclusive item ceiling for the full scan.</param>
    /// <param name="cancellationToken">Cancels provider reads.</param>
    /// <returns>Validated logical keys and values in provider order.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The ceiling is not positive.</exception>
    /// <exception cref="InvalidOperationException">A document violates the mapping or the scan exceeds its limit.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="CosmosException">A page read failed.</exception>
    public async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> ScanAsync(int maximumItems = MigrationReference.DefaultMaximumRoots,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        using var iterator = container.GetItemQueryStreamIterator(requestOptions: new QueryRequestOptions { MaxItemCount = MigrationTransferLimits.DefaultPageSize });
        var count = 0;
        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            ReadRequestUnits += response.Headers.RequestCharge;
            using var page = await ParseAsync(response.Content, cancellationToken).ConfigureAwait(false);
            var documents = Require(page.RootElement, "Documents", JsonValueKind.Array);
            foreach (var document in documents.EnumerateArray())
            {
                if (++count > maximumItems) throw new InvalidOperationException("Candidate scan exceeded its limit.");
                var summary = Decode(document);
                yield return new(summary.Key, summary.Value);
            }
        }
    }

    static async Task<JsonDocument> ParseAsync(Stream stream, CancellationToken cancellationToken)
    {
        try { return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false); }
        catch (JsonException error) { throw new InvalidOperationException("Malformed Cosmos migration JSON.", error); }
    }

    static JsonElement Require(JsonElement parent, string name, JsonValueKind kind) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var property) && property.ValueKind == kind
            ? property : throw new InvalidOperationException($"Expected '{name}' of kind {kind} in Cosmos migration data.");

    readonly record struct Summary(string Key, ObservationValue Value, ReadOnlyMemory<byte> Json);

    Summary Decode(JsonElement document)
    {
        if (Require(document, "mapping", JsonValueKind.String).GetString() != fingerprint)
            throw new InvalidOperationException("Candidate mapping fingerprint mismatch.");
        var payload = Require(document, "summary", JsonValueKind.Object);
        var summary = Admit(ObservationValue.FromJsonElement(payload));
        if (Require(document, "id", JsonValueKind.String).GetString() != Address(summary.Key))
            throw new InvalidOperationException("Candidate address mismatch.");
        return summary;
    }

    Summary Admit(ObservationValue value)
    {
        if (value.Kind != ObservationValueKind.Object || !value.TryGetProperty(mapping.TargetIdentity.Value, out var identity)
            || identity.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(identity.String))
            throw new InvalidOperationException($"Summary requires nonempty string identity '{mapping.TargetIdentity}'.");
        Observation admitted;
        try { admitted = Observation.Create(mapping.Domain, value); }
        catch (ArgumentException error) { throw new InvalidOperationException("Invalid target summary.", error); }
        var payload = new ArrayBufferWriter<byte>();
        CanonicalJsonWriter.WriteCanonicalObservationValue(payload, admitted.Value);
        if (payload.WrittenCount > MaximumSummaryBytes) throw new InvalidOperationException("Summary exceeds 4 KiB.");
        return new(identity.String, admitted.Value, payload.WrittenMemory);
    }

    string Address(string key) => CosmosMaterializationIdentity.ComputeReferenceFingerprint([fingerprint, key]);
}
