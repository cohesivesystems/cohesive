using System.Collections.Immutable;
using Cohesive.Execution;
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

    /// <summary>Split only conjunctions. Input-only terms stay in the full transition.</summary>
    /// <param name="definition">Canonical transition to inspect.</param>
    /// <returns>Necessary conditions in source order. These never authorize a transition or create an obligation.</returns>
    /// <exception cref="NotSupportedException">A predicate mixes state and input inseparably or has unknown roots.</exception>
    public static ImmutableArray<TransitionStateCondition> StateConditions(this TransitionDefinition definition)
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
                throw new NotSupportedException($"Admission '{id}' combines state and input. Separate independent requirements with AND.");
            result.Add(new(id, term));
        }
    }

    static Reads Dependencies(ExecutionNodeId id, Expr value) => value switch
    {
        LiteralExpr or ConstantExpr => Reads.None,
        ParameterExpr => Reads.Input,
        // TransitionBindingIds.Observation is the implicit field root. Inputs require an
        // explicit input binding or ParameterExpr, including when both shapes share a name.
        FieldExpr field when field.Binding is null || field.Binding == TransitionBindingIds.Observation => Reads.State,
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
