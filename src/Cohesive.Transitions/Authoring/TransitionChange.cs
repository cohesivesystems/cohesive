using System.Linq.Expressions;
using Cohesive.Execution;
using Cohesive.Transitions.Execution;

namespace Cohesive.Transitions.Authoring;

/// <summary>An exact state transition and a change projection shared by preview and commit bindings.</summary>
/// <typeparam name="TEntity">Mapped existing entity.</typeparam>
/// <typeparam name="TInput">Transition input.</typeparam>
/// <typeparam name="TOutcome">Transition result.</typeparam>
/// <typeparam name="TFact">Declared event payload.</typeparam>
public class TransitionChange<TEntity, TInput, TOutcome, TFact>
    : OfflineChangePreview<TEntity, TInput, TOutcome, TFact> where TEntity : notnull where TFact : notnull
{
    internal TransitionChange(Transition<TEntity, TInput, TOutcome> transition, LambdaExpression field,
        EntityEvent<TEntity, TFact> fact, Expression<Func<TEntity, TEntity, TFact>> payload)
        : base(OfflineTransition.Prepare(transition), fact, field, payload) => Transition = transition;

    internal TransitionChange(Transition<TEntity, TInput, TOutcome> transition,
        EntityEvent<TEntity, TFact> fact, IR.TransitionChangeProjection projection)
        : base(OfflineTransition.Prepare(transition), fact, projection) => Transition = transition;

    /// <summary>Use this exact transition in the live process.</summary>
    public Transition<TEntity, TInput, TOutcome> Transition { get; }

    /// <summary>Evaluate the change for a storage adapter holding the original and validated candidate snapshots.</summary>
    /// <param name="decision">Decision for this exact transition.</param>
    /// <param name="before">Locked pre-state.</param>
    /// <param name="after">Final candidate from that decision.</param>
    /// <returns>The projected payload, or null on rejection or unchanged field. This alone publishes nothing.</returns>
    /// <exception cref="ArgumentException">The decision is for another transition.</exception>
    /// <exception cref="InvalidOperationException">The event cannot be materialized.</exception>
    public PortableValue? ProjectPayload(TransitionDecision decision, ObservationValue before, ObservationValue after)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return Project(decision, before, after) is { } value
            ? PortableValue.Concrete(Event.Contract.Definition.Payload.Contract, value)
            : null;
    }
}

/// <summary>A named retained feed of committed facts with independent per-subject progress.</summary>
/// <typeparam name="TEntity">Publishing entity.</typeparam>
/// <typeparam name="TInput">Command input.</typeparam>
/// <typeparam name="TOutcome">Command result.</typeparam>
/// <typeparam name="TFact">Published fact.</typeparam>
public sealed class EventChannel<TEntity, TInput, TOutcome, TFact> : TransitionChange<TEntity, TInput, TOutcome, TFact>
    where TEntity : notnull where TFact : notnull
{
    internal EventChannel(string name, Transition<TEntity, TInput, TOutcome> transition,
        EntityEvent<TEntity, TFact> fact, IR.TransitionChangeProjection projection)
        : base(transition, fact, projection) => Name = name;

    /// <summary>Stable identity used by the physical binding across restarts.</summary>
    public string Name { get; }
    /// <summary>Portable channel requirements. Each subscriber owns a separate ordered cursor.</summary>
    public ChannelDefinition Definition => SubjectEventFeed.Definition;
}

internal static class SubjectEventFeed
{
    static readonly ChannelDirectionId Facts = new("facts");
    static readonly ChannelRequirementScope Direction = ChannelRequirementScope.ForDirection(Facts);
    internal static readonly ChannelDefinition Definition = new(new OneWayChannelExchange(Facts),
    [
        new ChannelTopologyRequirement(new("topology"), ChannelRequirementScope.Exchange,
            ChannelDistributionKind.FanOut, ChannelInteractionShape.Publication),
        new ChannelRoutingRequirement(new("subject"), Direction,
            ChannelRoutingKind.KeyOrSessionAffinity, ChannelRoutingIsolationKind.SelectiveAcquisition),
        new ChannelFramingRequirement(new("payload"), Direction, ChannelFramingKind.TypedMessage, ChannelBoundarySemantics.Preserved),
        new ChannelPersistenceRequirement(new("history"), Direction, ChannelRetentionKind.RetainedHistory, ChannelReplayKind.OrderedPosition),
        new ChannelDeliveryRequirement(new("delivery"), Direction, ChannelDeliveryGuaranteeKind.AtLeastOnce, ChannelOrderingScopeKind.PartitionKeyOrSession),
        new ChannelReliabilityRequirement(new("reliability"), Direction, ChannelReliabilityKind.Reliable),
        new ChannelProgressRequirement(new("progress"), Direction, ChannelProgressFloorKind.CumulativePrefix, ChannelPendingProgressKind.None),
        new ChannelSettlementRequirement(new("settle"), Direction, ChannelSettlementCouplingKind.OrderingScope, ChannelSettlementKind.CumulativePrefix)
    ]);
}
