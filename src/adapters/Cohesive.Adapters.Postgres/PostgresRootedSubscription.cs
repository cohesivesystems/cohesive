using System.Collections.Immutable;
using System.Text.Json;
using Cohesive.Model;
using Cohesive.Relations.Acquisition;
using Cohesive.Relations.IR;
using Cohesive.Storage.Materialization;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRootedView<TRoot, TDocument>
{
    /// <summary>Start a typed synchronization declaration for this view and its exact relation.</summary>
    /// <returns>A new builder with no attached feeds.</returns>
    public RootedSynchronizationBuilder<TDocument> Synchronize() =>
        Materialization.Synchronize(new(view), relation);

    /// <summary>Compiles a declaration and attaches its borrowed feeds to this view.</summary>
    /// <param name="builder">Declaration with one runtime feed per input.</param>
    /// <returns>A serial subscription over a snapshot of the declared bindings.</returns>
    /// <exception cref="ArgumentException">A feed is missing or incompatible with this view.</exception>
    /// <exception cref="InvalidOperationException">Compilation failed. Call Compile for structured diagnostics.</exception>
    public RootedSubscription Subscribe(RootedSynchronizationBuilder<TDocument> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var result = builder.Compile();
        return Subscribe(result.Artifact ?? throw new InvalidOperationException(
            string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.Message))), builder.Feeds);
    }

    /// <summary>Binds a compiled plan to this view's session and atomic checkpoint table.
    /// Provision before the first backfill. Rebind directly to resume an existing publication.</summary>
    /// <param name="plan">Plan matching this view name and exact relation revision.</param>
    /// <param name="sources">Borrowed physical pull feeds keyed by their logical feed IDs.</param>
    /// <returns>A serial subscription. Reserve this view session during each operation.</returns>
    /// <exception cref="ArgumentException">The view, plan or runtime feed contracts disagree.</exception>
    public RootedSubscription Subscribe(RootedSynchronizationPlan plan,
        IReadOnlyDictionary<MaterializationChangeFeedId, IRootedChangeFeed> sources)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (composition is not null)
            throw new NotSupportedException("Composed inputs require explicit change delivery for each physical source.");
        if (plan.Id.Value != view || plan.Revision.Value != relationRevision)
            throw new ArgumentException("Subscription must match the view name and compiled revision.", nameof(plan));
        if (relation.ChangeRoute<TRoot>().Direction is not null)
            throw new ArgumentException("The view reader must supply the planned root shape.", nameof(plan));
        return new(plan, sources, new CheckpointTarget(this));
    }

    sealed class CheckpointTarget(PostgresRootedView<TRoot, TDocument> owner) : IRootedCheckpointTarget
    {
        readonly string table = $"{owner.store}.cohesive_root_checkpoints";

        public async Task<RootedCheckpoint?> ReadAsync(RootedSynchronizationInput input, CancellationToken ct)
        {
            await using var read = owner.Command($"""
                select dependencies, domain, checkpoint_id, checkpoint from {table}
                where name=$1 and feed=$2
                """, owner.view, input.Feed.Value);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            if (reader.GetString(0) != owner.DependencyFingerprint || reader.GetString(1) != input.Domain.Value)
                throw new InvalidOperationException($"Incompatible checkpoint for '{input.Feed}'. Use a fresh partition.");
            var saved = JsonSerializer.Deserialize<RootedCheckpoint>(reader.GetString(3));
            if (saved?.Position is null || saved.Id.Value != reader.GetString(2))
                throw new InvalidOperationException($"Malformed checkpoint for '{input.Feed}'.");
            return saved;
        }

        public async Task<long> CommitAsync(RootedSynchronizationInput input, RootedCheckpoint? expected,
            RootedCheckpoint next, ImmutableArray<MaterializationChangeDelivery> changes, CancellationToken ct)
        {
            await using var tx = await owner.sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);

            long affected = 0;
            if (expected is null)
            {
                await owner.Gate(ct);
                // Never silently replace lost history on an existing scan or publication.
                await using var insert = owner.Command($"""
                    insert into {table} (name, feed, dependencies, domain, revision, checkpoint_id, checkpoint)
                    select $1,$2,$3,$4,$5,$6,$7
                    where not exists (select 1 from {owner.store}.cohesive_root_generations where name=$1)
                    on conflict (name, feed) do nothing
                    """, owner.view, input.Feed.Value, owner.DependencyFingerprint, input.Domain.Value,
                    owner.revision, next.Id.Value, JsonSerializer.Serialize(next));
                if (await insert.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException($"Cannot initialize '{input.Feed}' after backfill or concurrent provisioning.");
            }
            else
            {
                var route = input.Route;
                var edge = route.Direction is null ? null
                    : owner.relation.Plan.InputContract.Traversals.Single(t => t.Input.Id == route.Input);
                // Fence even an empty watermark page against the physical publication revision.
                var publication = await owner.LockPublicationAsync(tx, edge, ct);
                foreach (var delivery in changes)
                {
                    string[] Lookup(FieldPath? path) => Keys(delivery.Change, path);
                    var keys = Lookup(route.Direction == RelationshipTraversalDirection.Inverse ? route.Key : null);
                    affected += await owner.ApplyKeysAsync(publication, edge, keys, candidate => Lookup(candidate.Owner), ct);
                }

                await using var update = owner.Command($"""
                    update {table} set revision=$3, checkpoint_id=$4, checkpoint=$5
                    where name=$1 and feed=$2 and checkpoint_id=$6 and dependencies=$7 and domain=$8
                    """, owner.view, input.Feed.Value, owner.revision, next.Id.Value, JsonSerializer.Serialize(next),
                    expected.Id.Value, owner.DependencyFingerprint, input.Domain.Value);
                if (await update.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException($"Checkpoint changed for '{input.Feed}'. Reload before retrying.");
            }
            await tx.CommitAsync(ct);
            return affected;
        }

        static string[] Keys(MaterializationChangeEnvelope change, FieldPath? ownerPath)
        {
            if (ownerPath is not { } path) return [change.SubjectIdentity];
            string Owner(RelationQuerySourceReadObservation image)
            {
                var field = image.Fields.SingleOrDefault(f => f.Field.SemanticPath == path);
                if (field?.Value?.String is not { } key || string.IsNullOrWhiteSpace(key))
                    throw new InvalidOperationException($"Missing owner '{path}' on change '{change.Id}'.");
                return key;
            }

            if (change.Before is null) return [Owner(change.After!)];
            var before = Owner(change.Before);
            if (change.After is null) return [before];
            var after = Owner(change.After);
            return before == after ? [before] : [before, after];
        }
    }
}
