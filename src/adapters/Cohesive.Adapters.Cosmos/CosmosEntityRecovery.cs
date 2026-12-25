using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Storage;
using Microsoft.Azure.Cosmos;

namespace Cohesive.Adapters.Cosmos;

public sealed partial class CosmosEntityOutboxRepository
{
    readonly RecoveryBinding? recovery;

    /// <summary>Offline private stream repair for this repository.</summary>
    /// <exception cref="InvalidOperationException">Recovery was not configured.</exception>
    public IEntityRecovery Recovery => recovery ?? throw new InvalidOperationException("Missing recovery convention.");

    /// <summary>Enroll existing subjects in a quiescent logical partition in bounded pages.</summary>
    /// <remarks>Each document commits independently. Rerun after interruption before admitting traffic.</remarks>
    /// <param name="partition">Logical partition to migrate.</param>
    /// <param name="cancellationToken">Cancellation between or during native operations.</param>
    /// <returns>The number of newly enrolled subjects.</returns>
    /// <exception cref="InvalidOperationException">Recovery is disabled or enrollment cannot make progress.</exception>
    public async Task<int> EnrollRecoveryPartitionAsync(string partition, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        _ = Recovery;
        var query = new QueryDefinition("""
            SELECT TOP 100 VALUE c.observationId FROM c
            WHERE c.documentKind = @kind AND c.observationType = @type
              AND NOT IS_DEFINED(c.recoveryPosition)
            """).WithParameter("@kind", EntityDocumentKind).WithParameter("@type", EntityType);
        var total = 0;
        while (true)
        {
            // A write changes query membership. Drain one bounded result and start a fresh query.
            using var pages = container.GetItemQueryIterator<string>(query,
                requestOptions: new QueryRequestOptions { PartitionKey = new(partition) });
            List<string> pending = [];
            while (pages.HasMoreResults)
                pending.AddRange(await pages.ReadNextAsync(cancellationToken).ConfigureAwait(false));
            if (pending.Count == 0) return total;
            var previous = total;
            foreach (var id in pending)
                if (await EnrollRecoveryAsync(partition, id, cancellationToken).ConfigureAwait(false))
                    total = checked(total + 1);
            if (total == previous)
                throw new InvalidOperationException("Recovery enrollment did not advance. Confirm session consistency.");
        }
    }

