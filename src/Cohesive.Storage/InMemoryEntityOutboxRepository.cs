using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Storage.Processes;
using Cohesive.Transitions.Model;

namespace Cohesive.Storage;

/// <summary>
/// In-memory observation repository with atomic outbox support for one logical observation type.
/// </summary>
public sealed partial class InMemoryEntityOutboxRepository : IEntityOutboxRepository, IEntityTransitionOperationRepository
{
    readonly Lock gate = new();
    readonly Dictionary<string, EntitySnapshot> snapshotsByKey = new(StringComparer.Ordinal);
    readonly Dictionary<string, HashSet<string>> partitionKeysByObservationId = new(StringComparer.Ordinal);
    readonly Dictionary<EntityTransitionOperationIdentity, EntityTransitionOperationReceipt> transitionOperationReceipts = [];
    readonly Dictionary<string, EntityTransitionOperationReceipt> creationTransitionOperationReceiptsBySubject =
        new(StringComparer.Ordinal);
    readonly List<InteractionEnvelope> outboxEnvelopes = [];
    readonly Dictionary<EmissionId, InteractionEnvelopeContentFingerprint> outboxEnvelopeFingerprintsById = [];
    readonly EntityDefinition entityDefinition;
    readonly EntityPartitionKeyPolicy partitionKeyPolicy;
    readonly EntityTransitionOperationCapabilities transitionOperationCapabilities;
    readonly Action<EntityTransitionOperationCommitPhase>? transitionOperationCommitBoundary;
    long nextConcurrencyVersion;

    /// <summary>Initializes a new instance of the in memory entity outbox repository type.</summary>
    public InMemoryEntityOutboxRepository(
        EntityDefinition entityDefinition,
        string partitionKeyFieldName,
        IEnumerable<EntitySnapshot>? seedSnapshots = null
        ) : this(
            entityDefinition,
            EntityPartitionKeyPolicy.FromField(partitionKeyFieldName),
            seedSnapshots)
    {
    }

    /// <summary>Initializes a new instance of the in memory entity outbox repository type.</summary>
    public InMemoryEntityOutboxRepository(
        EntityDefinition entityDefinition,
        EntityPartitionKeyPolicy partitionKeyPolicy,
        IEnumerable<EntitySnapshot>? seedSnapshots = null
        )
    {
        this.entityDefinition = Guard.RequireNotNull(entityDefinition);
        this.partitionKeyPolicy = Guard.RequireNotNull(partitionKeyPolicy);
        transitionOperationCapabilities = new(true, partitionKeyPolicy.FixedPartitionKey);
        if (seedSnapshots is null)
            return;

        foreach (var snapshot in seedSnapshots)
            SeedSnapshot(snapshot);
    }

    internal InMemoryEntityOutboxRepository(
        EntityDefinition entityDefinition,
        EntityPartitionKeyPolicy partitionKeyPolicy,
        Action<EntityTransitionOperationCommitPhase> transitionOperationCommitBoundary,
        IEnumerable<EntitySnapshot>? seedSnapshots = null)
        : this(entityDefinition, partitionKeyPolicy, seedSnapshots)
    {
        this.transitionOperationCommitBoundary =
            transitionOperationCommitBoundary ?? throw new ArgumentNullException(nameof(transitionOperationCommitBoundary));
    }

    /// <summary>Initializes a new instance of the in memory entity outbox repository type.</summary>
    public InMemoryEntityOutboxRepository(
        EntityDefinition entityDefinition,
        Func<EntityObservationSnapshot, string> partitionKeySelector,
        IEnumerable<EntitySnapshot>? seedSnapshots = null
        ) : this(
            entityDefinition,
            EntityPartitionKeyPolicy.FromObservation(partitionKeySelector),
            seedSnapshots)
    {
    }

