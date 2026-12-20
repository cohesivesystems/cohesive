using System.Collections.Immutable;
using System.Globalization;
using Cohesive.Execution;

namespace Cohesive.Model.Expressions;

/// <summary>An immutable change propagation plan for one root observation. Each node retains its source IR.</summary>
public sealed class ExprDifferential
{
    internal ExprDifferential(Expr source, Expr update, ImmutableArray<ExprDifferential> inputs)
    {
        Source = source;
        Update = update;
        Inputs = inputs;
    }

    /// <summary>Original expression, before differentiation.</summary>
    public Expr Source { get; }

    /// <summary>
    /// Local update expression. Parameter n reads the updated value of Inputs[n] on demand.
    /// Field leaves read the new root. If no active operand changes, reuse the prior result instead.
    /// </summary>
    public Expr Update { get; }

    /// <summary>Operand differentials in source evaluation order, including dormant branches.</summary>
    public ImmutableArray<ExprDifferential> Inputs { get; }

    /// <summary>Evaluate the original expression directly without building maintenance state.</summary>
    /// <param name="input">Root observation for unbound fields.</param>
    /// <returns>The full result, including undefined for an absent field.</returns>
    /// <exception cref="InvalidOperationException">The portable interpreter rejected an operand or operation.</exception>
    public ObservationValue Evaluate(ObservationValue input) => DifferentialInterpreter.Evaluate(Source, input);

    /// <summary>Evaluate once and capture the results of the active subexpressions.</summary>
    /// <param name="input">Initial root observation.</param>
    /// <returns>Immutable state that can be advanced or forked independently.</returns>
    /// <exception cref="InvalidOperationException">The portable interpreter rejected an operand or operation.</exception>
    public DifferentialState Initialize(ObservationValue input) => DifferentialInterpreter.Initialize(this, input);
}

/// <summary>Symbolic change propagation for the single-root fragment of the portable expression language.</summary>
public static class ExprDifferentiation
{
    /// <summary>
    /// Derive an update expression per operator. Scalar operations use exact replacement semantics,
    /// preserving checked arithmetic and the portable interpreter's lazy evaluation order.
    /// </summary>
    /// <param name="expression">Pure expression over unbound fields of one observation.</param>
    /// <returns>A reusable, inspectable differential with no captured input values.</returns>
    /// <exception cref="ArgumentNullException">The expression is null.</exception>
    /// <exception cref="NotSupportedException">An expression, function or path is outside the supported fragment.</exception>
    public static ExprDifferential Differentiate(this Expr expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression switch
        {
            LiteralExpr or ConstantExpr => new(expression, expression, []),
            FieldExpr { Binding: null } field => Field(expression, field.Path),
            FieldRefExpr field => Field(expression, field.Path),
            UnaryExpr { Operator: UnaryOperator.Not } unary =>
                new(expression, unary with { Operand = Slot(0) }, [Differentiate(unary.Operand)]),
            BinaryExpr binary when Enum.IsDefined(binary.Operator) =>
                new(expression, binary with { Left = Slot(0), Right = Slot(1) },
                    [Differentiate(binary.Left), Differentiate(binary.Right)]),
            ConditionalExpr condition =>
                new(expression, condition with { Test = Slot(0), IfTrue = Slot(1), IfFalse = Slot(2) },
                    [Differentiate(condition.Test), Differentiate(condition.IfTrue), Differentiate(condition.IfFalse)]),
            CallExpr { Function: ExprFunctionNames.Object } call when call.Arguments.Length % 2 == 0 =>
                new(expression, call with { Arguments = [.. Enumerable.Range(0, call.Arguments.Length).Select(Slot)] },
                    [.. call.Arguments.Select(Differentiate)]),
            CallExpr call => throw new NotSupportedException($"Cannot differentiate call '{call.Function}' with {call.Arguments.Length} arguments."),
            _ => throw new NotSupportedException($"Cannot differentiate {expression.GetType().Name} in a single observation.")
        };
    }

    static Expr Slot(int index) => Expr.Param(index.ToString(CultureInfo.InvariantCulture));

    static ExprDifferential Field(Expr expression, FieldPath path)
    {
        if (path.Segments.IsDefaultOrEmpty || path.Segments[0].Segment == ExprFieldRoots.CurrentItem ||
            path.Segments.Any(s => s.Kind != SegmentKind.Field || string.IsNullOrWhiteSpace(s.Segment)))
            throw new NotSupportedException($"Differentiation requires an unbound record path, received '{path}'.");
        return new(expression, expression, []);
    }
}

/// <summary>An immutable input and its cached active expression tree.</summary>
public sealed class DifferentialState
{
    readonly DifferentialInterpreter.Frame root;

    internal DifferentialState(ExprDifferential plan, ObservationValue input, DifferentialInterpreter.Frame root)
        => (Plan, Input, this.root) = (plan, input, root);

    /// <summary>Plan shared by all versions of this state.</summary>
    public ExprDifferential Plan { get; }

    /// <summary>Input against which the next change is interpreted.</summary>
    public ObservationValue Input { get; }

    /// <summary>Current expression result.</summary>
    public ObservationValue Value => root.Value;

    /// <summary>Apply an input edit without modifying this state, including on failure.</summary>
    /// <param name="change">An edit relative to Input.</param>
    /// <returns>The new state, the output edit relative to Value, and the number of local expressions evaluated.</returns>
    /// <exception cref="ArgumentException">The input edit is invalid.</exception>
    /// <exception cref="InvalidOperationException">The updated expression fails evaluation.</exception>
    public DifferentialUpdate Apply(ObservationChange change) =>
        ApplyValidated(change, ObservationValue.Changes.Apply(Input, change));

    // Only for SDK interpreters that already validated and applied this edit to Input.
    internal DifferentialUpdate ApplyValidated(ObservationChange change, ObservationValue result) =>
        DifferentialInterpreter.Apply(this, root, change, result);
}

/// <summary>One successful change propagation step.</summary>
/// <param name="State">State for the next edit, including when the output is unchanged.</param>
/// <param name="Change">Edit taking the previous result to the new result.</param>
/// <param name="EvaluatedNodes">Number of executed update expressions, excluding reused results.</param>
public readonly record struct DifferentialUpdate(DifferentialState State, ObservationChange Change, int EvaluatedNodes);
