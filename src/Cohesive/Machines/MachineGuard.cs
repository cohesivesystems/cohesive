using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Expressions;

namespace Cohesive.Machines;

/// <summary>Portable guard lowered by the shared expression frontend; contains no host callback.</summary>
/// <param name="Predicate">Boolean semantic expression.</param>
/// <param name="FactsBinding">Explicit immutable facts binding.</param>
/// <param name="InputBinding">Typed action input binding.</param>
/// <param name="FactsContract">Required facts contract.</param>
/// <param name="InputContract">Required action payload contract.</param>
public sealed record MachineGuard(Expr Predicate, ValueBindingId FactsBinding, ValueBindingId InputBinding,
    ValueContract FactsContract, ValueContract InputContract)
{
    /// <summary>Inspects predicate types, capabilities and dependencies through the shared analyzer.</summary>
    /// <returns>Structured expression analysis, including input dependencies.</returns>
    public ExprAnalysisResult Analyze() => ExprAnalyzer.Analyze(new(
        new("machine.guard"), Predicate,
        new ExprScope(bindings: [new(FactsBinding, FactsContract), new(InputBinding, InputContract)], implicitBinding: FactsBinding),
        ExprExpectation.Boolean));

    // Stateless evaluator and immutable capabilities are shared; activation values remain local.
    static readonly PortableExpressionReferenceEvaluator Evaluator = new(
        new(ExprSemanticsCatalog.Default.Capabilities), "machines.reference/v1");

    internal bool Evaluate(ObservationValue facts, ObservationValue input)
    {
        if (!FactsContract.IsSatisfiedByConstant(facts) || !InputContract.IsSatisfiedByConstant(input))
            throw new ArgumentException("Facts or input violates the declared machine guard contract.");
        PortableExpressionValue Resolve(ValueBindingId binding) => binding == FactsBinding
            ? PortableExpressionValue.FromObservation(facts)
            : binding == InputBinding ? PortableExpressionValue.FromObservation(input)
            : throw new InvalidOperationException("Unknown machine expression binding.");
        var value = Evaluator.Evaluate(Predicate, new PortableExpressionEvaluationContext.Callbacks
        {
            Binding = Resolve,
            Field = (binding, path) => Resolve(binding ?? FactsBinding).Project(path),
            Parameter = _ => throw new InvalidOperationException("Machine guards require explicit bindings.")
        });
        return value.RequireObservation("Machine guard").GetBoolean();
    }
}

/// <summary>Outcome of pure admission.</summary>
public enum MachineDecisionKind
{
    /// <summary>Exactly one legal edge was selected.</summary>
    Accepted,
    /// <summary>The action is absent from the protocol.</summary>
    UnknownAction,
    /// <summary>The action has no edge from this state.</summary>
    Illegal,
    /// <summary>All candidate guards are false.</summary>
    Disabled,
    /// <summary>Multiple candidate guards are true.</summary>
    Ambiguous,
    /// <summary>Available evidence cannot evaluate a predicate.</summary>
    Indeterminate
}

/// <summary>A pure decision; commitment remains with the host.</summary>
/// <param name="Kind">Admission classification.</param>
/// <param name="Edge">Selected movement for accepted decisions.</param>
/// <param name="Diagnostic">Explanation for indeterminate decisions.</param>
public sealed record MachineDecision(MachineDecisionKind Kind, MachineEdge? Edge = null, string? Diagnostic = null);

public sealed partial class MachineDefinition
{
    /// <summary>Evaluates all candidate edges under explicit facts and action input.</summary>
    /// <param name="state">Current configuration.</param>
    /// <param name="action">Protocol action.</param>
    /// <param name="facts">Explicit snapshot and environmental facts.</param>
    /// <param name="input">Action payload.</param>
    /// <returns>A decision without state mutation or external effects.</returns>
    /// <exception cref="ArgumentException">State is unknown.</exception>
    public MachineDecision Evaluate(string state, string action, ObservationValue facts, ObservationValue input)
    {
        var kind = Select(state, action, facts, input, out var selected, out var diagnostic);
        return new(kind, selected, diagnostic);
    }

    // One selection operation serves both public admission projections without allocating an
    // intermediate decision when Decide only needs the selected edge.
    MachineDecisionKind Select(string state, string action, ObservationValue facts, ObservationValue input,
        out MachineEdge? selected, out string? diagnostic)
    {
        selected = null;
        diagnostic = null;
        RequireState(state);
        if (!actionIds.Contains(action)) return MachineDecisionKind.UnknownAction;
        if (!candidatesByAction.TryGetValue((state, action), out var candidates)) return MachineDecisionKind.Illegal;
        try
        {
            foreach (var edge in candidates)
            {
                if (edge.Guard is not null && !edge.Guard.Evaluate(facts, input)) continue;
                if (selected is not null)
                {
                    selected = null;
                    return MachineDecisionKind.Ambiguous;
                }
                selected = edge;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            selected = null;
            diagnostic = error.Message;
            return MachineDecisionKind.Indeterminate;
        }
        return selected is null ? MachineDecisionKind.Disabled : MachineDecisionKind.Accepted;
    }
}
