using System.Reflection;
using Cohesive.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

/// <summary>A logical tick input. Its canonical representation is a required Int64 query parameter.</summary>
public sealed class RelationClock : IExpressionParameterMarker
{
    internal RelationClock(RelationQueryExpressionParameter<long> parameter) => Parameter = parameter;

    /// <summary>The underlying input for point-in-time query evaluation.</summary>
    public RelationQueryExpressionParameter<long> Parameter { get; }

    /// <summary>Marker for the current logical tick inside a relation expression.</summary>
    public long Value => Parameter.Value;

    string IExpressionParameterMarker.ParameterId => Parameter.Id.Value;
    object IExpressionParameterMarker.Owner => Parameter.Owner;
}

public sealed partial class RelationQueryExpressionAuthoring
{
    /// <summary>Declare a clock in this relation's parameter namespace.</summary>
    public RelationClock Clock(string id = "now") => new(Parameter<long>(id));
}

public sealed partial class RelationQueryAuthoringCore
{
    internal FilterQueryNode WindowFilter(RelationQueryNodeHandle<FilterQueryNode> handle, ValueBindingId binding)
    {
        RequireNode(handle, nameof(handle));
        var filter = (FilterQueryNode)nodesById[handle.Id];
        if (nodesById[filter.Input] is not SourceQueryNode source || source.Binding != binding)
            throw new NotSupportedException("Incremental windows require a filter directly on one source.");
        return filter;
    }
}

/// <summary>Derive an incremental activation and retraction plan from a canonical filter.</summary>
public static class RelationWindowAuthoring
{
    /// <summary>Compile a half-open interval over two direct Int64 properties of one source.</summary>
    public static CompiledWindow<TRow> CompileWindow<TRow>(
        this RelationQueryExpressionBoundNode<FilterQueryNode, TRow> relation, RelationClock clock)
        where TRow : class
    {
        ArgumentNullException.ThrowIfNull(relation);
        ArgumentNullException.ThrowIfNull(clock);
        var binding = relation.Binding;
        if (!ReferenceEquals(clock.Parameter.Owner, binding.Owner))
            throw new ArgumentException("The clock belongs to a different relation.", nameof(clock));
        var filter = relation.Node.Owner!.WindowFilter(relation.Node, binding.Id);
        return Compile<TRow>(filter, binding, new ParameterExpr(clock.Parameter.Id.Value));
    }

    internal static CompiledWindow<TRow> Compile<TRow>(FilterQueryNode filter,
        RelationQueryExpressionValueBinding<TRow> binding, ParameterExpr point) where TRow : class
    {
        if (filter.Predicate is not BinaryExpr(BinaryOperator.And, var first, var second))
            throw Unsupported();

        var lower = Bound(first, true) ?? Bound(second, true);
        var upper = Bound(first, false) ?? Bound(second, false);
        if (lower is null || upper is null)
            throw Unsupported();

        var match = new TemporalPointInIntervalMatch(point, new TemporalInterval(
            new ExpressionTemporalIntervalBound(lower, TemporalBoundaryInclusion.Inclusive),
            new ExpressionTemporalIntervalBound(upper, TemporalBoundaryInclusion.Exclusive)));
        return new(match, Getter(lower), Getter(upper));

        FieldExpr? Bound(Expr term, bool start) => term switch
        {
            BinaryExpr(var op, FieldExpr field, ParameterExpr p)
                when p == point && op == (start ? BinaryOperator.Le : BinaryOperator.Gt) => field,
            BinaryExpr(var op, ParameterExpr p, FieldExpr field)
                when p == point && op == (start ? BinaryOperator.Ge : BinaryOperator.Lt) => field,
            _ => null
        };

        Func<TRow, long> Getter(FieldExpr field)
        {
            if (field.Binding != binding.Id)
                throw Unsupported();
            foreach (var property in typeof(TRow).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.PropertyType != typeof(long) || property.GetMethod is not { IsPublic: true } getter
                    || property.GetIndexParameters().Length != 0)
                    continue;
                if (binding.MemberPathResolver!(typeof(TRow), [property]) == field.Path)
                    return getter.CreateDelegate<Func<TRow, long>>();
            }
            throw Unsupported();
        }

        static NotSupportedException Unsupported() =>
            new("Expected a half-open filter From <= clock.Value && clock.Value < Until with two direct Int64 fields.");
    }
}
