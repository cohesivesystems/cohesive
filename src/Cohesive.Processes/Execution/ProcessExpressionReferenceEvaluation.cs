using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Processes.IR;

namespace Cohesive.Processes.Execution;

/// <summary>Evaluates a Process expression against retained coordination-local binding evidence.</summary>
/// <remarks>Owned by one reducer or validation pass. Evaluation is synchronous and non-reentrant.</remarks>
internal sealed class ProcessExpressionReferenceEvaluation
{
    readonly Dictionary<ValueBindingId, PortableValue> values = [];
    readonly PortableExpressionEvaluationContext context;

    internal ProcessExpressionReferenceEvaluation()
    {
        context = new PortableExpressionEvaluationContext.Callbacks
        {
            Binding = Resolve,
            Field = (binding, path) => values.TryGetValue(binding ?? ProcessBindingIds.Input, out var value)
                ? PortableExpressionValue.FromPortable(value).Project(path)
                : PortableExpressionValue.Absent,
            Parameter = static _ => PortableExpressionValue.Absent
        };
    }

    PortableExpressionValue Resolve(ValueBindingId binding) =>
        values.TryGetValue(binding, out var value)
            ? PortableExpressionValue.FromPortable(value)
            : PortableExpressionValue.Absent;

    /// <summary>Evaluates one expression with an optional local binding that overrides retained state.</summary>
    /// <param name="evaluator">Portable expression evaluator configured for the Process language closure.</param>
    /// <param name="expression">Canonical Process expression to evaluate.</param>
    /// <param name="bindings">Retained bindings visible to the owning token.</param>
    /// <param name="localBinding">Optional local binding identity to overlay for this evaluation.</param>
    /// <param name="localValue">Value paired with <paramref name="localBinding"/>.</param>
    /// <returns>The portable expression value produced from the exact retained binding environment.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="evaluator"/>, <paramref name="expression"/>, or a supplied binding value is
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Only one of <paramref name="localBinding"/> and <paramref name="localValue"/> is supplied, or
    /// <paramref name="bindings"/> contains a null or duplicate entry.
    /// </exception>
    public PortableExpressionValue Evaluate(
        PortableExpressionReferenceEvaluator evaluator,
        Expr expression,
        ImmutableArray<ProcessBindingValue> bindings,
        ValueBindingId? localBinding = null,
        PortableValue? localValue = null) =>
        Evaluate(evaluator, expression, bindings, out _, localBinding, localValue);

    // A direct binding already owns an immutable typed value. Return it alongside
    // the evaluation while the checked index (including local overrides) is live.
    internal PortableExpressionValue Evaluate(
        PortableExpressionReferenceEvaluator evaluator,
        Expr expression,
        ImmutableArray<ProcessBindingValue> bindings,
        out PortableValue? direct,
        ValueBindingId? localBinding = null,
        PortableValue? localValue = null)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        ArgumentNullException.ThrowIfNull(expression);
        if (localBinding.HasValue != (localValue is not null))
        {
            throw new ArgumentException("A local Process expression binding requires both identity and value.");
        }

        // Reuse the index and delegates, never the contents. An expression can be
        // followed by a different token, a partition override or a suspended host call.
        try
        {
            values.EnsureCapacity(checked(bindings.Length + (localBinding.HasValue ? 1 : 0)));
            foreach (var binding in bindings)
            {
                if (binding is null)
                {
                    throw new ArgumentException(
                        "Retained Process expression bindings cannot contain a null entry.",
                        nameof(bindings));
                }

                ArgumentNullException.ThrowIfNull(binding.Value);
                if (!values.TryAdd(binding.Binding, binding.Value))
                {
                    throw new ArgumentException(
                        $"Retained Process expression binding '{binding.Binding.Value}' is duplicated.",
                        nameof(bindings));
                }
            }

            if (localBinding is { } identity && localValue is { } value)
            {
                values[identity] = value;
            }

            var result = evaluator.Evaluate(expression, context);
            direct = expression is BindingExpr reference ? values.GetValueOrDefault(reference.Binding) : null;
            return result;
        }
        finally
        {
            values.Clear();
        }
    }
}
