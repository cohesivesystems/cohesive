using System.Buffers;
using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using Row = System.Collections.Immutable.ImmutableArray<object?>;

namespace Cohesive.Adapters.Postgres;

internal sealed partial class PostgresNestedProjection<TResult>
{
    Func<Accumulator<TResult>>? begin;
    internal bool CanStream => begin is not null;
    internal Accumulator<TResult> Begin() => begin!();

    // Only scalar children exposing the exact key and all mapped inputs are reversible.
    // A closed enum can have aliases, so it is supported on the retained parent only.
    void PrepareStream(ParameterExpression row, Expression body, Expression collection,
        Delegate factory, List<PropertyInfo> members)
    {
        var keyIndex = Array.FindIndex(childFields, field => field.Slot == childKey);
        if (keyIndex < 0 || members[keyIndex].PropertyType != typeof(string)) return;
        var itemType = collection.Type.GetGenericArguments()[0];
        jsonMembers = [.. members];
        var list = Expression.Parameter(typeof(List<>).MakeGenericType(itemType));
        var parent = new SupplyCollection(collection, Expression.Convert(list, collection.Type)).Visit(body)!;
        var item = Expression.Parameter(itemType);
        var key = Expression.Property(item, members[keyIndex]);
        var values = Expression.Parameter(typeof(object[]));
        var restore = new List<Expression>();
        for (var i = 0; i < members.Count; i++)
        {
            var slot = childFields[i].Slot;
            restore.Add(Assign(slot.Index, Expression.Property(item, members[i])));
            foreach (var dependency in slot.Dependencies)
                restore.Add(Assign(dependency, Expression.Constant(true)));
        }
        var create = Expression.Call(Expression.Constant(this), nameof(CreateAccumulator), [itemType],
            Expression.Constant(factory), Expression.Lambda(key, item), Expression.Lambda(parent, row, list),
            Expression.Lambda(Expression.Block(typeof(void), restore), item, values));
        begin = Expression.Lambda<Func<Accumulator<TResult>>>(create).Compile();

        Expression Assign(int index, Expression value) => Expression.Assign(
            Expression.ArrayAccess(values, Expression.Constant(index)), Expression.Convert(value, typeof(object)));
    }

