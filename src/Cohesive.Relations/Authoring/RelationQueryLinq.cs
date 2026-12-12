using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using Cohesive.Model;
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

/// <summary>Groups by a scalar or composite key for aggregate projections and predicates.</summary>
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

    /// <summary>Filters nonempty groups before projecting keys, Sum and All.</summary>
    /// <remarks>Where and Select share one distinct Sum and one distinct All. For more,
    /// project all aggregates with Select first and filter the projected fields.</remarks>
    public RelationQueryAcceptedGroups<T, TKey> Where(Expression<Func<IGrouping<TKey, T>, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var terms = new GroupTerms(input.Binding, predicate.Parameters[0]);
        terms.Visit(predicate.Body);
        if (terms.Sum is null && terms.All is null)
            throw new ArgumentException("A grouped filter requires Sum or All.", nameof(predicate));

        // Wait for Select before emitting the aggregate. A projection can introduce a
        // measure missing from the predicate, and each branch needs its own combined set.
        return new(projection => BuildFilter(predicate, terms.WithProjection(projection)));
    }

    FilteredGroupRows BuildFilter(Expression<Func<IGrouping<TKey, T>, bool>> predicate, GroupTerms terms)
    {
        if (terms.Sum is null) return Filter(g => new RelationQueryGroupDecision<TKey>(g.Key, false));
        if (terms.Sum.Type == typeof(long)) return WithSum<long>();
        if (terms.Sum.Type == typeof(int)) return WithSum<int>();
        // GroupTerms has checked that the only other supported sum width is decimal.
        return WithSum<decimal>();

        FilteredGroupRows WithSum<TNumber>() where TNumber : struct =>
            terms.All is null
                ? Filter(g => new GroupSum<TKey, TNumber>(g.Key, default))
                : Filter(g => new GroupCoverage<TKey, TNumber>(g.Key, default, false));

        FilteredGroupRows Filter<TRow>(Expression<Func<IGrouping<TKey, T>, TRow>> shape) where TRow : notnull
        {
            var group = predicate.Parameters[0];
            List<Expression> arguments = [Expression.Property(group, nameof(IGrouping<TKey, T>.Key))];
            if (terms.Sum is { } sum) arguments.Add(sum);
            if (terms.All is { } all) arguments.Add(all);
            var projection = ((NewExpression)shape.Body).Update(arguments);
            var aggregate = Select(Expression.Lambda<Func<IGrouping<TKey, T>, TRow>>(projection, group));
            var row = Expression.Parameter(typeof(TRow), "group");
            var filter = new GroupReferences<TKey, T>(group, row).Visit(predicate.Body);
            var accepted = aggregate.Where(Expression.Lambda<Func<TRow, bool>>(filter, row));
            return new(accepted.Node, accepted.Binding, accepted.RelationRoot);
        }
    }
}

internal sealed class GroupTerms(RelationQueryExpressionValueBinding input, ParameterExpression group) : ExpressionVisitor
{
    public MethodCallExpression? Sum { get; private set; }
    public MethodCallExpression? All { get; private set; }

