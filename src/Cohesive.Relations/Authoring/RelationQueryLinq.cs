using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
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

    /// <summary>Projects grouping keys and exact sums and all-members decisions into an anonymous type or record.</summary>
    /// <remarks>Project every key component and Enumerable.Sum or Enumerable.All selectors. Rename or reorder
    /// fields in the constructor as needed. Unsupported expressions fail during authoring.</remarks>
    public RelationQueryExpressionBoundNode<AggregateQueryNode, TResult> Select<TResult>(
        Expression<Func<IGrouping<TKey, T>, TResult>> projection) where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(projection);
        if (projection.Body is not NewExpression result)
            throw new ArgumentException("Expected a constructor projection of group keys and aggregates.", nameof(projection));

        var owner = input.Binding.Owner;
        var fields = owner.ExpressionLowerer.ConstructorProjectionMembers(result, "group-by/select");
        var keys = KeyComponents();
        var projected = new HashSet<LambdaExpression>();
        var group = projection.Parameters[0];
        bool IsKey(Expression? value) => value is MemberExpression member && member.Expression == group
            && member.Member.Name == nameof(IGrouping<TKey, T>.Key);

        return owner.Aggregate<TNode, TResult>(input.Node, builder =>
        {
            for (var i = 0; i < fields.Length; i++)
            {
                var expression = result.Arguments[i];
                var field = fields[i];
                var target = owner.ResolveMemberPath(typeof(TResult), [field]);
                if (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Enumerable)
                    && call.Method.Name is nameof(Enumerable.Sum) or nameof(Enumerable.All) && call.Arguments.Count == 2
                    && call.Arguments[0] == group && call.Arguments[1] is LambdaExpression selector)
                {
                    var operation = call.Method.Name == nameof(Enumerable.All) ? AggregateOperator.All : AggregateOperator.Sum;
                    builder.Value(target, field.PropertyType, operation, selector, [input.Binding]);
                    continue;
                }

                var wholeKey = IsKey(expression);
                var component = expression is MemberExpression part && IsKey(part.Expression) ? part.Member : null;
                if (!wholeKey && (component is null || !keys.Any(k => k.Member == component)))
                    throw new ArgumentException($"Expected a group key, group.Sum(selector), or group.All(predicate) for '{field.Name}'.", nameof(projection));
                foreach (var keyPart in keys)
                {
                    if (!wholeKey && keyPart.Member != component) continue;
                    var path = wholeKey && keyPart.Member is { } nested
                        ? owner.ResolveMemberPath(typeof(TResult), [field, nested]) : target;
                    builder.Group(path, keyPart.Selector, [input.Binding]);
                    projected.Add(keyPart.Selector);
                }
            }
            if (projected.Count != keys.Length)
                throw new ArgumentException("The grouped projection must include every grouping key component.", nameof(projection));
        });
    }

    (PropertyInfo? Member, LambdaExpression Selector)[] KeyComponents()
    {
        if (key.Body is not NewExpression constructed) return [(null, key)];
        var members = input.Binding.Owner.ExpressionLowerer.ConstructorProjectionMembers(constructed, "group-by/key");
        if (members.IsEmpty) throw new ArgumentException("A composite key must have at least one component.");
        return members.Select((member, i) =>
            ((PropertyInfo?)member, Expression.Lambda(constructed.Arguments[i], key.Parameters))).ToArray();
    }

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
            foreach (var (member, selector) in KeyComponents())
            {
                var path = member is null ? owner.ResolveMemberPath(rowType, [keyProperty])
                    : owner.ResolveMemberPath(rowType, [keyProperty, member]);
                builder.Group(path, selector, [input.Binding]);
            }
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