    sealed class SupplyCollection(Expression source, Expression target) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node) => ReferenceEquals(node, source) ? target : base.Visit(node);
    }

    Accumulator<TResult> CreateAccumulator<T>(Func<Row, T> child, Func<T, string> key,
        Func<Row, List<T>, TResult> parent, Action<T, object?[]> restore) =>
        new Items<T, TResult>(this, child, key, parent, restore);

    internal abstract class Accumulator<TOutput>
    {
        internal abstract void Add(object?[] values);
        internal abstract bool TryChild(Array[] columns, int index);
        internal abstract bool TryBuffered(Npgsql.NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget);
        internal abstract bool TryFinish(CancellationToken token, out TOutput result);
        internal abstract ImmutableArray<Row> FallbackRows { get; }
    }

    delegate TOutput OrderedWriter<T, TOutput>(Row row, List<T> items, ReadOnlySpan<ulong> order);

    // A projected prefix is monotone under UTF-16 ordinal comparison. Sorting
    // distinct prefixes proves both the order and uniqueness of the full keys.
    // A collision (including padding or truncation) requires ordinary comparison.
    static bool TryOrder<T>(List<T> items, Func<T, string> key, Span<ulong> order)
    {
        var first = key(items[0]).AsSpan();
        var common = first.Length;
        for (var i = 1; i < items.Count && common != 0; i++)
            common = first[..common].CommonPrefixLength(key(items[i]).AsSpan());

        for (var i = 0; i < items.Count; i++)
        {
            var suffix = key(items[i]).AsSpan(common);
            ulong packed = (uint)i;
            for (var j = 0; j < Math.Min(6, suffix.Length); j++)
            {
                if (suffix[j] > byte.MaxValue) return false;
                packed |= (ulong)suffix[j] << (56 - 8 * j);
            }
            order[i] = packed;
        }
        order.Sort();
        for (var i = 1; i < order.Length; i++)
            if ((order[i - 1] >> 16) == (order[i] >> 16)) return false;
        return true;
    }

    sealed class Items<T, TOutput>(PostgresNestedProjection<TResult> plan, Func<Row, T> child,
        Func<T, string> key, Func<Row, List<T>, TOutput> parent, Action<T, object?[]> restore,
        List<T>? buffer = null, BufferedChild<T>? decode = null,
        Func<Array[], int, List<T>, bool>? append = null,
        OrderedWriter<T, TOutput>? ordered = null) : Accumulator<TOutput>
    {
        readonly List<T> items = buffer ?? [];
        Row first;
        ImmutableArray<Row>.Builder? rejected;
        internal override ImmutableArray<Row> FallbackRows => rejected!.ToImmutable();

        internal override bool TryChild(Array[] columns, int index) =>
            append is not null && !first.IsDefault && rejected is null && append(columns, index, items);

        internal override bool TryBuffered(Npgsql.NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget) =>
            decode is not null && !first.IsDefault && rejected is null && decode(reader, budget, first, items);

        internal override void Add(object?[] values)
        {
            // This view borrows a single overwritten provider scratch array. Only
            // the first row and the output objects survive a successful Add.
            var row = ImmutableCollectionsMarshal.AsImmutableArray(values);
            if (rejected is not null)
            {
                rejected.Add([.. values]);
                return;
            }
            if (first.IsDefault)
            {
                if (plan.parentKey.Read(row) is not string id || string.IsNullOrWhiteSpace(id)
                    || !Valid(plan.parentFields, row))
                {
                    Reject(values);
                    return;
                }
                first = [.. values];
            }
            else if (!Equals(plan.parentKey.Read(first), plan.parentKey.Read(row))
                || !Matches(plan.parentFields, first, row))
            {
                Reject(values);
                return;
            }
            if (plan.childKey.Read(row) is not { } identity) return;
            if (identity is not string text || string.IsNullOrWhiteSpace(text) || !Valid(plan.childFields, row))
            {
                Reject(values);
                return;
            }
            items.Add(child(row));
        }

        // On a late admission failure restore the mapped prefix on demand. Absent
        // children contribute only the already retained parent. Never replay SQL.
        void Reject(object?[] values)
        {
            rejected = ImmutableArray.CreateBuilder<Row>();
            if (items.Count == 0 && !first.IsDefault) rejected.Add(first);
            foreach (var item in items) rejected.Add(Restore(item));
            rejected.Add([.. values]);
        }

        Row Restore(T item)
        {
            var copy = first.ToArray();
            restore(item, copy);
            return ImmutableCollectionsMarshal.AsImmutableArray(copy);
        }

        internal override bool TryFinish(CancellationToken token, out TOutput result)
        {
            token.ThrowIfCancellationRequested();
            result = default!;
            if (rejected is not null) return false;
            if (first.IsDefault) return true;
            if (ordered is not null && items.Count is >= 32 and <= 65536)
            {
                var rented = ArrayPool<ulong>.Shared.Rent(items.Count);
                var order = rented.AsSpan(0, items.Count);
                try
                {
                    if (TryOrder(items, key, order))
                    {
                        token.ThrowIfCancellationRequested();
                        result = ordered(first, items, order);
                        return true;
                    }
                }
                finally
                {
                    order.Clear();
                    ArrayPool<ulong>.Shared.Return(rented);
                }
            }
            items.Sort((a, b) => string.CompareOrdinal(key(a), key(b)));
            var written = 0;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (written != 0 && key(items[written - 1]) == key(item))
                {
                    if (!Matches(plan.childFields, Restore(items[written - 1]), Restore(item)))
                        throw new InvalidOperationException("Nested result contains conflicting fields for a repeated child identity.");
                    continue;
                }
                if (i != written) items[written] = item;
                written++;
            }
            items.RemoveRange(written, items.Count - written);
            token.ThrowIfCancellationRequested();
            result = parent(first, items);
            return true;
        }
    }

    static bool Valid(Field[] fields, Row row)
    {
        foreach (var field in fields)
            if (!field.Accept(field.Slot.Read(row))) return false;
        return true;
    }
}
