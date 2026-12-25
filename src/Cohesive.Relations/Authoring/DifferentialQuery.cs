using System.Linq.Expressions;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

/// <summary>Map typed property selectors to bound paths in a portable differential plan.</summary>
public sealed partial class DifferentialQuery<T, TItem> where T : class where TItem : class
{
    readonly RelationQueryExpressionAuthoring query = RelationQuery.Expression();
    RelationClock? clock;
    internal readonly RelationQueryExpressionBoundNode<SourceQueryNode, T> Root;
    internal readonly RelationQueryExpressionValueBinding<TItem> Child;

    /// <summary>Create a fresh source and a separate binding for the expanded rows.</summary>
    public DifferentialQuery()
    {
        Root = query.Source<T>();
        Child = query.Source<TItem>().Binding;
    }

    /// <summary>Select a source field, including a nested property.</summary>
    public FieldExpr Row<V>(Expression<Func<T, V>> field) =>
        new(FieldPath.Capture(field, Root.Binding.MemberPathResolver!), Root.Binding.Id);

    /// <summary>Select an expanded row field.</summary>
    public FieldExpr Item<V>(Expression<Func<TItem, V>> field) =>
        new(FieldPath.Capture(field, Child.MemberPathResolver!), Child.Id);

    /// <summary>Bind an expanded key and source rank for a portable winner and loss-count output.</summary>
    public DifferentialRanking RankByKey<TKey>(string name, string report, Expression<Func<TItem, TKey>> key,
        Expression<Func<T, long>> rank, QuerySortDirection direction = QuerySortDirection.Ascending,
        QuerySortDirection tieBreak = QuerySortDirection.Ascending) where TKey : notnull =>
        new(name, report, Item(key), Row(rank), direction, tieBreak);

    /// <summary>Declare a collection cardinality predicate without treating Count as a stored property.</summary>
    public Expr AtLeast<V>(Expression<Func<T, IReadOnlyList<V>>> collection, int minimum) =>
        Expr.Ge(new AggregateExpr(AggregateOperator.Count, Row(collection), new ScalarTypeRef(ScalarTypeKind.Int64)),
            Expr.Const(minimum));

    /// <summary>Rank active candidates independently per group before applying its expansion filters.</summary>
    public DifferentialPlan DefineLatest<TOwner, TId>(Expression<Func<T, TOwner>> owner,
        Expression<Func<T, TId>> candidate, Expression<Func<T, IReadOnlyList<TItem>>> items,
        DifferentialGroup[] groups, Func<RelationClock, Expression<Func<T, bool>>> membership,
        QuerySortDirection tieBreak = QuerySortDirection.Ascending)
        where TOwner : notnull where TId : notnull
    {
        ArgumentNullException.ThrowIfNull(membership);
        return Define(owner, items, groups, membership) with
        {
            Version = 2,
            LatestBy = new QueryOrdering(Row(candidate), tieBreak)
        };
    }

    /// <summary>Close an owner-keyed plan with optional logical time and independently filtered outputs.</summary>
    public DifferentialPlan Define<TOwner>(Expression<Func<T, TOwner>> owner,
        Expression<Func<T, IReadOnlyList<TItem>>> items, DifferentialGroup[] groups,
        Func<RelationClock, Expression<Func<T, bool>>>? membership = null) where TOwner : notnull
    {
        return Build(Row(owner), Row(items), groups, membership);
    }

    DifferentialPlan Build(FieldExpr owner, FieldExpr items, DifferentialGroup[] groups,
        Func<RelationClock, Expression<Func<T, bool>>>? membership)
    {
        var source = new SourceQueryNode(Root.Node.Id, Root.Binding.Id, Root.Binding.Shape!.Value);
        DifferentialClock? time = null;
        if (membership != null)
        {
            clock ??= query.Clock();
            var active = Root.Where(membership(clock));
            var filter = active.Node.Owner!.WindowFilter(active.Node, Root.Binding.Id);
            time = new(new ParameterExpr(clock.Parameter.Id.Value), filter);
        }
        var expand = new ExpandCollectionQueryNode(new("items"), time?.Filter.Id ?? source.Id,
            items, Child.Id, Child.Type, Child.Shape);
        return new(1, source, owner, time, expand, [.. groups]);
    }
}
