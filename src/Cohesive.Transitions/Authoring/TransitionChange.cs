using System.Linq.Expressions;
using Cohesive.Execution;
using Cohesive.Transitions.Execution;

namespace Cohesive.Transitions.Authoring;

/// <summary>An exact state transition and a change projection shared by preview and commit bindings.</summary>
/// <typeparam name="TEntity">Mapped existing entity.</typeparam>
/// <typeparam name="TInput">Transition input.</typeparam>
/// <typeparam name="TOutcome">Transition result.</typeparam>
/// <typeparam name="TFact">Declared event payload.</typeparam>
public sealed class TransitionChange<TEntity, TInput, TOutcome, TFact>
    : OfflineChangePreview<TEntity, TInput, TOutcome, TFact> where TEntity : notnull where TFact : notnull
{
    internal TransitionChange(Transition<TEntity, TInput, TOutcome> transition, LambdaExpression field,
        EntityEvent<TEntity, TFact> fact, Expression<Func<TEntity, TEntity, TFact>> payload)
        : base(OfflineTransition.Prepare(transition), fact, field, payload) => Transition = transition;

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
