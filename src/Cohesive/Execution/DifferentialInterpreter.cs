using System.Globalization;
using Cohesive.Model;
using Cohesive.Model.Expressions;

namespace Cohesive.Execution;

/// <summary>Execute symbolic replacement rules with immutable, branch-local caches.</summary>
internal static class DifferentialInterpreter
{
    static readonly PortableExpressionReferenceEvaluator Evaluator = new(new ExprCapabilityProfile(
    [
        ExprCapabilities.Constant, ExprCapabilities.TypedLiteral, ExprCapabilities.Field,
        ExprCapabilities.NestedFieldPath, ExprCapabilities.TypedField, ExprCapabilities.Parameter,
        ExprCapabilities.Conditional, ExprCapabilities.ForUnary(UnaryOperator.Not),
        ExprCapabilities.ForFunction(ExprFunctionNames.Object),
        .. Enum.GetValues<BinaryOperator>().Select(ExprCapabilities.ForBinary)
    ]), "expression differential");

    internal sealed class Frame(ObservationValue value, Frame?[] children)
    {
        internal readonly ObservationValue Value = value;
        internal readonly Frame?[] Children = children;
    }

    internal static ObservationValue Evaluate(Expr source, ObservationValue input) =>
        Evaluator.Evaluate(source, new Pass(input, ObservationValue.Changes.Identity)).RequireObservation("expression");

    internal static DifferentialState Initialize(ExprDifferential plan, ObservationValue input) =>
        new(plan, input, new Pass(input, ObservationValue.Changes.Identity).Visit(plan, null));

    internal static DifferentialUpdate Apply(DifferentialState state, Frame root, ObservationChange change)
    {
        var input = ObservationValue.Changes.Apply(state.Input, change);
        if (change is ObservationChange.Unchanged)
            return new(state, change, 0);
        var pass = new Pass(input, change);
        var next = pass.Visit(state.Plan, root);
        var output = ReferenceEquals(root, next)
            ? ObservationValue.Changes.Identity
            : ObservationValue.Changes.Diff(root.Value, next.Value);
        return new(new(state.Plan, input, next), output, pass.Evaluated);
    }

    sealed class Pass(ObservationValue input, ObservationChange change) : PortableExpressionEvaluationContext
    {
        internal int Evaluated { get; private set; }

        public override PortableExpressionValue ResolveField(ValueBindingId? binding, FieldPath path) =>
            PortableExpressionValue.FromObservation(input).Project(path);

        public override PortableExpressionValue ResolveBinding(ValueBindingId binding) => throw new NotSupportedException();
        public override PortableExpressionValue ResolveParameter(string parameter) => throw new NotSupportedException();

        internal Frame Visit(ExprDifferential plan, Frame? prior)
        {
            if (plan.Inputs.IsEmpty)
            {
                if (prior is not null && !ReadsChange(plan.Source))
                    return prior;
                var value = Run(plan.Update, this);
                return prior is not null && ObservationChangeStructure.Same(prior.Value, value)
                    ? prior : new(value, []);
            }

            Frame?[]? next = null;
            if (prior is not null)
            {
                // The old execution is a valid demand trace until its first changed operand.
                // Never visit a previously active branch after its guard changes.
                for (int i = 0; i < prior.Children.Length; i++)
                {
                    if (prior.Children[i] is not { } previous)
                        continue;
                    var current = Visit(plan.Inputs[i], previous);
                    if (ReferenceEquals(previous, current))
                        continue;
                    next ??= (Frame?[])prior.Children.Clone();
                    next[i] = current;
                    if (!ObservationChangeStructure.Same(previous.Value, current.Value))
                    {
                        // Only keep the valid prefix. A branch skipped this time must not retain stale data.
                        Array.Clear(next, i + 1, next.Length - i - 1);
                        return Recompute(plan, prior, next);
                    }
                }
                // A predicate can keep its value while its operands change. Retain their new cache.
                return next is null ? prior : new(prior.Value, next);
            }
            return Recompute(plan, null, new Frame?[plan.Inputs.Length]);
        }

        bool ReadsChange(Expr source) => source switch
        {
            FieldExpr field => change.Affects(field.Path),
            FieldRefExpr field => change.Affects(field.Path),
            _ => false
        };

        Frame Recompute(ExprDifferential plan, Frame? prior, Frame?[] next) =>
            new(Run(plan.Update, new Operands(this, plan, prior, next)), next);

        ObservationValue Run(Expr expression, PortableExpressionEvaluationContext context)
        {
            Evaluated++;
            return Evaluator.Evaluate(expression, context).RequireObservation("expression");
        }
    }

    // The canonical evaluator decides whether to demand the right operand or a conditional branch.
    sealed class Operands(Pass pass, ExprDifferential plan, Frame? prior, Frame?[] next)
        : PortableExpressionEvaluationContext
    {
        public override PortableExpressionValue ResolveParameter(string parameter)
        {
            int index = int.Parse(parameter, CultureInfo.InvariantCulture);
            var frame = next[index] ??= pass.Visit(plan.Inputs[index], prior?.Children[index]);
            return PortableExpressionValue.FromObservation(frame.Value);
        }

        public override PortableExpressionValue ResolveBinding(ValueBindingId binding) => throw new NotSupportedException();
        public override PortableExpressionValue ResolveField(ValueBindingId? binding, FieldPath path) => throw new NotSupportedException();
    }
}
