using System.Linq.Expressions;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

/// <summary>Derive owner deltas for a serial, in-memory relation with one current row per owner.</summary>
public static class RelationDifferentiation
{
    /// <summary>Maintain changes to a keyed source without a clock.</summary>
    public static IncrementalRelation<TOwner, T> Differentiate<T, TOwner>(
        this RelationQueryExpressionBoundNode<SourceQueryNode, T> source,
        Expression<Func<T, TOwner>> owner) where T : class where TOwner : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(owner);
        return new(owner.Compile(), null, 0);
    }

    /// <summary>Derive activation and retraction from the clock predicate before grouping.</summary>
    public static IncrementalRelation<TOwner, T> Differentiate<T, TOwner>(
        this RelationQueryExpressionBoundNode<FilterQueryNode, T> source,
        RelationClock clock, Expression<Func<T, TOwner>> owner, long initialTick = 0)
        where T : class where TOwner : notnull
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new(owner.Compile(), source.CompileWindow(clock), initialTick);
    }
}