    /// <summary>Imports POCO seeds and retains their serialized identity field for subsequent typed writes.</summary>
    /// <param name="entityDefinition">Canonical entity authority.</param>
    /// <param name="seedData">Initial rows; null or empty input does not alter the declared identity policy.</param>
    /// <param name="partitionKeyFieldName">Serialized partition field used by every row.</param>
    /// <param name="idFieldName">Optional explicit serialized identity field for seeds and typed writes, independent of seed count. Omission retains Id/Key typed conventions and imports seeds using Id.</param>
    public InMemoryEntityOutboxRepository(
        EntityDefinition entityDefinition,
        IEnumerable<object>? seedData,
        string partitionKeyFieldName,
        string? idFieldName = null)
        : this(entityDefinition, partitionKeyFieldName)
    {
        // An explicit identity mapping is configuration, independent of imported row count.
        if (idFieldName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(idFieldName);
        IdentityField = idFieldName;

        if (seedData is null)
            return;

        foreach (var seed in seedData)
        {
            SeedSnapshot(CreateSeedSnapshot(entityDefinition, seed, idFieldName ?? "Id"));
        }
    }

    /// <summary>Gets the entity definition.</summary>
    public EntityDefinition EntityDefinition => entityDefinition;

    /// <inheritdoc />
    public string? IdentityField { get; }

    /// <summary>Gets the entity type.</summary>
    public string EntityType => entityDefinition.Shape.Id.Value;

    /// <summary>Gets atomic entity-state and Process Transition receipt capabilities.</summary>
    public EntityTransitionOperationCapabilities TransitionOperationCapabilities =>
        transitionOperationCapabilities;

    /// <summary>Gets the canonical envelopes retained by the entity outbox in commit order.</summary>
    public IReadOnlyList<InteractionEnvelope> OutboxEnvelopes
    {
        get
        {
            lock (gate)
                return [.. outboxEnvelopes];
        }
    }

    /// <summary>Attempts to get the value.</summary>
    public Task<EntitySnapshot?> TryGet(
        OperationContext context,
        string id,
        EntityReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        context.ThrowIfCancellationRequested();

        lock (gate)
        {
            var partitionKey = options?.PartitionKey ?? partitionKeyPolicy.TryResolvePointReadPartitionKey(context, id);
            if (string.IsNullOrWhiteSpace(partitionKey)
                && !TryResolveSinglePartitionKey(id, out partitionKey))
            {
                return Task.FromResult<EntitySnapshot?>(null);
            }

            if (!snapshotsByKey.TryGetValue(CreateKey(id, partitionKey), out var snapshot))
                return Task.FromResult<EntitySnapshot?>(null);

            ValidateConcurrency(options, snapshot);
            return Task.FromResult<EntitySnapshot?>(Project(snapshot, options?.Fields));
        }
    }

    /// <inheritdoc />
    public EntityCreationCapabilities CreationCapabilities => EntityCreationCapabilities.AtomicAbsence;
    /// <inheritdoc />
    public Task<EntitySnapshot> Create(OperationContext context, EntityObservationSnapshot entity, EntityCreationPolicy policy)
    {
        CreationCapabilities.Require(policy);
        if (policy == EntityCreationPolicy.ReplaceExisting) return Upsert(context, new(entity));
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);
        context.ThrowIfCancellationRequested();
        EnsureEntityType(entity);
        lock (gate)
        {
            if (snapshotsByKey.ContainsKey(CreateKey(entity.EntityId.Value, GetPartitionKey(context, entity))))
                throw new ObservationConcurrencyConflictException("Creation subject already exists.");
            return Task.FromResult(UpsertUnderLock(context, new(entity)));
        }
    }

    /// <summary>Upserts the value.</summary>
    public Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(write);
        context.ThrowIfCancellationRequested();
        EnsureEntityType(write.Entity);

