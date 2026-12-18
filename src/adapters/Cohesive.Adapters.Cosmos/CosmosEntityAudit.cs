using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Storage;
using Microsoft.Azure.Cosmos;

namespace Cohesive.Adapters.Cosmos;

public sealed partial class CosmosEntityOutboxRepository
{
    AuditBinding? Capture { get; set; }

    /// <summary>Reader for this repository's committed snapshots.</summary>
    /// <exception cref="InvalidOperationException">The repository has no audit policy.</exception>
    public IEntityAuditReader Audit => Capture ?? throw new InvalidOperationException("Bind an audit convention first.");

    /// <summary>Return an enrolled repository. Route all writers through it before serving reads.</summary>
    /// <typeparam name="T">Mapped entity type.</typeparam>
    /// <param name="convention">Ordered visible fields of this exact entity.</param>
    /// <returns>A new repository retaining the same container and selectors.</returns>
    /// <exception cref="ArgumentException">The entity or document discriminator is incompatible.</exception>
    /// <exception cref="NotSupportedException">Direct writer capture was requested.</exception>
    public CosmosEntityOutboxRepository WithAudit<T>(EntityAudit<T> convention) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(convention);
        if (!ReferenceEquals(convention.Entity.Definition, entityDefinition))
            throw new ArgumentException("Audit must target the mapped entity.", nameof(convention));
        convention.Policy.ValidateBinding(AuditWriterCoverage.Repository);
        if (options.EntityDocumentKind == AuditBinding.Kind || options.OutboxDocumentKind == AuditBinding.Kind
            || options.TransitionOperationReceiptDocumentKind == AuditBinding.Kind)
            throw new ArgumentException("Reserved audit document kind.");
        var enrolled = new CosmosEntityOutboxRepository(entityDefinition, container, itemIdSelector: itemIdSelector,
            options: options, partitionKeyPolicy: partitionKeyPolicy, identityField: IdentityField);
        enrolled.Capture = new(enrolled, convention.Policy);
        return enrolled;
    }

    /// <summary>Stage a fenced replacement and its audit records in a caller-owned native batch.</summary>
    /// <remarks>Use this repository's container and partition. Stage each subject once with its final state.
    /// Discard the batch on error. The caller executes the batch and checks the native result.</remarks>
    /// <param name="context">Operation context and cancellation.</param>
    /// <param name="batch">Batch for the subject's partition in this container.</param>
    /// <param name="write">Final state with a required expected concurrency token.</param>
    /// <returns>Completion of staging only.</returns>
    /// <exception cref="ArgumentException">No fence was supplied.</exception>
    /// <exception cref="ObservationConcurrencyConflictException">The expected version is stale.</exception>
    public async Task EnlistReplaceAsync(OperationContext context, TransactionalBatch batch, EntityWriteRequest write)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(write);
        if (write.ExpectedConcurrencyToken is null)
            throw new ArgumentException("Enlisted replacements require a concurrency token.", nameof(write));
        EnsureEntityType(write.Entity);
        var key = GetPartitionKey(context, write.Entity);
        var current = await LoadForWrite(context, write, key).ConfigureAwait(false);
        Stage(batch, CreateEntityDocument(context, write.Entity, key), current);
    }

    async Task<CosmosObservationContainerDocument?> LoadForWrite(OperationContext context, EntityWriteRequest write, string key)
    {
        var current = await QueryEntityDocumentAsync(context, write.Entity.EntityId.Value, key).ConfigureAwait(false);
        if (write.ExpectedConcurrencyToken is { } token)
            RequireExpectedConcurrencyToken(current, token, write.Entity.EntityId.Value);
        return current;
    }

    void Stage(TransactionalBatch batch, CosmosObservationContainerDocument next, CosmosObservationContainerDocument? current)
    {
        if (current is not null && (next.Id != current.Id || string.IsNullOrEmpty(current.ETag)))
            throw new InvalidOperationException("An enlisted write needs a stable document ID and ETag.");
        if (Capture is not null)
            next = Capture.Append(batch, next, current);
        else if (current?.AuditLayout is not null)
            throw new InvalidOperationException("An enrolled document requires its audit policy.");

        if (current is null) batch.CreateItem(next);
        else batch.ReplaceItem(next.Id, next, new() { IfMatchEtag = current.ETag });
    }

    // The entity's ETag fences its position. Snapshot IDs are immutable and independent of
    // application versions, which may repeat across ordinary repository writes.
    sealed class AuditBinding(CosmosEntityOutboxRepository owner, EntityAuditPolicy policy) : IEntityAuditReader
    {
        internal const string Kind = "entity-audit-v1";
        readonly string layout = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            policy.Fields.Select(f => new { f.Field, f.Name }))));

        public AuditWriterCoverage Coverage => AuditWriterCoverage.Repository;
        public EntityAuditPolicy Policy => policy;

        JsonElement Snapshot(CosmosObservationContainerDocument document) =>
            policy.Capture(document.Observation ?? throw new InvalidOperationException("Missing audit subject state."));

        long Position(CosmosObservationContainerDocument document)
        {
            if (document.AuditLayout is null && document.AuditPosition is null) return 0;
            if (document.AuditLayout != layout || document.AuditPosition is not > 0)
                throw new InvalidOperationException("Incompatible audit layout. Migrate explicitly.");
            return document.AuditPosition.Value;
        }

        internal CosmosObservationContainerDocument Append(TransactionalBatch batch,
            CosmosObservationContainerDocument next, CosmosObservationContainerDocument? current)
        {
            var position = current is null ? 0 : Position(current);
            var after = Snapshot(next);
            if (current is null) Add(after);
            else
            {
                // Lazy enrollment retains the actual opening even if the first operation is an edit.
                var before = Snapshot(current);
                if (position == 0) Add(before);
                if (!JsonElement.DeepEquals(before, after)) Add(after);
            }
            return next with { AuditLayout = layout, AuditPosition = position };

            void Add(JsonElement value)
            {
                if (++position > MaximumExactObservationVersion)
                    throw new InvalidOperationException("Audit sequence exhausted.");
                var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { next.ObservationType, next.ObservationId, position }));
                batch.CreateItem(new CosmosObservationContainerDocument("audit-" + Convert.ToHexString(hash),
                    next.PartitionKey, Kind, next.ObservationType, next.ObservationId, next.ObservationVersion,
                    Envelope: value, AuditLayout: layout, AuditPosition: position));
            }
        }

        public async Task<EntityTimeline?> ReadAsync(string partitionKey, string id, int maximumSnapshots = 1000,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSnapshots);
            var context = OperationContext.Create(cancellationToken: cancellationToken);
            var subject = await owner.QueryEntityDocumentAsync(context, id, partitionKey).ConfigureAwait(false);
            if (subject is null) return null;
            var end = Position(subject);
            if (end == 0) return policy.Project(id, [Snapshot(subject)]);
            if (end > maximumSnapshots) throw new InvalidOperationException("Audit snapshot limit exceeded.");

            // Pin the prefix before paging. A racing commit can append but cannot alter that prefix.
            var query = new QueryDefinition("""
                SELECT * FROM c WHERE c.documentKind = @kind AND c.observationType = @type
                  AND c.observationId = @id AND c.auditPosition <= @end ORDER BY c.auditPosition
                """).WithParameter("@kind", Kind).WithParameter("@type", owner.observationType)
                    .WithParameter("@id", id).WithParameter("@end", end);
            using var pages = owner.container.GetItemQueryIterator<CosmosObservationContainerDocument>(query,
                requestOptions: new() { PartitionKey = new(partitionKey) });
            List<JsonElement> rows = [];
            while (pages.HasMoreResults)
            {
                var page = await pages.ReadNextAsync(cancellationToken).ConfigureAwait(false);
                foreach (var row in page)
                {
                    if (row.PartitionKey != partitionKey || Position(row) != rows.Count + 1 || row.Envelope is not { } value)
                        throw new InvalidOperationException("Invalid audit snapshot sequence.");
                    rows.Add(value);
                }
            }
            if (rows.Count != end) throw new InvalidOperationException("Incomplete audit history.");
            return policy.Project(id, rows);
        }
    }
}