    public GroupTerms WithProjection(LambdaExpression projection)
    {
        var projected = new GroupTerms(input, projection.Parameters[0]);
        projected.Visit(projection.Body);
        return new(input, group)
        {
            Sum = Combine(Sum, projected.Sum),
            All = Combine(All, projected.All)
        };
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Arguments.Count == 0 || node.Arguments[0] != group)
            return base.VisitMethodCall(node);
        if (node.Method.DeclaringType != typeof(Enumerable) || node.Arguments.Count != 2
            || node.Arguments[1] is not LambdaExpression)
            throw new ArgumentException("Expected a grouped Sum or All with a row selector.");
        switch (node.Method.Name)
        {
            case nameof(Enumerable.Sum):
                if (node.Type != typeof(int) && node.Type != typeof(long) && node.Type != typeof(decimal))
                    throw new ArgumentException("Grouped Sum requires Int32, Int64 or Decimal.");
                Sum = Combine(Sum, node);
                break;
            case nameof(Enumerable.All):
                All = Combine(All, node);
                break;
            default:
                throw new ArgumentException("Expected a grouped Sum or All with a row selector.");
        }
        return node;
    }

    MethodCallExpression? Combine(MethodCallExpression? first, MethodCallExpression? next)
    {
        if (next is null) return first;
        if (first is null) return next.Update(null, [group, next.Arguments[1]]);
        // Compare canonical selectors on the same binding. Parameter spelling is immaterial,
        // but a different result width or field must never read the other aggregate's value.
        var owner = input.Owner;
        Expr Lower(MethodCallExpression call)
        {
            var selector = (LambdaExpression)call.Arguments[1];
            return owner.ExpressionLowerer.LowerValue(selector, owner.RequireBindings(selector, [input]),
                "group-by/selector").RequireValue().Value;
        }
        if (first.Type != next.Type || Lower(first) != Lower(next))
            throw new ArgumentException($"Only one distinct {next.Method.Name} is supported across grouped Where and Select. "
                + "Project additional aggregates with Select first.");
        return first;
    }
}

internal sealed class GroupReferences<TKey, T>(ParameterExpression group, ParameterExpression row)
    : ExpressionVisitor where TKey : notnull
{
    protected override Expression VisitMember(MemberExpression node) =>
        node.Expression == group && node.Member.Name == nameof(IGrouping<TKey, T>.Key)
            ? Expression.Property(row, nameof(RelationQueryGroupDecision<TKey>.Key)) : base.VisitMember(node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        // GroupTerms already validated each use and the identity of repeated selectors.
        if (node.Arguments.Count == 0 || node.Arguments[0] != group)
            return base.VisitMethodCall(node);
        return Expression.Property(row, node.Method.Name == nameof(Enumerable.Sum)
            ? nameof(GroupSum<TKey, int>.Total) : nameof(RelationQueryGroupDecision<TKey>.Accepted));
    }

    protected override Expression VisitParameter(ParameterExpression node) => node == group
        ? throw new ArgumentException("Expected a group key, Sum or All.") : base.VisitParameter(node);
}

internal sealed record RelationQueryGroupDecision<TKey>([property: System.Diagnostics.CodeAnalysis.NotNull] TKey Key,
    bool Accepted) where TKey : notnull;
internal sealed record GroupSum<TKey, TNumber>([property: System.Diagnostics.CodeAnalysis.NotNull] TKey Key,
    TNumber Total) where TKey : notnull where TNumber : struct;
internal sealed record GroupCoverage<TKey, TNumber>([property: System.Diagnostics.CodeAnalysis.NotNull] TKey Key,
    TNumber Total, bool Accepted) where TKey : notnull where TNumber : struct;

internal sealed record FilteredGroupRows(RelationQueryNodeHandle<FilterQueryNode> Node,
    RelationQueryExpressionValueBinding Binding, RelationQueryExpressionValueBinding? Root);

/// <summary>Groups retained by a grouped aggregate filter.</summary>
public sealed class RelationQueryAcceptedGroups<T, TKey> where T : notnull where TKey : notnull
{
    readonly Func<LambdaExpression, FilteredGroupRows> build;

    internal RelationQueryAcceptedGroups(Func<LambdaExpression, FilteredGroupRows> build) => this.build = build;

    /// <summary>Projects keys and the shared or newly requested Sum and All results.</summary>
    public RelationQueryExpressionBoundNode<ProjectQueryNode, TResult> Select<TResult>(
        Expression<Func<IGrouping<TKey, T>, TResult>> projection) where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(projection);
        var (node, binding, root) = build(projection);
        var row = Expression.Parameter(binding.ClrType, "group");
        var body = new GroupReferences<TKey, T>(projection.Parameters[0], row).Visit(projection.Body);
        var projected = binding.Owner.Project(node, binding.Owner.Clr.Shape<TResult>(), Expression.Lambda(body, row), [binding]);
        return new(projected.Node, projected.Binding, root);
    }
}