        lock (gate)
            return Task.FromResult(UpsertUnderLock(context, write));
    }

    /// <summary>Atomically upserts an entity snapshot and appends its canonical outbox envelopes.</summary>
    public Task<EntityCommitResult> UpsertWithOutbox(OperationContext context, EntityOutboxCommit commit)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(commit);
        context.ThrowIfCancellationRequested();
        EnsureEntityType(commit.Write.Entity);

        var fingerprints = Fingerprint(commit.Envelopes);

        lock (gate)
        {
            if (TryReplayOutboxCommit(context, commit, fingerprints, out var replay))
                return Task.FromResult(replay);

            var snapshot = UpsertUnderLock(context, commit.Write);
            for (var index = 0; index < commit.Envelopes.Length; index++)
            {
                var envelope = commit.Envelopes[index];
                outboxEnvelopes.Add(envelope);
                outboxEnvelopeFingerprintsById.Add(
                    envelope.Context.EmissionId,
                    fingerprints[index]);
            }
            return Task.FromResult(new EntityCommitResult(snapshot, commit.Envelopes));
        }
    }

    bool TryReplayOutboxCommit(
        OperationContext context,
        EntityOutboxCommit commit,
        ImmutableArray<InteractionEnvelopeContentFingerprint> fingerprints,
        out EntityCommitResult result)
    {
        var retainedCount = 0;
        for (var index = 0; index < commit.Envelopes.Length; index++)
        {
            var identity = commit.Envelopes[index].Context.EmissionId;
            if (!outboxEnvelopeFingerprintsById.TryGetValue(identity, out var retainedFingerprint))
                continue;

            retainedCount++;
            if (retainedFingerprint != fingerprints[index])
                throw new InvalidOperationException(
                    $"Entity outbox emission identity '{identity.Value}' is retained with different canonical content.");
        }

        if (retainedCount == 0)
        {
            result = null!;
            return false;
        }
        if (retainedCount != commit.Envelopes.Length)
        {
            throw new InvalidOperationException(
                "An entity outbox retry cannot mix retained and previously unseen emission identities.");
        }

        var partitionKey = GetPartitionKey(context, commit.Write.Entity);
        if (!snapshotsByKey.TryGetValue(CreateKey(commit.Write.Entity.EntityId.Value, partitionKey), out var snapshot)
            || snapshot.Entity != commit.Write.Entity)
        {
            throw new InvalidOperationException(
                "The entity outbox emissions are retained, but the candidate entity differs from their atomic commit.");
        }

        result = new(snapshot, commit.Envelopes);
        return true;
    }

    static ImmutableArray<InteractionEnvelopeContentFingerprint> Fingerprint(
        ImmutableArray<InteractionEnvelope> envelopes)
    {
        if (envelopes.IsEmpty)
        {
            return [];
        }

        var fingerprints = ImmutableArray.CreateBuilder<InteractionEnvelopeContentFingerprint>(envelopes.Length);
        foreach (var envelope in envelopes)
            fingerprints.Add(InteractionEnvelopeJsonSerializer.ComputeContentFingerprint(envelope));

        return fingerprints.MoveToImmutable();
    }

    /// <summary>Looks up an exact Process Transition operation receipt.</summary>
    /// <param name="context">Operation context and cancellation.</param>
    /// <param name="request">Exact replay lookup identity.</param>
    /// <returns>Missing, replay, or identity-conflict evidence.</returns>
    /// <exception cref="ArgumentNullException">Any argument is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">The operation is cancelled before the lookup.</exception>
    public Task<EntityTransitionOperationResult> TryGetTransitionOperation(
        OperationContext context,
        EntityTransitionOperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        context.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(
                transitionOperationReceipts.TryGetValue(request.Operation, out var retained)
                    ? retained.Replay(request)
                    : EntityTransitionOperationResult.NotFound());
        }
    }

    /// <inheritdoc />
    public Task<EntityTransitionOperationResult> ResolveTransitionOperation(
        OperationContext context, EntityTransitionOperationReference reference)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(reference);
        context.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(transitionOperationReceipts.TryGetValue(reference.Operation, out var retained)
                ? retained.Replay(reference) : EntityTransitionOperationResult.NotFound());
    }

    /// <summary>Looks up the unique atomic creation receipt for a subject and compares its semantic intent.</summary>
    /// <param name="context">Operation context and cancellation.</param>
    /// <param name="request">Candidate creation request whose exact occurrence was not retained.</param>
    /// <returns>Missing, semantic replay, or identity-conflict evidence.</returns>
    /// <exception cref="ArgumentNullException">Any argument is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">The operation is cancelled before the lookup.</exception>
    public Task<EntityTransitionOperationResult> TryGetCreationTransitionOperation(
        OperationContext context,
        EntityTransitionOperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        context.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(
                creationTransitionOperationReceiptsBySubject.TryGetValue(request.Subject.EntityId.Value, out var retained)
                    ? retained.ReplayCreation(request)
                    : EntityTransitionOperationResult.NotFound());
        }
    }

    /// <summary>Atomically commits candidate entity state and one Process Transition operation receipt.</summary>
    /// <param name="context">Operation context, time, and cancellation.</param>
    /// <param name="commit">Complete deterministic atomic commit intent.</param>
    /// <returns>Committed, replayed, subject-state, stale-concurrency, or identity-conflict evidence.</returns>
    /// <exception cref="ArgumentNullException">Any argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The candidate entity does not belong to this repository or cannot resolve a partition key.
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation is cancelled before the atomic boundary.</exception>
    public Task<EntityTransitionOperationResult> CommitTransitionOperation(
        OperationContext context,
        EntityTransitionOperationCommit commit)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(commit);
        context.ThrowIfCancellationRequested();
        EnsureEntityType(commit.Write.Entity);

        return EntityTransitionCommitProtocol.CommitAsync(this, context, commit, TryCommitTransitionOperation);
    }

    Task<EntityTransitionOperationResult> TryCommitTransitionOperation(OperationContext context, EntityTransitionOperationCommit commit)
    {
        ObserveTransitionOperationCommitBoundary(EntityTransitionOperationCommitPhase.BeforeAtomicCommit);
        EntityTransitionOperationReceipt receipt;
        lock (gate)
        {
            if (transitionOperationReceipts.ContainsKey(commit.Request.Operation)
                || (commit.SubjectCondition == EntityTransitionSubjectCondition.MustBeAbsent
                    && creationTransitionOperationReceiptsBySubject.ContainsKey(commit.Request.Subject.EntityId.Value)))
                return Task.FromResult(EntityTransitionCommitProtocol.Conflict(commit));
            var partitionKey = GetPartitionKey(context, commit.Write.Entity);
            var key = CreateKey(commit.Write.Entity.EntityId.Value, partitionKey);
            if (commit.SubjectCondition == EntityTransitionSubjectCondition.MustBeAbsent
                ? partitionKeysByObservationId.ContainsKey(commit.Write.Entity.EntityId.Value)
                : !snapshotsByKey.TryGetValue(key, out var current) || current.ConcurrencyToken != commit.Write.ExpectedConcurrencyToken)
                return Task.FromResult(EntityTransitionCommitProtocol.Conflict(commit));
            var snapshot = new EntitySnapshot(commit.Write.Entity, partitionKey, new(CreateConcurrencyToken()));
            receipt = new(commit, snapshot, context.UtcNow);
            audit?.Append(snapshot, context.GetAuditAttribution());
            snapshotsByKey[key] = snapshot;
            transitionOperationReceipts.Add(commit.Request.Operation, receipt);
            if (commit.SubjectCondition == EntityTransitionSubjectCondition.MustBeAbsent)
                creationTransitionOperationReceiptsBySubject.Add(commit.Request.Subject.EntityId.Value, receipt);
            TrackObservation(snapshot.Entity.EntityId.Value, partitionKey);
        }
        ObserveTransitionOperationCommitBoundary(EntityTransitionOperationCommitPhase.AfterAtomicCommitBeforeReturn);
        return Task.FromResult(EntityTransitionOperationResult.Committed(receipt));
    }

    EntitySnapshot UpsertUnderLock(OperationContext context, EntityWriteRequest write)
    {
        var partitionKey = GetPartitionKey(context, write.Entity);
        var key = CreateKey(write.Entity.EntityId.Value, partitionKey);
        if (write.ExpectedConcurrencyToken is { } expected
            && (!snapshotsByKey.TryGetValue(key, out var current) || current.ConcurrencyToken != expected))
        {
            throw new ObservationConcurrencyConflictException(
                $"Observation '{EntityType}:{write.Entity.EntityId.Value}' failed optimistic concurrency validation.");
        }

        var snapshot = new EntitySnapshot(
            Entity: write.Entity,
            PartitionKey: partitionKey,
            ConcurrencyToken: new(CreateConcurrencyToken()));
        audit?.Append(snapshot, context.GetAuditAttribution());
        snapshotsByKey[key] = snapshot;
        TrackObservation(snapshot.Entity.EntityId.Value, partitionKey);
        return snapshot;
    }

    void ObserveTransitionOperationCommitBoundary(EntityTransitionOperationCommitPhase phase) =>
        transitionOperationCommitBoundary?.Invoke(phase);

    /// <summary>
    /// Captures one immutable snapshot for canonical in-memory relation/query acquisition.
    /// </summary>
    /// <returns>
    /// An isolated array of the current entity snapshots and monotonic repository version captured under the
    /// repository lock. The caller owns and may reorder the returned array.
    /// </returns>
    internal (EntitySnapshot[] Snapshots, long Version) CaptureRelationQuerySnapshot()
    {
        lock (gate)
            return ([.. snapshotsByKey.Values], nextConcurrencyVersion);
    }

    void SeedSnapshot(EntitySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        EnsureEntityType(snapshot.Entity);

        lock (gate)
        {
            snapshotsByKey[CreateKey(snapshot.Entity.EntityId.Value, snapshot.PartitionKey)] = snapshot;
            TrackObservation(snapshot.Entity.EntityId.Value, snapshot.PartitionKey);
        }
    }

    EntitySnapshot CreateSeedSnapshot(EntityDefinition entityDefinition, object seed, string idFieldName)
    {
        ArgumentNullException.ThrowIfNull(seed);

        var fields = ObservationValue.FromObject(seed).Fields
            ?? throw new InvalidOperationException(
                $"Seed data for '{EntityType}' must serialize to a JSON object.");
        if (!fields.TryGetValue(idFieldName, out var idValue))
        {
            throw new InvalidOperationException(
                $"Seed data for '{EntityType}' must contain an '{idFieldName}' field.");
        }

        var id = idValue.GetString();
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException($"Seed data for '{EntityType}' resolved an empty '{idFieldName}' field.");

        var state = entityDefinition.CreateState(id, seed);
        var partitionKey = GetPartitionKey(OperationContext.Create(), state.Snapshot);

        return new(
            Entity: state.Snapshot,
            PartitionKey: partitionKey,
            ConcurrencyToken: new(CreateConcurrencyToken())
            );
    }

    void EnsureEntityType(EntityObservationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Observation.ShapeId != entityDefinition.StateShape.QualifiedId)
        {
            throw new InvalidOperationException(
                $"Repository for '{EntityType}' cannot persist entity snapshot '{snapshot.EntityId.Value}' with shape '{snapshot.Observation.ShapeId}'. Expected '{entityDefinition.StateShape.QualifiedId}'.");
        }
    }

    void ValidateConcurrency(EntityReadOptions? read, EntitySnapshot snapshot)
    {
        if (read?.ExpectedVersion is { } expectedVersion && snapshot.Entity.Version != expectedVersion)
        {
            throw new ObservationConcurrencyConflictException(
                $"Observation '{EntityType}:{snapshot.Entity.EntityId.Value}' expected version '{expectedVersion}' but found '{snapshot.Entity.Version}'.");
        }

        if (read?.ExpectedConcurrencyToken is { } expectedConcurrencyToken && snapshot.ConcurrencyToken != expectedConcurrencyToken)
        {
            throw new ObservationConcurrencyConflictException(
                $"Observation '{EntityType}:{snapshot.Entity.EntityId.Value}' expected concurrency token '{expectedConcurrencyToken.Value}' but found '{snapshot.ConcurrencyToken.Value}'.");
        }
    }

    EntitySnapshot Project(EntitySnapshot snapshot, IReadOnlySet<string>? fields)
    {
        if (fields is null || fields.Count == 0)
            return snapshot;

        return snapshot with { LoadedFields = fields };
    }

    string CreateConcurrencyToken() => $"mem:{Interlocked.Increment(ref nextConcurrencyVersion)}";

    string GetPartitionKey(OperationContext context, EntityObservationSnapshot observation)
    {
        try
        {
            return partitionKeyPolicy.ResolveWritePartitionKey(context, observation);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"Observation '{EntityType}:{observation.EntityId.Value}' did not resolve a partition key from {partitionKeyPolicy.Description}.",
                ex);
        }
    }

    bool TryResolveSinglePartitionKey(string id, out string partitionKey)
    {
        partitionKey = string.Empty;
        if (!partitionKeysByObservationId.TryGetValue(id, out var partitionKeys) || partitionKeys.Count == 0)
            return false;

        if (partitionKeys.Count > 1)
        {
            throw new InvalidOperationException(
                $"Observation '{EntityType}:{id}' exists in multiple partitions and cannot be loaded by id alone.");
        }

        partitionKey = partitionKeys.First();
        return true;
    }

    void TrackObservation(string id, string partitionKey)
    {
        if (!partitionKeysByObservationId.TryGetValue(id, out var partitionKeys))
        {
            partitionKeys = new(StringComparer.Ordinal);
            partitionKeysByObservationId[id] = partitionKeys;
        }
        partitionKeys.Add(partitionKey);
    }

    static string CreateKey(string id, string partitionKey) => $"{partitionKey}::{id}";

}

internal enum EntityTransitionOperationCommitPhase
{
    BeforeAtomicCommit = 0,
    AfterAtomicCommitBeforeReturn = 1
}
