using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

/// <summary>Accumulates ordering keys into one canonical order node before paging.</summary>
public sealed class RelationQueryOrderedRows<TNode, T> where TNode : LogicalQueryNode where T : notnull
{
    readonly RelationQueryExpressionBoundNode<TNode, T> input;
    readonly ImmutableArray<RelationQueryExpressionOrdering> keys;

    internal RelationQueryOrderedRows(RelationQueryExpressionBoundNode<TNode, T> input,
        ImmutableArray<RelationQueryExpressionOrdering> keys) => (this.input, this.keys) = (input, keys);

    /// <summary>Appends an ascending tie-breaker.</summary>
    public RelationQueryOrderedRows<TNode, T> ThenBy<TKey>(Expression<Func<T, TKey>> key) =>
        new(input, keys.Add(input.Binding.Owner.Ordering(key, input.Binding, QuerySortDirection.Ascending, QueryNullPlacement.First)));

    /// <summary>Appends a descending tie-breaker.</summary>
    public RelationQueryOrderedRows<TNode, T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key) =>
        new(input, keys.Add(input.Binding.Owner.Ordering(key, input.Binding, QuerySortDirection.Descending)));

    /// <summary>Builds the ordered branch for composition without a row limit.</summary>
    public RelationQueryExpressionBoundNode<OrderQueryNode, T> AsOrdered() =>
        new(input.Binding.Owner.Order(input.Node, keys), input.Binding, input.RelationRoot);

    /// <summary>Applies the existing positive page bound after the complete ordering.</summary>
    public RelationQueryExpressionBoundNode<PageQueryNode, T> Take(int count) => AsOrdered().Take(count);
}

/// <summary>Grouping handle supporting Where(g => g.All(predicate)) over a scalar or composite key.</summary>
public sealed class RelationQueryGroups<TNode, T, TKey>
    where TNode : LogicalQueryNode where T : notnull where TKey : notnull
{
    readonly RelationQueryExpressionBoundNode<TNode, T> input;
    readonly Expression<Func<T, TKey>> key;

    internal RelationQueryGroups(RelationQueryExpressionBoundNode<TNode, T> input, Expression<Func<T, TKey>> key) =>
        (this.input, this.key) = (input, key ?? throw new ArgumentNullException(nameof(key)));

    /// <summary>Keeps keys of nonempty groups whose rows all satisfy the supplied predicate.</summary>
    public RelationQueryAcceptedGroups<T, TKey> Where(Expression<Func<IGrouping<TKey, T>, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (predicate.Body is not MethodCallExpression call || call.Method.DeclaringType != typeof(Enumerable)
            || call.Method.Name != nameof(Enumerable.All) || call.Arguments[0] != predicate.Parameters[0]
            || call.Arguments[1] is not Expression<Func<T, bool>> test)
            throw new ArgumentException("Expected group => group.All(row => predicate).", nameof(predicate));

        var owner = input.Binding.Owner;
        var rowType = typeof(RelationQueryGroupDecision<TKey>);
        var aggregate = owner.Aggregate<TNode, RelationQueryGroupDecision<TKey>>(input.Node, builder =>
        {
            var keyProperty = typeof(RelationQueryGroupDecision<TKey>).GetProperty(nameof(RelationQueryGroupDecision<TKey>.Key))!;
            if (key.Body is NewExpression constructed)
            {
                var members = owner.ExpressionLowerer.GroupKeyMembers(constructed);
                if (members.IsEmpty) throw new ArgumentException("A composite key must have at least one component.");
                for (var i = 0; i < members.Length; i++)
                    builder.Group(owner.ResolveMemberPath(rowType, [keyProperty, members[i]]),
                        Expression.Lambda(constructed.Arguments[i], key.Parameters), [input.Binding]);
            }
            else
                builder.Group(r => r.Key, key, input.Binding);
            builder.Value(r => r.Accepted, AggregateOperator.All, test, [input.Binding]);
        });
        return new(aggregate.Where(r => r.Accepted));
    }
}

/// <summary>Internal canonical projection for grouped eligibility.</summary>
internal sealed record RelationQueryGroupDecision<TKey>([property: System.Diagnostics.CodeAnalysis.NotNull] TKey Key, bool Accepted) where TKey : notnull;

/// <summary>Keys retained by a grouped All filter.</summary>
public sealed class RelationQueryAcceptedGroups<T, TKey> where T : notnull where TKey : notnull
{
    readonly RelationQueryExpressionBoundNode<FilterQueryNode, RelationQueryGroupDecision<TKey>> rows;
    internal RelationQueryAcceptedGroups(RelationQueryExpressionBoundNode<FilterQueryNode, RelationQueryGroupDecision<TKey>> rows) =>
        this.rows = rows;

    /// <summary>Projects group keys into result rows.</summary>
    public RelationQueryExpressionBoundNode<ProjectQueryNode, TResult> Select<TResult>(
        Expression<Func<IGrouping<TKey, T>, TResult>> projection) where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(projection);
        var row = Expression.Parameter(typeof(RelationQueryGroupDecision<TKey>), "group");
        var body = new KeyProjection(projection.Parameters[0],
            Expression.Property(row, nameof(RelationQueryGroupDecision<TKey>.Key))).Visit(projection.Body);
        return rows.Select(Expression.Lambda<Func<RelationQueryGroupDecision<TKey>, TResult>>(body, row));
    }

    sealed class KeyProjection(ParameterExpression group, MemberExpression key) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node) =>
            node.Expression == group && node.Member.Name == nameof(IGrouping<TKey, T>.Key) ? key : base.VisitMember(node);

        protected override Expression VisitParameter(ParameterExpression node) => node == group
            ? throw new ArgumentException("Only the group key is available after grouped All.") : base.VisitParameter(node);
    }
}
