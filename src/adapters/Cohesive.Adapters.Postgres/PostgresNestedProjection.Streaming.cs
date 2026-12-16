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
        begin = Expression.Lambda<Func<Func<Accumulator<TResult>>>>(create).Compile()();

        Expression Assign(int index, Expression value) => Expression.Assign(
            Expression.ArrayAccess(values, Expression.Constant(index)), Expression.Convert(value, typeof(object)));
    }

    sealed class SupplyCollection(Expression source, Expression target) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node) => ReferenceEquals(node, source) ? target : base.Visit(node);
    }

    Func<Accumulator<TResult>> CreateAccumulator<T>(Func<ProjectionRow, T> child, Func<T, string> key,
        Func<ProjectionRow, List<T>, TResult> parent, Action<T, object?[]> restore)
    {
        // Adapt object-backed streaming rows once per plan, never per read.
        Func<Row, T> readChild = row => child(row);
        Func<Row, List<T>, TResult> readParent = (row, items) => parent(row, items);
        return () => new Items<T, TResult>(this, readChild, key, readParent, restore);
    }

    internal abstract class Accumulator<TOutput>
    {
        internal PostgresProjectionRejection Rejection { get; private protected set; }
        internal abstract void Add(object?[] values);
        internal abstract bool TryChild(Array[] columns, int index);
        internal abstract bool TryBuffered(Npgsql.NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget);
        internal abstract bool TryFinish(CancellationToken token, out TOutput result);
        internal abstract ImmutableArray<Row> FallbackRows { get; }
    }

    delegate TOutput OrderedWriter<T, TOutput>(Row row, List<T> items, ReadOnlySpan<ulong> order);

    // The low position bits must not overlap the packed high prefix bytes.
    const int PositionBits = 16;
    const int PositionCapacity = 1 << PositionBits;
    const ulong PositionMask = PositionCapacity - 1;
    const int PrefixBytes = sizeof(ulong) - PositionBits / 8;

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
            for (var j = 0; j < Math.Min(PrefixBytes, suffix.Length); j++)
            {
                if (suffix[j] > byte.MaxValue) return false;
                packed |= (ulong)suffix[j] << (PositionBits + 8 * (PrefixBytes - j - 1));
            }
            order[i] = packed;
        }
        order.Sort();
        for (var i = 1; i < order.Length; i++)
            if ((order[i - 1] >> PositionBits) == (order[i] >> PositionBits)) return false;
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
            if (plan.RejectReason(first, row, out var hasChild) is { } reason)
            {
                Reject(reason).Add([.. values]);
                return;
            }
            if (first.IsDefault) first = [.. values];
            if (hasChild) items.Add(child(row));
        }

        // Restore admitted rows on demand. No second provider read is needed.
        ImmutableArray<Row>.Builder Reject(PostgresProjectionRejection reason)
        {
            Rejection = reason;
            rejected = ImmutableArray.CreateBuilder<Row>();
            if (items.Count == 0 && !first.IsDefault) rejected.Add(first);
            foreach (var item in items) rejected.Add(Restore(item));
            return rejected;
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
            if (ordered is not null && items.Count is >= 32 and <= PositionCapacity)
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
                    PostgresProjectionEvents.Log.CompactOrderUnavailable();
                }
                finally
                {
                    order.Clear();
                    ArrayPool<ulong>.Shared.Return(rented);
                }
            }
            items.Sort((a, b) => string.CompareOrdinal(key(a), key(b)));
            // Keep every occurrence intact until we know no conflict needs canonical assembly.
            var firstDuplicate = items.Count;
            for (var i = 1; i < items.Count; i++)
            {
                if (key(items[i - 1]) != key(items[i])) continue;
                if (!Matches(plan.childFields, Restore(items[i - 1]), Restore(items[i])))
                {
                    Reject(PostgresProjectionRejection.ConflictingChild);
                    return false;
                }
                firstDuplicate = Math.Min(firstDuplicate, i);
            }
            if (firstDuplicate < items.Count)
            {
                var written = firstDuplicate;
                for (var i = firstDuplicate + 1; i < items.Count; i++)
                    if (key(items[written - 1]) != key(items[i])) items[written++] = items[i];
                items.RemoveRange(written, items.Count - written);
            }
            token.ThrowIfCancellationRequested();
            result = parent(first, items);
            return true;
        }
    }

    static bool Valid(Field[] fields, ProjectionRow row)
    {
        foreach (var field in fields)
            // A missing join binding is distinct from an explicit SQL NULL.
            if (!field.Slot.Present(row) || !field.Accept(row[field.Slot.Index])) return false;
        return true;
    }
}
