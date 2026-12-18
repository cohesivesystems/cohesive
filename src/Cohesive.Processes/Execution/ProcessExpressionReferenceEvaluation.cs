using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Processes.IR;

namespace Cohesive.Processes.Execution;

/// <summary>Evaluates a Process expression against retained coordination-local binding evidence.</summary>
/// <remarks>Owned by one reducer or validation pass. Evaluation is synchronous and non-reentrant.</remarks>
internal sealed class ProcessExpressionReferenceEvaluation
{
    Dictionary<ValueBindingId, PortableValue>? values;
    ProcessBindingValue? selected;
    readonly PortableExpressionEvaluationContext context;

    internal ProcessExpressionReferenceEvaluation()
    {
        context = new PortableExpressionEvaluationContext.Callbacks
        {
            Binding = Resolve,
            Field = (binding, path) => Resolve(binding ?? ProcessBindingIds.Input).Project(path),
            Parameter = static _ => PortableExpressionValue.Absent
        };
    }

    PortableExpressionValue Resolve(ValueBindingId binding) =>
        selected is { } entry && entry.Binding == binding
            ? PortableExpressionValue.FromPortable(entry.Value)
            : values is not null && values.TryGetValue(binding, out var value)
                ? PortableExpressionValue.FromPortable(value)
                : PortableExpressionValue.Absent;

    // A leaf needs at most one binding. Check the entire snapshot for strict
    // ordering even after finding it, so unused duplicates still fail. Unordered
    // snapshots take the normal index path, which also diagnoses null entries.
    static bool TrySelect(Expr expression, ImmutableArray<ProcessBindingValue> bindings,
        out ProcessBindingValue? match)
    {
        match = null;
        ValueBindingId? key;
        switch (expression)
        {
            case BindingExpr reference: key = reference.Binding; break;
            case FieldExpr field: key = field.Binding ?? ProcessBindingIds.Input; break;
            case FieldRefExpr: key = ProcessBindingIds.Input; break;
            case ConstantExpr or LiteralExpr: key = null; break;
            default: return false;
        }
        for (var i = 0; i < bindings.Length; i++)
        {
            var current = bindings[i];
            if (current?.Value is null || (i > 0 &&
                string.CompareOrdinal(bindings[i - 1].Binding.Value, current.Binding.Value) >= 0))
                return false;
            if (current.Binding == key)
                match = current;
        }
        return true;
    }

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
            if (localBinding is null && TrySelect(expression, bindings, out var match))
            {
                selected = match;
                direct = expression is BindingExpr ? match?.Value : null;
                return evaluator.Evaluate(expression, context);
            }

            values ??= [];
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
            selected = null;
            values?.Clear();
        }
    }
}
