using System.Linq.Expressions;
using Cohesive.Authoring;
using Cohesive.Execution;
using Cohesive.Model.Expressions;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Execution;

/// <summary>A possible event derived from an offline decision. It has no emission ID or delivery authority.</summary>
/// <typeparam name="TEntity">Source entity.</typeparam>
/// <typeparam name="TFact">Declared event payload.</typeparam>
public sealed class ProposedEntityEvent<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    internal ProposedEntityEvent(EntityEvent<TEntity, TFact> fact, ObservationValue value)
    {
        Event = fact;
        Payload = PortableValue.Concrete(fact.Contract.Definition.Payload.Contract, value);
        Fact = value.Deserialize<TFact>() ?? throw new InvalidOperationException("No typed proposed event.");
    }

    /// <summary>Exact event declaration, including owner and revision.</summary>
    public EntityEvent<TEntity, TFact> Event { get; }
    /// <summary>Typed payload for use by the caller. Subscription filters see the original snapshot.</summary>
    public TFact Fact { get; }
    /// <summary>Proposed payload evaluated against the original and final observations.</summary>
    public PortableValue Payload { get; }
}

/// <summary>One interpretation of a prepared transition that projects a proposed event on a net field change.</summary>
/// <typeparam name="TEntity">Existing entity.</typeparam>
/// <typeparam name="TInput">Transition input.</typeparam>
/// <typeparam name="TOutcome">Transition outcome.</typeparam>
/// <typeparam name="TFact">Proposed event payload.</typeparam>
public class OfflineChangePreview<TEntity, TInput, TOutcome, TFact>
    where TEntity : notnull where TFact : notnull
{
    static readonly PortableExpressionReferenceEvaluator Evaluator = new(
        new(ExprSemanticsCatalog.Default.Capabilities), "transition.preview/v1");
    readonly OfflineTransition<TEntity, TInput, TOutcome> runner;

    internal OfflineChangePreview(OfflineTransition<TEntity, TInput, TOutcome> runner,
        EntityEvent<TEntity, TFact> fact, LambdaExpression field, Expression<Func<TEntity, TEntity, TFact>> payload)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(payload);
        if (fact.EntityId != runner.EntityId || fact.Declaration.Owner != runner.Plan.Definition.Observation)
            throw new ArgumentException("The event must belong to the transition entity.", nameof(fact));
        this.runner = runner;
        Event = fact;
        var author = new ExpressionAuthoring();
        var before = author.Input<TEntity>(TransitionBindingIds.Before.Value);
        var after = author.Input<TEntity>(TransitionBindingIds.After.Value);
        _ = author.Clr.Shape<TFact>();
        var lower = new ExpressionLowerer(author.Clr.ResolveMemberPath);
        if (lower.LowerValue(field, [before], "preview/field").RequireValue().Value is not FieldExpr member)
            throw new ArgumentException("Select a single entity field.", nameof(field));
        Field = member.Path;
        Payload = lower.LowerValue(payload, [before, after], "preview/payload").RequireValue().Value;
        var owner = fact.Declaration.Owner;
        var body = fact.Contract.Definition.Payload.Contract;
        if (Payload is CallExpr { Function: ExprFunctionNames.Object } creation)
            Payload = creation with
            {
                ReturnType = body.Type ?? throw new ArgumentException("The event requires a typed payload.", nameof(fact))
            };
        var scope = new ExprScope(bindings: [new(TransitionBindingIds.Before, owner), new(TransitionBindingIds.After, owner)]);
        Validate(member, ExprExpectation.Any, nameof(field));
        Validate(Payload, new(body.GetResultCategory(), body), nameof(payload));

        void Validate(Expr expression, ExprExpectation expectation, string parameter)
        {
            var analysis = ExprAnalyzer.Analyze(new(new("preview." + parameter), expression, scope, expectation));
            if (!analysis.Validation.IsValid)
                throw new ArgumentException(string.Join("; ", analysis.Validation.Diagnostics.Select(d => d.Message)), parameter);
        }
    }

    internal OfflineChangePreview(OfflineTransition<TEntity, TInput, TOutcome> runner,
        EntityEvent<TEntity, TFact> fact, TransitionChangeProjection projection)
    {
        this.runner = runner;
        Event = fact;
        Field = projection.Field;
        Payload = projection.Payload;
    }

    /// <summary>Field whose original and final values determine whether to project the event.</summary>
    public FieldPath Field { get; }
    /// <summary>Declared event contract. The preview adds no effects to the transition.</summary>
    public EntityEvent<TEntity, TFact> Event { get; }
    /// <summary>Portable projection over the before and after bindings.</summary>
    public Expr Payload { get; }

    /// <summary>Run the transition once and evaluate the projection only for an accepted net change.</summary>
    /// <param name="before">Complete starting snapshot.</param>
    /// <param name="input">Transition input.</param>
    /// <param name="invocation">Stable offline invocation identity.</param>
    /// <returns>The original offline result and a possible event, absent on rejection or unchanged field.</returns>
    /// <exception cref="InvalidOperationException">Execution or payload evaluation fails.</exception>
    public (OfflineTransitionResult<TEntity, TOutcome> Result, ProposedEntityEvent<TEntity, TFact>? Change)
        Execute(TEntity before, TInput input, ActivationId invocation)
    {
        var result = runner.Execute(before, input, invocation, out var original, out var candidate);
        var value = Project(result.Decision, original, candidate);
        return (result, value is { } payload ? new(Event, payload) : null);
    }

    internal ObservationValue? Project(TransitionDecision decision,
        ObservationValue original, ObservationValue candidate)
    {
        if (decision.Evidence.Definition != runner.Reference)
            throw new ArgumentException("Expected the exact transition used for this projection.", nameof(decision));
        if (!decision.IsAccepted) return null;
        var hadValue = original.TryGetField(Field, out var left);
        var hasValue = candidate.TryGetField(Field, out var right);
        if (hadValue == hasValue && left == right)
            return null;

        PortableExpressionValue Resolve(ValueBindingId id) => PortableExpressionValue.FromObservation(
            id == TransitionBindingIds.Before ? original :
            id == TransitionBindingIds.After ? candidate :
            throw new InvalidOperationException("Unknown change preview binding."));
        var value = Evaluator.Evaluate(Payload, new PortableExpressionEvaluationContext.Callbacks
        {
            Binding = Resolve,
            Field = (id, path) => Resolve(id ?? TransitionBindingIds.Before).Project(path),
            Parameter = _ => throw new InvalidOperationException("Change previews accept only before and after states.")
        });
        return value.RequireObservation("Projected event");
    }
}
