using System.Collections.Immutable;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Serialization;

namespace Cohesive.Storage.Materialization;

/// <summary>A positioned source bound to one exact physical change stream.</summary>
public interface IRootedChangeFeed : IMaterializationPositionedChangeSource
{
    /// <summary>Physical placement and ordering scope shared by all positions in this feed.</summary>
    MaterializationSourceScope Scope { get; }
}

/// <summary>One committed application boundary for a serial rooted feed with no outstanding partial page.</summary>
/// <param name="Id">Write-once identity used for conditional replacement and settlement replay.</param>
/// <param name="Position">Opaque exclusive boundary, including the exact physical scope.</param>
/// <param name="RecordedAtUtc">UTC request timestamp retained across settlement retries.</param>
/// <param name="Settlement">Stable provider acknowledgement identity, absent for delivery-only feeds.</param>
public sealed record RootedCheckpoint(MaterializationCheckpointId Id, MaterializationSourcePosition Position,
    DateTimeOffset RecordedAtUtc, MaterializationSettlementId? Settlement);

/// <summary>Atomic publication boundary bound to one view partition and compiled revision.</summary>
public interface IRootedCheckpointTarget
{
    /// <summary>Reads committed progress and verifies source and dependency compatibility.</summary>
    /// <param name="input">Planned feed within the bound view.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The durable boundary, or null if the feed was never provisioned.</returns>
    /// <exception cref="InvalidOperationException">The checkpoint is incompatible.</exception>
    Task<RootedCheckpoint?> ReadAsync(RootedSynchronizationInput input, CancellationToken ct);

    /// <summary>Refreshes every affected root and conditionally replaces progress in one durable transaction.</summary>
    /// <param name="input">Planned feed and lookup route.</param>
    /// <param name="expected">Prior checkpoint, or null for insert-only provisioning before backfill.</param>
    /// <param name="next">Exclusive boundary covering the entire page.</param>
    /// <param name="changes">Ordered deliveries. Empty for provisioning or watermark advancement.</param>
    /// <param name="ct">Cancels publication. An ambiguous commit is resolved by reading progress again.</param>
    /// <returns>Number of refreshed roots including repeats.</returns>
    /// <exception cref="InvalidOperationException">A competing writer advanced progress or the view is incompatible.</exception>
    Task<long> CommitAsync(RootedSynchronizationInput input, RootedCheckpoint? expected, RootedCheckpoint next,
        ImmutableArray<MaterializationChangeDelivery> changes, CancellationToken ct);
}

/// <summary>Coordinates independent pull feeds for a rooted view. Borrows the target and sources.
/// Run one consumer per partition. Retry a failed pass from durable progress.</summary>
public sealed class RootedSubscription
{
    static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(1);
    readonly IRootedCheckpointTarget target;
    readonly Feed[] feeds;
    int active;

