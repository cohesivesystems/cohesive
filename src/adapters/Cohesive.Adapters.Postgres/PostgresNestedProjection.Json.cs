using Cohesive.Adapters.Sql;
using Npgsql;
using System.Buffers;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Row = System.Collections.Immutable.ImmutableArray<object?>;

namespace Cohesive.Adapters.Postgres;

/// <summary>A complete Web-default UTF-8 JSON object and its distinct child count.</summary>
/// <param name="Bytes">Invocation-owned serialized object.</param>
/// <param name="ChildCount">Collection size after checking duplicate keys.</param>
public readonly record struct PostgresWebJson(ReadOnlyMemory<byte> Bytes, int ChildCount);

internal sealed partial class PostgresNestedProjection<TResult>
{
    static readonly ReadOnlyMemory<ProjectionRow>[] EmptyChildren = [ReadOnlyMemory<ProjectionRow>.Empty];
    PropertyInfo[]? jsonMembers;

    internal sealed record JsonPlan(Func<Accumulator<PostgresWebJson?>> Begin, Func<TResult, PostgresWebJson?> Fallback);

    internal int ParentIdentity => parentKey.Index;
    internal bool HasUnconditionalParent => parentFields.Any(f => f.Slot == parentKey)
        && parentFields.All(f => f.Slot.Dependencies.Length == 0);
    internal int[] ParentSlots()
    {
        if (!HasUnconditionalParent)
            throw new NotSupportedException("Factoring requires a visible parent identity and unconditional parent fields.");
        return parentFields.Select(f => f.Slot.Index).Distinct().Order().ToArray();
    }

    // Build a value tuple in slot order. The provider scratch row is overwritten,
    // and the JSON contract may use a different property order from the slots.
    internal JsonPlan? PrepareJson(bool factored = false, PostgresSingletonProjection? singleton = null)
    {
        if (jsonMembers is not { Length: > 0 and <= 7 } members
            || HasCallbacks(typeof(TResult)) || HasCallbacks(members[0].DeclaringType!)) return null;

        var types = members.Select(p => p.PropertyType).ToArray();
        var row = Expression.Parameter(typeof(Row));
        var values = Expression.Parameter(typeof(object[]));
        var args = childFields.Select((field, i) => Expression.Convert(
            Expression.Property(row, "Item", Expression.Constant(field.Slot.Index)), types[i])).ToArray();
        var tuple = Expression.Call(typeof(ValueTuple), nameof(ValueTuple.Create), types, args);
        var item = Expression.Parameter(tuple.Type);
        var writer = Expression.Parameter(typeof(Utf8JsonWriter));
        var restore = new List<Expression>();
        var write = new List<Expression>();
        var properties = JsonSerializerOptions.Web.GetTypeInfo(members[0].DeclaringType!).Properties;
        if (properties.Count != members.Length) return null;
        foreach (var property in properties)
        {
            var i = property.AttributeProvider is PropertyInfo member ? Array.IndexOf(members, member) : -1;
            if (i < 0)
                return null;
            var value = Expression.Field(item, $"Item{i + 1}");
            var slot = childFields[i].Slot;
            restore.Add(Assign(slot.Index, value));
            foreach (var dependency in slot.Dependencies)
                restore.Add(Assign(dependency, Expression.Constant(true)));
            var method = value.Type == typeof(string) ? nameof(Utf8JsonWriter.WriteString)
                : value.Type == typeof(bool) ? nameof(Utf8JsonWriter.WriteBoolean) : nameof(Utf8JsonWriter.WriteNumber);
            write.Add(Expression.Call(writer, method, null, Expression.Constant(JsonEncodedText.Encode(property.Name)), value));
        }
        var key = Expression.Field(item, $"Item{Array.FindIndex(childFields, f => f.Slot == childKey) + 1}");
        var create = Expression.Call(Expression.Constant(this), nameof(CreateJsonPlan), [tuple.Type],
            Expression.Lambda(tuple, row), Expression.Lambda(key, item),
            Expression.Lambda(Expression.Block(typeof(void), restore), item, values),
            Expression.Lambda(Expression.Block(write), writer, item), Expression.Constant(factored), Expression.Constant(singleton, typeof(PostgresSingletonProjection)));
        return Expression.Lambda<Func<JsonPlan>>(create).Compile()();

        Expression Assign(int index, Expression value) => Expression.Assign(
            Expression.ArrayAccess(values, Expression.Constant(index)), Expression.Convert(value, typeof(object)));
        static bool HasCallbacks(Type type) =>
            typeof(IJsonOnSerializing).IsAssignableFrom(type) || typeof(IJsonOnSerialized).IsAssignableFrom(type);
    }

