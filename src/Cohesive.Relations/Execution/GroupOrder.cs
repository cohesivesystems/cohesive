using Cohesive.Relations.IR;

namespace Cohesive.Relations.Execution;

/// <summary>
/// Immutable lexicographic order for snapshot keys. Specify all components needed to break ties.
/// String components use ordinal comparison. Null placement is independent of direction.
/// </summary>
public sealed class GroupOrder<TKey> : IComparer<TKey>
{
    readonly Comparison<TKey> compare;

    GroupOrder(Comparison<TKey> compare) => this.compare = compare;

    /// <summary>Start a group order with the most significant component.</summary>
    public static GroupOrder<TKey> By<TValue>(Func<TKey, TValue> select,
        QuerySortDirection direction = QuerySortDirection.Ascending,
        QueryNullPlacement nulls = QueryNullPlacement.Last)
    {
        ArgumentNullException.ThrowIfNull(select);
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (!Enum.IsDefined(nulls)) throw new ArgumentOutOfRangeException(nameof(nulls));
        return new((a, b) => CompareValues(select(a), select(b), direction, nulls));
    }

    /// <summary>Return a new order that compares this component only on ties.</summary>
    public GroupOrder<TKey> ThenBy<TValue>(Func<TKey, TValue> select,
        QuerySortDirection direction = QuerySortDirection.Ascending,
        QueryNullPlacement nulls = QueryNullPlacement.Last)
    {
        var next = By(select, direction, nulls);
        return new((a, b) =>
        {
            int result = compare(a, b);
            return result != 0 ? result : next.compare(a, b);
        });
    }

    /// <summary>Compare keys without passing a null composite key to a selector.</summary>
    public int Compare(TKey? x, TKey? y)
    {
        if (x is null) return y is null ? 0 : 1;
        return y is null ? -1 : compare(x, y);
    }

    internal static int CompareValues<TValue>(TValue left, TValue right,
        QuerySortDirection direction = QuerySortDirection.Ascending,
        QueryNullPlacement nulls = QueryNullPlacement.Last)
    {
        if (left is null || right is null)
        {
            if (left is null && right is null) return 0;
            return (left is null) == (nulls == QueryNullPlacement.First) ? -1 : 1;
        }
        if (direction == QuerySortDirection.Descending)
            (left, right) = (right, left);
        return left is string a && right is string b
            ? string.CompareOrdinal(a, b)
            : Comparer<TValue>.Default.Compare(left, right);
    }
}