    /// <summary>Enroll an existing document before allowing traffic. New documents enroll on creation.</summary>
    /// <param name="partition">Logical partition of the current entity.</param>
    /// <param name="id">Business identifier, independent of the item ID selector.</param>
    /// <param name="cancellationToken">Cancellation before the native batch commits.</param>
    /// <returns>True for a new enrollment, false for an already enrolled subject.</returns>
    /// <exception cref="InvalidOperationException">Recovery is disabled, the subject is absent, or the batch fails.</exception>
    public async Task<bool> EnrollRecoveryAsync(string partition, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var binding = recovery ?? throw new InvalidOperationException("Missing recovery convention.");
        var context = OperationContext.Create(cancellationToken: cancellationToken);
        var current = await QueryEntityDocumentAsync(context, id, partition).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Cannot enroll an absent subject.");
        if (current.RecoveryPosition is not null)
        {
            await binding.VerifyAsync(current, cancellationToken).ConfigureAwait(false);
            return false;
        }
        if (string.IsNullOrWhiteSpace(current.ETag))
            throw new InvalidOperationException("Enrollment requires an entity ETag.");
        var batch = container.CreateTransactionalBatch(new(partition));
        var opening = binding.Append(batch, current, null);
        batch.ReplaceItem(current.Id, opening, new() { IfMatchEtag = current.ETag });
        await RecoveryBinding.CommitAsync(batch, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // The private item wraps the complete storage document, including its audit
    // cursor and semantic version. Never give these records an entity/outbox discriminator.
    sealed record Replacement(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("partitionKey")] string Partition,
        [property: JsonPropertyName("recoveryStream")] string Stream,
        [property: JsonPropertyName("position")] long Position,
        [property: JsonPropertyName("image")] CosmosObservationContainerDocument Image);

    sealed class RecoveryBinding(CosmosEntityOutboxRepository owner) : IEntityRecovery
    {
        static readonly JsonSerializerOptions Comparison = EntityStorageJson.CreateOptions();

        string Stream(string id) => "recovery-" + Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { owner.EntityType, id })));

        static string Key(string stream, long position) =>
            stream + "-" + position.ToString(System.Globalization.CultureInfo.InvariantCulture);

        internal CosmosObservationContainerDocument Append(TransactionalBatch batch,
            CosmosObservationContainerDocument next, CosmosObservationContainerDocument? current)
        {
            var position = current is null ? 1 : checked((current.RecoveryPosition
                ?? throw new InvalidOperationException("Enroll existing subjects before writing.")) + 1);
            if (position > MaximumExactObservationVersion)
                throw new InvalidOperationException("Recovery stream position exhausted.");
            var stream = Stream(next.ObservationId);
            var image = next with { RecoveryPosition = position, ETag = null };
            batch.CreateItem(new Replacement(Key(stream, position), next.PartitionKey, stream, position, image));
            return image;
        }

        static void Match(CosmosObservationContainerDocument current, CosmosObservationContainerDocument image)
        {
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(current with { ETag = null }, Comparison),
                    JsonSerializer.SerializeToElement(image, Comparison)))
                throw new InvalidOperationException("Entity differs from its retained replacement.");
        }

        async Task<CosmosObservationContainerDocument> ReadAsync(string partition, string id, long position, CancellationToken ct)
        {
            var stream = Stream(id);
            var key = Key(stream, position);
            var result = await owner.container.ReadItemAsync<Replacement>(key, new(partition), cancellationToken: ct)
                .ConfigureAwait(false);
            var entry = result.Resource;
            var image = entry.Image;
            if (entry.Id != key || entry.Position != position || entry.Stream != stream || entry.Partition != partition
                || image is null || image.ObservationId != id || image.ObservationType != owner.EntityType
                || image.DocumentKind != owner.EntityDocumentKind || image.RecoveryPosition != position
                || image.PartitionKey != partition || image.ETag is not null
                || owner.itemIdSelector(owner.BuildObservation(image)) != image.Id)
                throw new InvalidOperationException("Incompatible recovery replacement.");
            return image;
        }

        internal async Task VerifyAsync(CosmosObservationContainerDocument current, CancellationToken ct)
        {
            if (current.RecoveryPosition is not > 0 || string.IsNullOrEmpty(current.ETag))
                throw new InvalidOperationException("Enroll existing subjects before writing.");
            var previous = await ReadAsync(current.PartitionKey, current.ObservationId, current.RecoveryPosition.Value, ct)
                .ConfigureAwait(false);
            Match(current, previous);
            // The ETag on the entity and create-only next position fence concurrent writers.
        }

        async Task<long> LastAsync(string partition, string id, CancellationToken ct)
        {
            var query = new QueryDefinition("SELECT VALUE c.position FROM c WHERE c.recoveryStream = @stream")
                .WithParameter("@stream", Stream(id));
            using var pages = owner.container.GetItemQueryIterator<long>(query,
                requestOptions: new QueryRequestOptions { PartitionKey = new(partition) });
            var seen = new HashSet<long>();
            while (pages.HasMoreResults)
                foreach (var value in await pages.ReadNextAsync(ct).ConfigureAwait(false))
                    if (value <= 0 || !seen.Add(value))
                        throw new InvalidOperationException("Invalid recovery position.");
            if (seen.Count == 0 || seen.Max() != seen.Count)
                throw new InvalidOperationException("Missing recovery stream or interior gap.");
            return seen.Count;
        }

        public async Task<int> RestoreAsync(string partition, IReadOnlyList<string> ids, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(partition);
            ArgumentNullException.ThrowIfNull(ids);
            var keys = ids.ToArray();
            if (keys.Length is 0 or > 100 || keys.Any(string.IsNullOrWhiteSpace)
                || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
                throw new ArgumentException("Expected 1–100 distinct subjects.", nameof(ids));
            var ct = cancellationToken;
            var context = OperationContext.Create(cancellationToken: ct);
            var batch = owner.container.CreateTransactionalBatch(new(partition));
            var missing = 0;
            foreach (var id in keys)
            {
                var position = await LastAsync(partition, id, ct).ConfigureAwait(false);
                var image = await ReadAsync(partition, id, position, ct).ConfigureAwait(false);
                var current = await owner.QueryEntityDocumentAsync(context, id, partition).ConfigureAwait(false);
                if (current is not null) Match(current, image);
                else
                {
                    batch.CreateItem(image);
                    missing++;
                }
            }
            if (missing > 0) await CommitAsync(batch, ct).ConfigureAwait(false);
            return missing;
        }

        internal static async Task CommitAsync(TransactionalBatch batch, CancellationToken ct)
        {
            using var result = await batch.ExecuteAsync(ct).ConfigureAwait(false);
            if (!result.IsSuccessStatusCode)
                throw new InvalidOperationException($"Recovery batch failed with status {result.StatusCode}.");
        }
    }
}
