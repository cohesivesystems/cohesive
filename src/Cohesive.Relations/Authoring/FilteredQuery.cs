using System.Linq.Expressions;
using Cohesive.Authoring;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

/// <summary>Reusable typed source and invocation filter. Only the lowered query is used during reads.</summary>
public sealed class FilteredQuery<TRow, TInput> where TRow : notnull
{
    readonly Expression<Func<TRow, TInput, bool>> predicate;
    readonly Func<RelationQueryExpressionAuthoring, ClrAuthoringShape<TRow>>? shape;

    internal FilteredQuery(Expression<Func<TRow, TInput, bool>> predicate,
        Func<RelationQueryExpressionAuthoring, ClrAuthoringShape<TRow>>? shape)
    {
        this.predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        this.shape = shape;
    }

    /// <summary>Build a direct row array. Compose the filtered rows using Select, OrderBy and Take.</summary>
    public RelationQuery<TInput, TResult[]> Array<TNode, TResult>(string id,
        Func<RelationQueryExpressionBoundNode<FilterQueryNode, TRow>, RelationQueryExpressionBoundNode<TNode, TResult>> rows,
        string? name = null) where TNode : LogicalQueryNode where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);
        var (root, input) = Start();
        var result = rows(root);
        ArgumentNullException.ThrowIfNull(result);
        return result.BuildArrayQuery(new(id), new(name ?? id), input);
    }

    /// <summary>Map a parent constructor with its string identity, scalar fields and projected child collections.</summary>
    /// <remarks>Missing roots return null. Child identities are deduplicated and sorted by the canonical nested assembler.</remarks>
    public RelationQuery<TInput, TResult?> SingleOrDefault<TResult>(string id,
        Expression<Func<TRow, TResult>> projection, string? name = null) where TResult : class
    {
        ArgumentNullException.ThrowIfNull(projection);
        var (root, input) = Start();
        return NestedProjection.Build(root, projection).Build(new(id), new(name ?? id), input);
    }

    (RelationQueryExpressionBoundNode<FilterQueryNode, TRow>, RelationQueryExpressionParameter<TInput>) Start()
    {
        var author = RelationQuery.Expression();
        var parameter = predicate.Parameters[1];
        var input = author.Parameter<TInput>(parameter.Name ?? "input");
        // Use the existing marker so normal capture, ownership and type checks still apply.
        Expression<Func<TInput>> marker = () => input.Value;
        var rewrite = new BindInput(parameter, marker.Body);
        var body = rewrite.Visit(predicate.Body);
        if (!rewrite.Used)
            throw new ArgumentException("The predicate must use its invocation input.", nameof(predicate));
        var source = shape is null ? author.Source<TRow>() : author.Source(shape(author));
        return (source.Where(Expression.Lambda<Func<TRow, bool>>(body, predicate.Parameters[0])), input);
    }

    sealed class BindInput(ParameterExpression input, Expression marker) : ExpressionVisitor
    {
        internal bool Used { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node != input) return node;
            Used = true;
            return marker;
        }
    }
}
