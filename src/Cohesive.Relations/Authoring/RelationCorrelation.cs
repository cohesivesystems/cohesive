using System.Linq.Expressions;
using Cohesive.Relations.Execution;

namespace Cohesive.Relations.Authoring;

/// <summary>A portable two-row predicate over exact relation bindings. No CLR callback survives lowering.</summary>
public sealed class RelationCorrelation
{
    static readonly RelationQueryExpressionEvaluator Evaluator = new();

    internal RelationCorrelation(ValueBindingId left, ValueBindingId right, Expr predicate)
    {
        Left = left;
        Right = right;
        Predicate = predicate;
    }

    /// <summary>Binding for the proposed row.</summary>
    public ValueBindingId Left { get; }

    /// <summary>Binding for the related row.</summary>
    public ValueBindingId Right { get; }

    /// <summary>The same symbolic expression used by an explicitly authored join.</summary>
    public Expr Predicate { get; }

    /// <summary>Evaluate two complete observations. An unavailable or non-Boolean decision fails closed.</summary>
    public bool Matches(ObservationValue left, ObservationValue right)
    {
        var context = new RelationQueryExpressionContext(new Dictionary<ValueBindingId, RelationQueryExpressionBinding>
        {
            [Left] = new(left),
            [Right] = new(right)
        });
        var result = Evaluator.Evaluate(Predicate, context);
        return result.Kind == ObservationValueKind.Bool
            ? result.Bool
            : throw new InvalidOperationException("A correlation requires a Boolean decision.");
    }
}

public sealed partial class RelationQueryExpressionAuthoring
{
    /// <summary>Lower a reusable correlation over two distinct bindings in this query session.</summary>
    public RelationCorrelation Correlate<TLeft, TRight>(
        RelationQueryExpressionValueBinding<TLeft> left,
        RelationQueryExpressionValueBinding<TRight> right,
        Expression<Func<TLeft, TRight, bool>> predicate,
        string sourceReference) where TLeft : notnull where TRight : notnull
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var handles = RequireBindings(predicate, [left, right]);
        if (left.Id == right.Id)
            throw new ArgumentException("A self-correlation needs two distinct source bindings.", nameof(right));
        var lowered = Lowerer.LowerValue(predicate, handles, sourceReference).RequireValue();
        return new(left.Id, right.Id, lowered.Value);
    }
}
