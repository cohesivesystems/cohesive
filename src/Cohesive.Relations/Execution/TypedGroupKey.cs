using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Execution;

// A single field keeps its native type. A balanced tree of value pairs supports
// arbitrary key widths without allocating per-row arrays or boxing components.
internal static class TypedGroupKey
{
    internal static Expression Create(ReadOnlySpan<Expression> fields)
    {
        if (fields.Length == 1) return fields[0];
        int split = fields.Length / 2;
        var left = Create(fields[..split]);
        var right = Create(fields[split..]);
        var pair = typeof(ValueTuple<,>).MakeGenericType(left.Type, right.Type);
        return Expression.New(pair.GetConstructors().Single(), left, right);
    }

    internal static IEnumerable<Expression> Columns(Expression key, int width)
    {
        if (width == 1) return [key];
        int split = width / 2;
        return Columns(Expression.Field(key, "Item1"), split)
            .Concat(Columns(Expression.Field(key, "Item2"), width - split));
    }

    internal static IComparer<TKey> Order<TKey>(ImmutableArray<QueryOrdering> orders)
    {
        var left = Expression.Parameter(typeof(TKey));
        var right = Expression.Parameter(typeof(TKey));
        var result = Expression.Variable(typeof(int));
        var done = Expression.Label(typeof(int));
        List<Expression> steps = [];
        foreach (var (a, b, order) in Columns(left, orders.Length).Zip(Columns(right, orders.Length), orders))
        {
            var compare = Expression.Call(typeof(GroupOrder<TKey>), nameof(GroupOrder<TKey>.CompareValues), [a.Type],
                a, b, Expression.Constant(order.Direction), Expression.Constant(order.NullPlacement));
            steps.Add(Expression.Assign(result, compare));
            steps.Add(Expression.IfThen(Expression.NotEqual(result, Expression.Constant(0)), Expression.Return(done, result)));
        }
        steps.Add(Expression.Label(done, Expression.Constant(0)));
        var body = Expression.Block([result], steps);
        return Comparer<TKey>.Create(Expression.Lambda<Comparison<TKey>>(body, left, right).Compile());
    }
}