    /// <summary>Attaches exact physical feeds and an atomic target without performing I/O.</summary>
    /// <param name="plan">Complete compiled synchronization contract.</param>
    /// <param name="sources">One physical feed per logical feed ID. A standalone table feed has its own placement input.</param>
    /// <param name="target">Checkpoint target for this exact view and revision.</param>
    /// <exception cref="ArgumentException">Missing, extra or incompatible runtime bindings.</exception>
    public RootedSubscription(RootedSynchronizationPlan plan,
        IReadOnlyDictionary<MaterializationChangeFeedId, IRootedChangeFeed> sources,
        IRootedCheckpointTarget target)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(sources);
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        if (plan.Inputs.Length != sources.Count)
            throw new ArgumentException("Supply exactly one binding per planned feed.", nameof(sources));
        feeds = [.. plan.Inputs.Select(input => sources.TryGetValue(input.Feed, out var binding)
            ? new Feed(input, binding)
            : throw new ArgumentException($"Missing feed '{input.Feed}'.", nameof(sources)))];
    }

    /// <summary>Captures each retained start or current resumable cut before initial backfill.
    /// Retrying preserves all existing compatible boundaries.</summary>
    /// <param name="ct">Cancels between or during provider operations.</param>
    /// <returns>Completion once every feed has a durable starting checkpoint.</returns>
    /// <exception cref="InvalidOperationException">Concurrent use, incompatible progress or an invalid provider boundary.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public Task ProvisionAsync(CancellationToken ct = default) => RunAsync(provision: true, ct);

    /// <summary>Reads one bounded page per feed in plan order. Each feed commits independently.
    /// Acknowledgement failures propagate after commit and are retried before the next read.</summary>
    /// <param name="ct">Cancels the pass. Previously committed pages remain durable.</param>
    /// <returns>Total root refreshes, including repeats.</returns>
    /// <exception cref="InvalidOperationException">Concurrent use, missing progress, malformed delivery or rejected settlement.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public Task<long> PollAsync(CancellationToken ct = default) => RunAsync(provision: false, ct);

    async Task<long> RunAsync(bool provision, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref active, 1) != 0)
            throw new InvalidOperationException("A rooted subscription pass is already active.");
        try
        {
            var context = OperationContext.Create(cancellationToken: ct);
            long count = 0;
            foreach (var feed in feeds)
            {
                ct.ThrowIfCancellationRequested();
                var saved = await target.ReadAsync(feed.Input, ct);
                if (saved is null)
                {
                    if (!provision)
                        throw new InvalidOperationException($"Missing checkpoint for '{feed.Input.Feed}'. Rebuild in a fresh partition.");
                    var start = await feed.CaptureAsync(context);
                    await target.CommitAsync(feed.Input, null, feed.Checkpoint(start, context), [], ct);
                    continue;
                }
                feed.Validate(saved);
                if (!provision)
                    count += await feed.PollAsync(target, saved, context);
            }
            return count;
        }
        finally
        {
            Volatile.Write(ref active, 0);
        }
    }

    sealed class Feed
    {
        internal readonly RootedSynchronizationInput Input;
        readonly IRootedChangeFeed binding;
        readonly IMaterializationSettlingSource? settlement;
        readonly IMaterializationRetainedChangeSource? retained;
        readonly int items;
        readonly long bytes;
        readonly long maximumDeliveries;

        internal Feed(RootedSynchronizationInput input, IRootedChangeFeed binding)
        {
            Input = input;
            this.binding = binding ?? throw new ArgumentNullException(nameof(binding));
            var descriptor = binding.Descriptor;
            var profile = descriptor.CapabilityProfile;
            var delivery = input.Decisions.Single(d => d.Requirement.Capability == MaterializationCapabilityKind.SourceChangeDelivery);
            var matched = RootedSynchronizationInput.Match(input.Route.Input, delivery.Requirement, profile);
            var options = RelationQueryJsonSerializer.CreateOptions();
            if (binding.Scope.Source != descriptor.Source || input.Source != descriptor.Source || input.Domain != descriptor.ExecutionDomain
                || input.Route.Shape != binding.Scope.Shape || input.Profile != profile.Id || !matched.IsSatisfied
                || !StrictDocumentJson.GetCanonicalBytes(input, options).AsSpan()
                    .SequenceEqual(StrictDocumentJson.GetCanonicalBytes(input with { Decisions = matched.Decisions }, options)))
                throw new ArgumentException($"Recompile feed '{input.Feed}' for the current provider evidence.", nameof(binding));

            var limits = delivery.Requirement.OperatingLimits;
            items = checked((int)limits.Single(l => l.Kind == MaterializationLimitKind.ChangeItems).Maximum);
            bytes = limits.Single(l => l.Kind == MaterializationLimitKind.ReadBytes).Maximum;
            var evidence = delivery.Evidence!;
            maximumDeliveries = evidence.Guarantees.Contains(MaterializationGuaranteeKind.TransactionAlignedDelivery)
                ? items - 1L + evidence.OperatingLimits.Single(l => l.Kind == MaterializationLimitKind.TransactionItems).Maximum
                : items;
            if (evidence.Guarantees.Contains(MaterializationGuaranteeKind.RetainedHistoryStart))
                retained = binding as IMaterializationRetainedChangeSource
                    ?? throw new ArgumentException($"Feed '{input.Feed}' lacks retained capture.", nameof(binding));
            if (input.Decisions.Any(d => d.Requirement.Capability == MaterializationCapabilityKind.SourceSettlement))
                settlement = binding as IMaterializationSettlingSource
                    ?? throw new ArgumentException($"Feed '{input.Feed}' lacks settlement.", nameof(binding));
        }

        internal ValueTask<MaterializationSourcePosition> CaptureAsync(OperationContext context) =>
            retained is null ? binding.CaptureCurrentPositionAsync(context, binding.Scope)
                : retained.CaptureRetainedStartPositionAsync(context, binding.Scope);

        internal void Validate(RootedCheckpoint saved)
        {
            RequireScope(saved.Position);
            if (saved.Settlement != settlement?.GetSettlementId(saved.Id, saved.Position))
                throw new InvalidOperationException($"Settlement contract changed for '{Input.Feed}'.");
        }

        void RequireScope(MaterializationSourcePosition position)
        {
            if (position.Scope != binding.Scope)
                throw new InvalidOperationException($"Feed '{Input.Feed}' changed scope. Rebuild in a fresh partition.");
        }

        internal RootedCheckpoint Checkpoint(MaterializationSourcePosition position, OperationContext context)
        {
            RequireScope(position);
            var id = new MaterializationCheckpointId(Guid.NewGuid().ToString("N"));
            return new(id, position, context.UtcNow, settlement?.GetSettlementId(id, position));
        }

        internal async Task<long> PollAsync(IRootedCheckpointTarget target, RootedCheckpoint saved, OperationContext context)
        {
            await SettleAsync(saved, context);
            var page = await binding.ReadChangesAsync(context, new(binding.Scope, saved.Position, items, bytes));
            if (page.ThroughPosition == saved.Position)
            {
                if (!page.Deliveries.IsEmpty || page.State != MaterializationChangePageState.CaughtUp)
                    throw new InvalidOperationException($"Feed '{Input.Feed}' did not advance.");
                return 0;
            }
            var next = Checkpoint(page.ThroughPosition, context);
            // Advancing an idle watermark can itself produce WAL on the next pass.
            if (page.Deliveries.IsEmpty && page.State == MaterializationChangePageState.CaughtUp
                && next.RecordedAtUtc - saved.RecordedAtUtc < IdleInterval)
                return 0;
            if (page.Deliveries.Length > maximumDeliveries || page.Deliveries.Any(d =>
                d.Change.Kind != MaterializationChangeKind.Create && d.Change.Before is null))
                throw new InvalidOperationException($"Feed '{Input.Feed}' exceeded its bound or omitted a before image.");
            var count = await target.CommitAsync(Input, saved, next, page.Deliveries, context.CancellationToken);
            await SettleAsync(next, context);
            return count;
        }

        async ValueTask SettleAsync(RootedCheckpoint checkpoint, OperationContext context)
        {
            if (settlement is null) return;
            var id = checkpoint.Settlement!.Value;
            var result = await settlement.SettleAsync(context,
                new(id, checkpoint.Id, checkpoint.Position, checkpoint.RecordedAtUtc));
            if (result.Disposition is not (MaterializationSourceSettlementDisposition.Acknowledged
                or MaterializationSourceSettlementDisposition.Replayed)
                || result.Receipt is not { } receipt || receipt.Id != id
                || receipt.Checkpoint != checkpoint.Id || receipt.Position != checkpoint.Position)
                throw new InvalidOperationException($"Settlement failed for '{Input.Feed}': {result.Disposition}.");
        }
    }
}
