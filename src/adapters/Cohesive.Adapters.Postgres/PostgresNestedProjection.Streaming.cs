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
        internal PostgresProjectionRejection Rejection { get; private protected set; }
        internal abstract void Add(object?[] values);
        internal abstract bool TryChild(Array[] columns, int index);
        internal abstract bool TryBuffered(Npgsql.NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget);
        internal abstract bool TryFinish(CancellationToken token, out TOutput result);
        internal abstract ImmutableArray<Row> FallbackRows { get; }
    }

    sealed class Items<T, TOutput>(PostgresNestedProjection<TResult> plan, Func<Row, T> child,
        Func<T, string> key, Func<Row, List<T>, TOutput> parent, Action<T, object?[]> restore,
        List<T>? buffer = null, BufferedChild<T>? decode = null,
        Func<Array[], int, List<T>, bool>? append = null) : Accumulator<TOutput>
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

    static bool Valid(Field[] fields, Row row)
    {
        foreach (var field in fields)
            // A missing join binding is distinct from an explicit SQL NULL.
            if (!field.Slot.Present(row) || !field.Accept(row[field.Slot.Index])) return false;
        return true;
    }
}
