using System.Text.Json;

namespace Cohesive.Storage;

public sealed partial class InMemoryEntityOutboxRepository
{
    MemoryAudit? audit;

    /// <summary>Bind an entity and its conventions to an in-memory repository.</summary>
    /// <param name="runtime">Canonical entity and required conventions.</param>
    /// <param name="partitionKeyPolicy">Repository partition policy.</param>
    /// <param name="seedSnapshots">Optional opening states.</param>
    /// <exception cref="ArgumentNullException">Runtime or partition policy is null.</exception>
    /// <exception cref="NotSupportedException">Direct writer coverage is required.</exception>
    public InMemoryEntityOutboxRepository(EntityRuntime runtime, EntityPartitionKeyPolicy partitionKeyPolicy,
        IEnumerable<EntitySnapshot>? seedSnapshots = null)
        : this((runtime ?? throw new ArgumentNullException(nameof(runtime))).Definition, partitionKeyPolicy, seedSnapshots)
    {
        if (runtime.Events is not null) throw new NotSupportedException("This store cannot realize entity event authority.");
        if (runtime.RequiresRecovery)
            throw new NotSupportedException("In-memory storage cannot retain durable recovery evidence.");
        if (runtime.AuditPolicy is { } policy) InstallAudit(policy);
    }

    /// <summary>Reader for committed visible snapshots.</summary>
    /// <exception cref="InvalidOperationException">No audit convention was configured.</exception>
    public IEntityAuditReader Audit => audit ?? throw new InvalidOperationException("The entity runtime does not declare audit.");

    /// <summary>Enroll existing and future repository writes under the repository commit lock.</summary>
    /// <typeparam name="T">Entity type.</typeparam>
    /// <param name="convention">Convention for this repository's entity.</param>
    /// <returns>Partition-scoped timeline reader.</returns>
    /// <exception cref="InvalidOperationException">A different policy is already installed.</exception>
    public IEntityAuditReader InstallAudit<T>(EntityAudit<T> convention) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(convention);
        if (!ReferenceEquals(convention.Entity.Definition, entityDefinition))
            throw new ArgumentException("Audit must target the mapped entity.", nameof(convention));
        return InstallAudit(convention.Policy);
    }

    IEntityAuditReader InstallAudit(EntityAuditPolicy policy)
    {
        policy.ValidateBinding(AuditWriterCoverage.Repository);
        lock (gate)
        {
            if (audit is not null)
            {
                if (!audit.Policy.Fields.SequenceEqual(policy.Fields) || audit.Policy.Arrow != policy.Arrow
                    || audit.Policy.Separator != policy.Separator || audit.Policy.IncludeAttribution != policy.IncludeAttribution)
                    throw new InvalidOperationException("A different audit policy is installed.");
                return audit;
            }
            var candidate = new MemoryAudit(gate, policy);
            foreach (var snapshot in snapshotsByKey.Values) candidate.Append(snapshot);
            return audit = candidate;
        }
    }

    sealed class MemoryAudit(Lock gate, EntityAuditPolicy policy) : IEntityAuditReader
    {
        readonly Dictionary<(string Partition, string Id), List<AuditSnapshot>> histories = [];
        public AuditWriterCoverage Coverage => AuditWriterCoverage.Repository;
        public EntityAuditPolicy Policy => policy;

        public void Append(EntitySnapshot snapshot, AuditAttribution? action = null)
        {
            var row = policy.Capture(snapshot.Entity.Observation.Fields);
            var key = (snapshot.PartitionKey, snapshot.Entity.EntityId.Value);
            if (!histories.TryGetValue(key, out var history))
                histories.Add(key, [new(row, null)]);
            else if (!JsonElement.DeepEquals(history[^1].Values, row))
                history.Add(new(row, policy.IncludeAttribution ? action : null));
        }

        public Task<EntityTimeline?> ReadAsync(string partitionKey, string id, int maximumSnapshots = 1000,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSnapshots);
            cancellationToken.ThrowIfCancellationRequested();
            AuditSnapshot[] rows;
            lock (gate)
            {
                if (!histories.TryGetValue((partitionKey, id), out var history)) return Task.FromResult<EntityTimeline?>(null);
                if (history.Count > maximumSnapshots) throw new InvalidOperationException("Audit snapshot limit exceeded.");
                rows = [.. history];
            }
            return Task.FromResult(policy.ProjectSnapshots(id, rows));
        }
    }
}
