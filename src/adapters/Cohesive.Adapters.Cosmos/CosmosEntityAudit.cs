using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Storage;
using Microsoft.Azure.Cosmos;

namespace Cohesive.Adapters.Cosmos;

public sealed partial class CosmosEntityOutboxRepository
{
    AuditBinding? Capture { get; }

    /// <summary>Bind the entity and its required conventions to a native observation container.</summary>
    /// <param name="runtime">Canonical entity and transactional audit requirements.</param>
    /// <param name="container">Borrowed observation container.</param>
    /// <param name="partitionKeyPolicy">Read/write partition policy, defaulting to the subject identity.</param>
    /// <param name="itemIdSelector">Optional stable physical document identity.</param>
    /// <param name="options">Document discriminators and persistence settings.</param>
    /// <param name="identityField">Canonical identity field, defaulting to the Id/Key convention.</param>
    /// <exception cref="ArgumentNullException">Runtime or container is null.</exception>
    /// <exception cref="ArgumentException">An identity or document discriminator is invalid.</exception>
    /// <exception cref="NotSupportedException">Direct store writer coverage is required.</exception>
    public CosmosEntityOutboxRepository(EntityRuntime runtime, Container container,
        EntityPartitionKeyPolicy? partitionKeyPolicy = null, Func<EntityObservationSnapshot, string>? itemIdSelector = null,
        CosmosObservationOutboxRepositoryOptions? options = null, string? identityField = null)
        : this((runtime ?? throw new ArgumentNullException(nameof(runtime))).Definition, container,
            itemIdSelector: itemIdSelector, options: options, partitionKeyPolicy: partitionKeyPolicy, identityField: identityField)
    {
        if (runtime.Events is not null) throw new NotSupportedException("This store cannot realize entity event authority.");
        if (runtime.RequiresRecovery) recovery = new(this);
        if (runtime.AuditPolicy is { } policy)
        {
            policy.ValidateBinding(AuditWriterCoverage.Repository);
            if (this.options.EntityDocumentKind == AuditBinding.Kind || this.options.OutboxDocumentKind == AuditBinding.Kind
                || this.options.TransitionOperationReceiptDocumentKind == AuditBinding.Kind)
                throw new ArgumentException("Reserved audit document kind.", nameof(options));
            Capture = new(this, policy);
        }
    }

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
        var runtime = EntityRuntime.For(convention.Entity).Audit(_ => convention);
        return new(recovery is null ? runtime : runtime.Recoverable(), container,
            partitionKeyPolicy, itemIdSelector, options, IdentityField);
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
        await StageAsync(context, batch, CreateEntityDocument(context, write.Entity, key), current).ConfigureAwait(false);
    }

    async Task<CosmosObservationContainerDocument?> LoadForWrite(OperationContext context, EntityWriteRequest write, string key)
    {
        var current = await QueryEntityDocumentAsync(context, write.Entity.EntityId.Value, key).ConfigureAwait(false);
        if (write.ExpectedConcurrencyToken is { } token)
            RequireExpectedConcurrencyToken(current, token, write.Entity.EntityId.Value);
        return current;
    }

    async ValueTask StageAsync(OperationContext context, TransactionalBatch batch, CosmosObservationContainerDocument next,
        CosmosObservationContainerDocument? current)
    {
        if (current is not null && (next.Id != current.Id || string.IsNullOrEmpty(current.ETag)))
            throw new InvalidOperationException("An enlisted write needs a stable document ID and ETag.");
        if (Capture is not null)
            next = Capture.Append(batch, next, current, context.GetAuditAttribution());
        else if (current?.AuditLayout is not null)
            throw new InvalidOperationException("An enrolled document requires its audit policy.");

        if (recovery is not null)
        {
            if (current is not null)
                await recovery.VerifyAsync(current, context.CancellationToken).ConfigureAwait(false);
            next = recovery.Append(batch, next, current);
        }
        else if (current?.RecoveryPosition is not null)
            throw new InvalidOperationException("An enrolled document requires its recovery policy.");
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
            CosmosObservationContainerDocument next, CosmosObservationContainerDocument? current, AuditAttribution? action)
        {
            var position = current is null ? 0 : Position(current);
            var after = Snapshot(next);
            if (current is null) Add(after);
            else
            {
                // Lazy enrollment retains the actual opening even if the first operation is an edit.
                var before = Snapshot(current);
                if (position == 0) Add(before);
                if (!JsonElement.DeepEquals(before, after)) Add(after, policy.IncludeAttribution ? action : null);
            }
            return next with { AuditLayout = layout, AuditPosition = position };

            void Add(JsonElement value, AuditAttribution? attribution = null)
            {
                if (++position > MaximumExactObservationVersion)
                    throw new InvalidOperationException("Audit sequence exhausted.");
                var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { next.ObservationType, next.ObservationId, position }));
                batch.CreateItem(new CosmosObservationContainerDocument("audit-" + Convert.ToHexString(hash),
                    next.PartitionKey, Kind, next.ObservationType, next.ObservationId, next.ObservationVersion,
                    Envelope: value, AuditLayout: layout, AuditPosition: position, AuditAction: attribution));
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
            List<AuditSnapshot> rows = [];
            while (pages.HasMoreResults)
            {
                var page = await pages.ReadNextAsync(cancellationToken).ConfigureAwait(false);
                foreach (var row in page)
                {
                    if (row.PartitionKey != partitionKey || Position(row) != rows.Count + 1 || row.Envelope is not { } value)
                        throw new InvalidOperationException("Invalid audit snapshot sequence.");
                    rows.Add(new(value, row.AuditAction));
                }
            }
            if (rows.Count != end) throw new InvalidOperationException("Incomplete audit history.");
            return policy.ProjectSnapshots(id, rows);
        }
    }
}