    // Decode subsequent children into the same value tuple as the flat reader.
    // Absent or incomplete rows still use the ordinary slot and fallback checks.
    Func<Array[], int, List<T>, bool>? PrepareColumns<T>(Func<T, string> key)
    {
        var flags = childFields.SelectMany(f => f.Slot.Dependencies).Distinct().ToArray();
        var parents = ParentSlots();
        if (childFields.Any(f => parents.Contains(f.Slot.Index)) || flags.Intersect(parents).Any()) return null;
        var arrays = Expression.Parameter(typeof(Array[]));
        var index = Expression.Parameter(typeof(int));
        var types = typeof(T).GetGenericArguments();
        var args = childFields.Select((field, i) =>
        {
            var type = types[i];
            var element = type.IsValueType ? typeof(Nullable<>).MakeGenericType(type) : type;
            var column = Expression.ArrayIndex(arrays, Expression.Constant(field.Slot.Index));
            var value = Expression.ArrayIndex(Expression.Convert(column, element.MakeArrayType()), index);
            return Expression.Convert(value, type);
        }).ToArray();
        var load = Expression.Lambda<Func<Array[], int, T>>(
            Expression.Call(typeof(ValueTuple), nameof(ValueTuple.Create), types, args), arrays, index).Compile();
        return (columns, i, items) =>
        {
            foreach (var flag in flags)
                if (((bool?[])columns[flag])[i] is not true) return false;
            foreach (var field in childFields)
            {
                var valid = columns[field.Slot.Index] switch
                {
                    string?[] a => field.Accept(PostgresArrayCell.FromObject(a[i])),
                    int?[] a => a[i].HasValue,
                    long?[] a => a[i].HasValue,
                    bool?[] a => a[i].HasValue,
                    _ => false
                };
                if (!valid) return false;
            }
            var value = load(columns, i);
            if (string.IsNullOrWhiteSpace(key(value))) return false;
            items.Add(value);
            return true;
        };
    }

    delegate bool BufferedChild<T>(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, Row first, List<T> items);

    // Only specialize fully covered rows with text parent columns. Check eligibility
    // before charging the budget, so misses can use the complete buffered decoder.
    BufferedChild<T>? PrepareBuffered<T>(Func<T, string> key, PostgresSingletonProjection? singleton)
    {
        var fields = parentFields.Concat(childFields).Select(f => f.Slot.Index).Order().ToArray();
        var flags = childFields.SelectMany(f => f.Slot.Dependencies).Distinct().Order().ToArray();
        if (!fields.Concat(flags).SequenceEqual(Enumerable.Range(0, fields.Length + flags.Length))
            || !HasUnconditionalParent) return null;
        var reader = Expression.Parameter(typeof(NpgsqlDataReader));
        var item = Expression.Parameter(typeof(T));
        var budget = Expression.Parameter(typeof(PostgresNpgsqlResultBudget));
        var charges = new List<Expression>();
        var types = typeof(T).GetGenericArguments();
        // Read in physical order even when the tuple follows a different member order.
        // A NULL returns the default tuple, whose null string key always declines
        // admission. No budget or accumulator state has changed at that point.
        var reads = new List<Expression>();
        var done = Expression.Label(typeof(T));
        var fixedBytes = flags.Length;
        foreach (var i in Enumerable.Range(0, types.Length).OrderBy(i => childFields[i].Slot.Index))
        {
            var ordinal = Expression.Constant(childFields[i].Slot.Index);
            var value = Expression.Field(item, $"Item{i + 1}");
            var type = types[i];
            var method = type == typeof(string) ? nameof(NpgsqlDataReader.GetString)
                : type == typeof(int) ? nameof(NpgsqlDataReader.GetInt32)
                : type == typeof(long) ? nameof(NpgsqlDataReader.GetInt64) : nameof(NpgsqlDataReader.GetBoolean);
            reads.Add(Expression.IfThen(Expression.Call(reader, nameof(NpgsqlDataReader.IsDBNull), null, ordinal),
                Expression.Return(done, Expression.Default(typeof(T)))));
            reads.Add(Expression.Assign(value, Expression.Call(reader, method, null, ordinal)));
            if (type == typeof(string))
                charges.Add(Expression.Call(typeof(PostgresNestedProjection<TResult>), nameof(ChargeText), null, budget, value));
            else fixedBytes += type == typeof(long) ? 8 : type == typeof(int) ? 4 : 1;
        }
        reads.Add(Expression.Label(done, item));
        var load = Expression.Lambda<Func<NpgsqlDataReader, T>>(
            Expression.Block([item], reads), reader).Compile();
        var charge = Expression.Lambda<Action<PostgresNpgsqlResultBudget, T>>(
            Expression.Block(charges), budget, item).Compile();

        // Full child admission below checks every projected child for NULL,
        // including each presence witness. A miss re-enters scratch decoding.
        if (singleton is { PresenceSources.Length: > 0 }) flags = [];
        Field[] repeatedParents = singleton is not null ? [] : parentFields;
        return (source, bytes, first, items) =>
        {
            if (source.FieldCount != fields.Length + flags.Length) return false;
            foreach (var flag in flags)
                if (source.IsDBNull(flag) || !source.GetBoolean(flag)) return false;
            foreach (var field in repeatedParents)
            {
                var i = field.Slot.Index;
                if (first[i] is not string text || source.IsDBNull(i) || source.GetString(i) != text) return false;
            }
            var value = load(source);
            if (string.IsNullOrWhiteSpace(key(value))) return false;
            foreach (var field in repeatedParents) ChargeText(bytes, (string)first[field.Slot.Index]!);
            bytes.Consume(fixedBytes);
            charge(bytes, value);
            items.Add(value);
            return true;
        };
    }

