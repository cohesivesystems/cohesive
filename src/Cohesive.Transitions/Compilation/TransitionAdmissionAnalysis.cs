using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Compilation;

/// <summary>One necessary precondition evaluable before an invocation has an input.</summary>
/// <param name="Node">Original transition admission node.</param>
/// <param name="Predicate">Conjunct over the initial observation.</param>
public sealed record TransitionStateCondition(ExecutionNodeId Node, Expr Predicate);

/// <summary>Separate observation-only admission conditions from input validation without evaluating a transition.</summary>
public static class TransitionAdmissionAnalysis
{
    [Flags]
    enum Reads { None = 0, State = 1, Input = 2 }

    /// <summary>Split conjunctions. Input checks and comparisons of observation and input fields
    /// remain obligations of the full transition, never predicates on an unreceived result.</summary>
    /// <param name="definition">Canonical transition to inspect.</param>
    /// <returns>Necessary conditions in source order. These never authorize a transition or create an obligation.</returns>
    /// <exception cref="NotSupportedException">Unknown roots or mixed expressions other than direct comparisons.</exception>
    public static ImmutableArray<TransitionStateCondition> StateConditions(this TransitionDefinition definition)
        => Collect(definition, null);

    /// <summary>Find state conditions for dispatch into an empty receipt field.
    /// An empty-or-identical guard is satisfied by that dispatch prerequisite.
    /// The caller must independently require an empty target and run the complete transition on reply.</summary>
    /// <param name="definition">The original completion transition.</param>
    /// <param name="target">Stored receipt field on the observation.</param>
    /// <param name="reference">Incoming receipt reference field on the input.</param>
    public static ImmutableArray<TransitionStateCondition> StateConditionsForReceipt(
        this TransitionDefinition definition, FieldPath target, FieldPath reference)
    {
        if (!target.TryGetDirectFieldName(out _) || !reference.TryGetDirectFieldName(out var name))
            throw new ArgumentException("Receipt matching requires direct fields.");
        return Collect(definition, new ReceiptPair(target, reference, name));
    }

    static ImmutableArray<TransitionStateCondition> Collect(TransitionDefinition definition, ReceiptPair? receipt)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var result = ImmutableArray.CreateBuilder<TransitionStateCondition>();
        foreach (var rule in definition.Preconditions)
            Visit(rule.Id, rule.Predicate);
        return result.ToImmutable();

        void Visit(ExecutionNodeId id, Expr term)
        {
            if (term is BinaryExpr { Operator: BinaryOperator.And } andTerm)
            {
                Visit(id, andTerm.Left);
                Visit(id, andTerm.Right);
                return;
            }
            var reads = Dependencies(id, term);
            if (reads == Reads.Input) return;
            if (reads.HasFlag(Reads.Input))
            {
                // Only defer a comparison whose operands are individual fields. A mixed OR or
                // conditional could hide an independent state gate that must precede dispatch.
                if (term is BinaryExpr
                    {
                        Operator: BinaryOperator.Eq or BinaryOperator.Ne or BinaryOperator.Lt or
                                  BinaryOperator.Le or BinaryOperator.Gt or BinaryOperator.Ge,
                        Left: FieldExpr or ParameterExpr,
                        Right: FieldExpr or ParameterExpr
                    })
                    return;
                if (term is BinaryExpr { Operator: BinaryOperator.Or } either &&
                    receipt is { } pair && pair.AllowsReplay(either))
                    return;
                throw new NotSupportedException($"Admission '{id}' combines state and input. Use a direct comparison or separate independent requirements with AND.");
            }
            result.Add(new(id, term));
        }
    }

    // Match only the declared target and response field. Neither disjunct is a general
    // precondition on state: the original guard still permits re-recording the same receipt.
    readonly record struct ReceiptPair(FieldPath Target, FieldPath Reference, string Name)
    {
        public bool AllowsReplay(BinaryExpr either) =>
            Empty(either.Left) && Same(either.Right) || Empty(either.Right) && Same(either.Left);

        bool Empty(Expr term) => OtherOperand(term) is ConstantExpr { Value.String: "" } or LiteralExpr { Value.String: "" };

        Expr? OtherOperand(Expr term)
        {
            if (term is not BinaryExpr { Operator: BinaryOperator.Eq } eq) return null;
            if (Stored(eq.Left)) return eq.Right;
            return Stored(eq.Right) ? eq.Left : null;
        }

        bool Stored(Expr term) => term is FieldExpr field && field.Path == Target && IsObservation(field);

        bool Same(Expr term) => OtherOperand(term) switch
        {
            ParameterExpr parameter => parameter.Parameter == Name,
            FieldExpr field => field.Binding == TransitionBindingIds.Input && field.Path == Reference,
            _ => false
        };
    }

    static bool IsObservation(FieldExpr field) =>
        field.Binding is null || field.Binding == TransitionBindingIds.Observation;

    static Reads Dependencies(ExecutionNodeId id, Expr value) => value switch
    {
        LiteralExpr or ConstantExpr => Reads.None,
        ParameterExpr => Reads.Input,
        // TransitionBindingIds.Observation is the implicit field root. Inputs require an
        // explicit input binding or ParameterExpr, including when both shapes share a name.
        FieldExpr field when IsObservation(field) => Reads.State,
        FieldExpr field when field.Binding == TransitionBindingIds.Input => Reads.Input,
        BindingExpr root when root.Binding == TransitionBindingIds.Input => Reads.Input,
        BindingExpr root when root.Binding == TransitionBindingIds.Observation => Reads.State,
        UnaryExpr unary => Dependencies(id, unary.Operand),
        BinaryExpr binary => Dependencies(id, binary.Left) | Dependencies(id, binary.Right),
        ConditionalExpr condition => Dependencies(id, condition.Test) | Dependencies(id, condition.IfTrue) | Dependencies(id, condition.IfFalse),
        CallExpr call => call.Arguments.Aggregate(Reads.None, (all, arg) => all | Dependencies(id, arg)),
        _ => throw new NotSupportedException($"Unknown admission dependency '{value.GetType().Name}' at '{id}'.")
    };
}
