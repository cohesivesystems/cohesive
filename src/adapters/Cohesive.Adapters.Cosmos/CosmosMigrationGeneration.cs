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
    /// <exception cref="CosmosException">Container creation failed.</exception>
    public static async Task<CosmosMigrationGeneration> CreateAsync(Database database, SchemaMappingDocument mapping,
        CancellationToken cancellationToken = default)
    {
        var fingerprint = mapping.Fingerprint();
        var response = await database.CreateContainerAsync(new ContainerProperties($"migration-{Guid.NewGuid():N}", "/id"),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(response.Container, mapping, fingerprint);
    }

    /// <summary>Creates a summary or confirms an equivalent replay after an ambiguous acknowledgement.</summary>
    /// <param name="key">Logical root identity.</param>
    /// <param name="value">Complete target observation up to 4 KiB canonical JSON.</param>
    /// <param name="cancellationToken">Cancels the write or replay read.</param>
    /// <returns>Request units consumed by the write and any conflict read.</returns>
    /// <exception cref="InvalidOperationException">Identity, size or replay content differs from the contract.</exception>
    /// <exception cref="CosmosException">A provider operation failed.</exception>
    public async Task<double> WriteAsync(string key, ObservationValue value, CancellationToken cancellationToken = default)
    {
        var id = Address(key, value);
        var payload = new ArrayBufferWriter<byte>();
        CanonicalJsonWriter.WriteCanonicalObservationValue(payload, value);
        if (payload.WrittenCount > 4096) throw new InvalidOperationException("Summary exceeds 4 KiB.");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("id", id);
            writer.WriteString("mapping", fingerprint);
            writer.WritePropertyName("summary");
            writer.WriteRawValue(payload.WrittenSpan);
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
        using var document = await JsonDocument.ParseAsync(existing.Content, cancellationToken: cancellationToken).ConfigureAwait(false);
        var stored = Decode(document.RootElement);
        if (stored.Key != key || !stored.Value.Equals(value))
            throw new InvalidOperationException($"Conflicting summary replay for '{key}'.");
        return response.Headers.RequestCharge + existing.Headers.RequestCharge;
    }

    /// <summary>Enumerates the entire candidate container independently of the expected keys.</summary>
    /// <param name="maximumItems">Inclusive item ceiling for the full scan.</param>
    /// <param name="cancellationToken">Cancels provider reads.</param>
    /// <returns>Validated logical keys and values in provider order.</returns>
    /// <exception cref="InvalidOperationException">A document violates the mapping or the scan exceeds its limit.</exception>
    /// <exception cref="CosmosException">A page read failed.</exception>
    public async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> ScanAsync(int maximumItems = 1000,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        using var iterator = container.GetItemQueryStreamIterator(requestOptions: new QueryRequestOptions { MaxItemCount = 100 });
        var count = 0;
        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            ReadRequestUnits += response.Headers.RequestCharge;
            using var page = await JsonDocument.ParseAsync(response.Content, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var document in page.RootElement.GetProperty("Documents").EnumerateArray())
            {
                if (++count > maximumItems) throw new InvalidOperationException("Candidate scan exceeded its limit.");
                yield return Decode(document);
            }
        }
    }

    KeyValuePair<string, ObservationValue> Decode(JsonElement document)
    {
        var value = ObservationValue.FromJsonElement(document.GetProperty("summary"));
        var key = value.GetProperty(mapping.TargetIdentity.Value).String!;
        if (document.GetProperty("mapping").GetString() != fingerprint || document.GetProperty("id").GetString() != Address(key, value))
            throw new InvalidOperationException("Candidate address or mapping mismatch.");
        return new(key, value);
    }

    string Address(string key, ObservationValue value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var admitted = Observation.Create(mapping.Domain, value);
        if (admitted.Value.GetProperty(mapping.TargetIdentity.Value).String != key)
            throw new InvalidOperationException("Summary identity differs from root.");
        return CosmosMaterializationIdentity.ComputeReferenceFingerprint([fingerprint, key]);
    }
}