    static void ChargeText(PostgresNpgsqlResultBudget budget, string value) =>
        budget.Consume(SqlUtf8.GetByteCount(value, nameof(value)));

    // One exclusive scratch writer per prepared plan. An overlapping or large
    // response writes directly to its own array, without waiting or copying.
    sealed class JsonScratch
    {
        internal const int Capacity = 4096;
        internal readonly ArrayBufferWriter<byte> Buffer = new(Capacity);
        internal readonly Utf8JsonWriter Writer;

        internal JsonScratch() => Writer = new(Buffer);
    }

    JsonPlan CreateJsonPlan<T>(Func<Row, T> child, Func<T, string> key, Action<T, object?[]> restore,
        Action<Utf8JsonWriter, T> write, bool factored, PostgresSingletonProjection? singleton)
    {
        var properties = JsonSerializerOptions.Web.GetTypeInfo(typeof(TResult)).Properties;
        var collection = properties.Single(p => p.PropertyType.IsGenericType &&
            (p.PropertyType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ||
             p.PropertyType.GetGenericTypeDefinition() == typeof(List<>)));
        var buffered = factored ? null : PrepareBuffered(key, singleton);
        var append = factored ? PrepareColumns(key) : null;
        List<T>? spare = null;
        JsonScratch? scratch = new();
        Func<Row, List<T>, PostgresWebJson?> ordinary = (row, items) => Finish(row, items, default);
        OrderedWriter<T, PostgresWebJson?> ordered = Finish;
        return new(() => new Items<T, PostgresWebJson?>(this, child, key, ordinary, restore,
            Interlocked.Exchange(ref spare, null), buffered, append, ordered), Fallback);

        PostgresWebJson? Finish(Row row, List<T> items, ReadOnlySpan<ulong> order)
        {
            var capacity = 256 + Math.Min(items.Count, 4096) * 96;
            var slot = capacity <= JsonScratch.Capacity ? Interlocked.Exchange(ref scratch, null) : null;
            ReadOnlyMemory<byte> body;
            if (slot is null)
            {
                var bytes = new ArrayBufferWriter<byte>(capacity);
                using var writer = new Utf8JsonWriter(bytes);
                Write(writer, row, items, order);
                body = bytes.WrittenMemory;
            }
            else
            {
                var reusable = false;
                try
                {
                    Write(slot.Writer, row, items, order);
                    // Escaping a long string can grow the backing array. In that
                    // case transfer ownership instead of copying a large response.
                    reusable = slot.Buffer.Capacity == JsonScratch.Capacity;
                    body = reusable ? slot.Buffer.WrittenSpan.ToArray() : slot.Buffer.WrittenMemory;
                }
                finally
                {
                    if (reusable)
                    {
                        slot.Writer.Reset();
                        slot.Buffer.Clear();
                    }
                    else
                    {
                        slot.Writer.Dispose();
                        slot = new JsonScratch();
                    }
                    Interlocked.Exchange(ref scratch, slot);
                }
            }
            var count = items.Count;
            if (items.Capacity <= 4096)
            {
                items.Clear();
                Interlocked.CompareExchange(ref spare, items, null);
            }
            return new(body, count);
        }

        void Write(Utf8JsonWriter writer, Row row, List<T> items, ReadOnlySpan<ulong> order)
        {
            var parent = construct(row, EmptyChildren);
            writer.WriteStartObject();
            foreach (var property in properties)
            {
                writer.WritePropertyName(property.Name);
                if (property != collection)
                {
                    JsonSerializer.Serialize(writer, property.Get!(parent!), property.PropertyType, JsonSerializerOptions.Web);
                    continue;
                }
                writer.WriteStartArray();
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[order.IsEmpty ? i : (int)(order[i] & PositionMask)];
                    writer.WriteStartObject();
                    write(writer, item);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
            writer.Flush();
        }

        PostgresWebJson? Fallback(TResult value)
        {
            if (value is null) return null;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
            using var document = JsonDocument.Parse(bytes);
            return new(bytes, document.RootElement.GetProperty(collection.Name).GetArrayLength());
        }
    }
}
