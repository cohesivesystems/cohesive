using Cohesive.Execution;
using Cohesive.Prelude;
using Cohesive.Processes.IR;
using Cohesive.Transitions.IR;
using static Cohesive.Processes.IR.ProcessDefinitionValidator;

namespace Cohesive.Processes.Authoring;

/// <summary>Optional preparation checks that need both a Process and its linked Transition bodies.</summary>
public static class ProcessPreflight
{
    /// <summary>Detect a direct Boolean branch that only a suppressed rejection could take.</summary>
    /// <remarks>Checks atomic invocations with known, opposite success and rejection values.
    /// Deliberately skips computed outcomes and indirect control flow. Does not alter execution.</remarks>
    /// <param name="model">Authored Process and its exact generated dependencies.</param>
    /// <exception cref="PreparationException">A strict call cannot reach its rejection branch.</exception>
    public static void ValidateRejectionHandling<TInput, TResult>(this ProcessModel<TInput, TResult> model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var process = model.Definition;
        var definition = process.Definition;
        if (definition.AtomicIsolation is null)
            return;

        var nodes = definition.Nodes.ToDictionary(node => node.Id);
        foreach (var call in definition.Nodes.OfType<InvokeTransitionProcessNode>())
        {
            if (call.ReturnRejection || call.Receipt is not null || call.Continuation.Output is not { } output ||
                nodes.GetValueOrDefault(call.Continuation.Edge.Target) is not ChoiceProcessNode choice)
                continue;

            var transition = model.Dependencies.FirstOrDefault(d => d.Reference == call.Transition)?.TransitionBody;
            if (transition is null || !RejectionOnly(transition, out var rejected) ||
                !choice.Cases.Any(c => Tests(c.Predicate, output.Binding, rejected)))
                continue;

            throw new UnreachableRejection(process.Reference.DefinitionId, call);
        }
    }

    // Only prove the straight-line case. A second successful path could produce the same value.
    static bool RejectionOnly(TransitionDefinition transition, out bool rejected)
    {
        rejected = false;
        if (transition.Body.Steps is not [.., OutcomeTransitionNode
                { Disposition: TransitionOutcomeDisposition.Applied or TransitionOutcomeDisposition.NoChange } terminal] ||
            transition.Body.Steps.SkipLast(1).Any(step => step is not (UpdateTransitionNode or LetTransitionNode)) ||
            !TryGetBooleanConstant(terminal.Value, out var success))
            return false;
        rejected = !success;
        return transition.Preconditions.Any(rule =>
            TryGetBooleanConstant(rule.Rejection, out var result) && result != success);
    }

    static bool Tests(Expr predicate, ValueBindingId binding, bool rejected) => predicate switch
    {
        BindingExpr result => result.Binding == binding && rejected,
        UnaryExpr { Operator: UnaryOperator.Not } negated => Tests(negated.Operand, binding, !rejected),
        BinaryExpr { Operator: BinaryOperator.Eq or BinaryOperator.Ne } comparison =>
            Compare(comparison.Left, comparison.Right, comparison.Operator, binding, rejected) ||
            Compare(comparison.Right, comparison.Left, comparison.Operator, binding, rejected),
        _ => false
    };

    static bool Compare(Expr left, Expr right, BinaryOperator op, ValueBindingId binding, bool rejected) =>
        left is BindingExpr result && result.Binding == binding &&
        TryGetBooleanConstant(right, out var constant) && (op == BinaryOperator.Eq) == (constant == rejected);

    sealed class UnreachableRejection(ExecutionDefinitionId process, InvokeTransitionProcessNode call)
        : PreparationException("process", "processes.unreachableRejection",
            $"Process '{process}', node '{call.Id}' cannot receive the rejection of '{call.Transition.DefinitionId}'. " +
            "Strict Transition aborts on refusal. Use TryTransition or onRejection: TransitionRejection.ReturnOutcome " +
            "to handle a non-writing rejection, or remove the unreachable branch to keep rollback.");
}
