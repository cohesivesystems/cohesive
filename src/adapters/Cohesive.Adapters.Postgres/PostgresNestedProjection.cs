using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Model;
using Cohesive.Model.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Row = System.Collections.Immutable.ImmutableArray<object?>;

namespace Cohesive.Adapters.Postgres;

// Bound once against the canonical single-parent assembly and the native projection.
// The provider enforces scalar decoding and budgets. The default path defers
// constructor calls until admission. Early construction requires explicit opt-in.
internal sealed partial class PostgresNestedProjection<TResult>
{
    readonly record struct Slot(int Index, int[] Dependencies)
    {
        internal bool Present(Row row)
        {
            foreach (var flag in Dependencies)
                if (row[flag] is not true) return false;
            return true;
        }

        internal object? Read(Row row) => Present(row) ? row[Index] : null;
    }

    readonly record struct Field(Slot Slot, Func<object?, bool> Accept);

    sealed class CollectionPlan(Slot key, Field[] fields)
    {
        internal Slot Key => key;
        internal Field[] Fields => fields;
        internal readonly Comparison<Row> Compare = (a, b) =>
            string.CompareOrdinal((string)a[key.Index]!, (string)b[key.Index]!);
    }

    readonly Slot parentKey;
    readonly Field[] parentFields;
    readonly CollectionPlan[] collections;
    readonly Func<Row, ReadOnlyMemory<Row>[], TResult> construct;

    // Streaming and JSON writers are only prepared for a single reversible collection.
    Slot childKey => collections[0].Key;
    Field[] childFields => collections[0].Fields;

    PostgresNestedProjection(Slot parentKey, Field[] parentFields, CollectionPlan[] collections,
        Func<Row, ReadOnlyMemory<Row>[], TResult> construct)
    {
        this.parentKey = parentKey;
        this.parentFields = parentFields;
        this.collections = collections;
        this.construct = construct;
    }

    internal static PostgresNestedProjection<TResult>? Prepare(NestedQueryResultAssembly assembly, ShapeGraph graph,
        string[] names, int[][] dependencies, bool stream = false, JsonSerializerOptions? serializerOptions = null)
    {
        serializerOptions ??= JsonSerializerOptions.Default;
        if (!RuntimeFeature.IsDynamicCodeSupported || serializerOptions.RespectNullableAnnotations
            || serializerOptions.RespectRequiredConstructorParameters
            || assembly.Collections.IsDefaultOrEmpty || names.Length != dependencies.Length
            || assembly.Collections.Any(c => c.OrderBy is not null)
            || !graph.TryGetShape(assembly.Shape, out var shape) || !shape.Constraints.IsEmpty
            || shape.Fields.Any(f => !f.Constraints.IsEmpty))
            return null;

        var targets = assembly.Collections.ToDictionary(c => Name(c.Target), StringComparer.Ordinal);
        if (shape.Fields.Any(f => !targets.ContainsKey(f.Name.Value) && f.Cardinality != FieldCardinality.Single))
            return null;
        var slots = new Dictionary<string, Slot>(StringComparer.Ordinal);
        for (var i = 0; i < names.Length; i++)
            if (!slots.TryAdd(names[i], new(i, dependencies[i]))) return null;
        if (!slots.TryGetValue(Name(assembly.Identity), out var parentKey)) return null;

        var row = Expression.Parameter(typeof(Row));
        var children = Expression.Parameter(typeof(ReadOnlyMemory<Row>[]));
        var parentFields = new List<Field>();
        var plans = new List<CollectionPlan>();
        var members = new List<PropertyInfo>();
        Expression? collectionValue = null;
        Delegate? itemFactory = null;
        var body = Bind(typeof(TResult), assembly.Fields, parentFields, null);
        if (body is null || plans.Count != targets.Count) return null;
        var plan = new PostgresNestedProjection<TResult>(parentKey, [.. parentFields], [.. plans],
            Expression.Lambda<Func<Row, ReadOnlyMemory<Row>[], TResult>>(body, row, children).Compile());
        if (stream && plans.Count == 1 && collectionValue is not null && itemFactory is not null
            && members.Count == plans[0].Fields.Length)
            plan.PrepareStream(row, body, collectionValue, itemFactory, members);
        return plan;

        Expression? Bind(Type type, ImmutableArray<QueryResultFieldMapping> fields, List<Field> checks,
            TypeDefinition.Structural? child)
        {
            var parent = child is null;
            if (DtoConstructor.Properties(type) is not { } properties
                || properties.Length != fields.Length + (parent ? targets.Count : 0)) return null;
            var bindings = new Dictionary<PropertyInfo, Expression>();
            var remaining = fields.ToDictionary(f => Name(f.Target), StringComparer.Ordinal);
            foreach (var property in properties.OrderBy(DefaultClrTypeRefMapper.GetSerializedMemberName, StringComparer.Ordinal))
            {
                var name = DefaultClrTypeRefMapper.GetSerializedMemberName(property);
                var target = property.PropertyType;
                if (parent && targets.TryGetValue(name, out var collection))
                {
                    if (!slots.TryGetValue(Name(collection.Identity), out var key)
                        || shape.GetField(name) is not { Cardinality: FieldCardinality.Many, Type: NamedTypeRef childType }
                        || !graph.TryGetType(childType.TypeId, out var definition)
                        || definition is not TypeDefinition.Structural element || !element.Constraints.IsEmpty
                        || element.Fields.Any(f => f.Cardinality != FieldCardinality.Single || !f.Constraints.IsEmpty)
                        || !target.IsGenericType || !(target.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
                        || target.GetGenericTypeDefinition() == typeof(List<>))) return null;
                    var item = target.GetGenericArguments()[0];
                    var itemFields = new List<Field>();
                    var value = Bind(item, collection.Fields, itemFields, element);
                    if (value is null) return null;
                    var factory = Expression.Lambda(typeof(Func<,>).MakeGenericType(typeof(Row), item), value, row).Compile();
                    var admitted = Expression.ArrayIndex(children, Expression.Constant(plans.Count));
                    plans.Add(new(key, [.. itemFields]));
                    var list = Expression.Call(typeof(PostgresNestedProjection<TResult>), nameof(Materialize),
                        [item], admitted, Expression.Constant(factory));
                    itemFactory = factory;
                    collectionValue = Expression.Convert(list, target);
                    bindings.Add(property, collectionValue);
                    continue;
                }
                if (!remaining.Remove(name, out var mapping) || !slots.TryGetValue(Name(mapping.Source), out var slot))
                    return null;
                var semantic = child is null ? shape.GetField(name).Type : child.GetField(name).Type;
                var raw = Expression.Property(row, "Item", Expression.Constant(slot.Index));
                var nullability = child is null ? shape.GetField(name).Nullability : child.GetField(name).Nullability;
                if (PostgresDtoScalar.Bind(semantic, target, nullability) is { } accept)
                {
                    if (!parent) members.Add(property);
                    checks.Add(new(slot, accept));
                    bindings.Add(property, Expression.Convert(raw, target));
                }
                else if (EnumValues(semantic, graph, target) is { } values)
                {
                    checks.Add(new(slot, v => v is string text && values.ContainsKey(text)));
                    bindings.Add(property, Expression.Convert(Expression.Property(Expression.Constant(values),
                        "Item", Expression.Convert(raw, typeof(string))), target));
                }
                else return null;
            }
            return remaining.Count == 0 ? DtoConstructor.Bind(type, bindings) : null;
        }
    }

    static string Name(FieldPath path) => path.Segments[0].Segment!;

    // Restrict this to the built-in converter and exact, declared wire values.
    // Aliases and nonstandard converters stay with canonical JSON materialization.
    static Dictionary<string, object>? EnumValues(TypeRef type, ShapeGraph graph, Type target)
    {
        if (!target.IsEnum || !target.CustomAttributes.Any(a => a.AttributeType == typeof(JsonConverterAttribute)
            && a.ConstructorArguments is [var arg] && arg.Value is Type converter
            && converter == typeof(JsonStringEnumConverter<>).MakeGenericType(target))) return null;
        IEnumerable<string>? literals = type switch
        {
            EnumTypeRef inline => inline.Members,
            NamedTypeRef named when graph.TryGetType(named.TypeId, out var declared)
                && declared is TypeDefinition.Enum { Underlying: PrimitiveType.String } e => e.Values.Select(v => v.SerializedValue),
            _ => null
        };
        if (literals is null) return null;
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var literal in literals)
        {
            try { values[literal] = JsonSerializer.Deserialize(JsonSerializer.Serialize(literal), target)!; }
            catch (JsonException) { return null; }
        }
        return values;
    }

    static List<T> Materialize<T>(ReadOnlyMemory<Row> rows, Func<Row, T> construct)
    {
        var result = new List<T>(rows.Length);
        foreach (var row in rows.Span) result.Add(construct(row));
        return result;
    }

    // Both projection modes apply the same admission policy before construction.
    PostgresProjectionRejection? RejectReason(Row first, Row row, out bool hasChild)
    {
        hasChild = false;
        return RejectParent(first, row) ?? RejectChild(collections[0], row, out hasChild);
    }

    PostgresProjectionRejection? RejectParent(Row first, Row row)
    {
        if (first.IsDefault)
        {
            if (parentKey.Read(row) is not string id || string.IsNullOrWhiteSpace(id))
                return PostgresProjectionRejection.InvalidParentIdentity;
            if (!Valid(parentFields, row)) return PostgresProjectionRejection.InvalidParentField;
        }
        else if (!Equals(parentKey.Read(first), parentKey.Read(row)) || !Matches(parentFields, first, row))
            return PostgresProjectionRejection.ConflictingParent;
        return null;
    }

    static PostgresProjectionRejection? RejectChild(CollectionPlan plan, Row row, out bool hasChild)
    {
        hasChild = false;
        if (plan.Key.Read(row) is not { } identity) return null;
        if (identity is not string text || string.IsNullOrWhiteSpace(text))
            return PostgresProjectionRejection.InvalidChildIdentity;
        if (!Valid(plan.Fields, row)) return PostgresProjectionRejection.InvalidChildField;
        hasChild = true;
        return null;
    }

    // Each invocation exclusively owns the provider rows until all constructors
    // finish. Concurrent or reentrant reads cannot see a partially decoded row.
    Buffer? spare;
    internal Buffer BeginBuffer() => Interlocked.Exchange(ref spare, null) ?? new(this);

    internal sealed class Buffer(PostgresNestedProjection<TResult> owner) : IDisposable
    {
        // Shared by sequential integer reads within this invocation only.
        internal byte[] IntegerBytes { get; } = new byte[sizeof(long)];
        readonly List<Row> rows = [];
        readonly ReadOnlyMemory<Row>[] children = new ReadOnlyMemory<Row>[owner.collections.Length];
        Row[] ordered = [];
        int count;

        internal object?[] NextRow(int width)
        {
            // As in streaming projection, a Row is a borrowed view over private
            // scratch. Include the current row in cleanup even on partial decode.
            if (count == rows.Count)
                rows.Add(ImmutableCollectionsMarshal.AsImmutableArray(new object?[width]));
            var values = ImmutableCollectionsMarshal.AsArray(rows[count++])!;
            if (values.Length != width)
                throw new InvalidOperationException("The native row width changed during projection.");
            return values;
        }

        internal bool TryProject(CancellationToken token, out TResult result, out PostgresProjectionRejection reason)
        {
            if (ordered.Length < count) ordered = new Row[count];
            return owner.TryProject(CollectionsMarshal.AsSpan(rows)[..count], ordered, children, token, out result, out reason);
        }

        // Transfer the original rows in provider order. Once detached, neither
        // disposal nor a subsequent call may clear or overwrite their values.
        internal PostgresNpgsqlCommandResult Detach()
        {
            var owned = ImmutableArray.Create<Row>(CollectionsMarshal.AsSpan(rows)[..count]);
            rows.Clear();
            count = 0;
            return new(owned);
        }

        public void Dispose()
        {
            Array.Clear(IntegerBytes);
            Array.Clear(children);
            Array.Clear(ordered);
            for (var i = 0; i < count; i++)
                Array.Clear(ImmutableCollectionsMarshal.AsArray(rows[i])!);
            count = 0;
            var cells = rows.Count == 0 ? 0 : (long)rows.Count * rows[0].Length;
            if (cells + rows.Capacity + ordered.Length + 2L * children.Length <= PostgresNpgsqlExecution.MaximumRetainedSlots)
                Interlocked.CompareExchange(ref owner.spare, this, null);
        }
    }

    internal bool TryProject(ImmutableArray<Row> rows, CancellationToken token, out TResult result) =>
        TryProject(rows, token, out result, out _);

    // Injected executors supply owned rows, which must never become reusable scratch.
    internal bool TryProject(ImmutableArray<Row> rows, CancellationToken token, out TResult result,
        out PostgresProjectionRejection reason) =>
        TryProject(rows.AsSpan(), new Row[rows.Length], new ReadOnlyMemory<Row>[collections.Length],
            token, out result, out reason);

    bool TryProject(ReadOnlySpan<Row> rows, Row[] ordered, ReadOnlyMemory<Row>[] children,
        CancellationToken token, out TResult result, out PostgresProjectionRejection reason)
    {
        result = default!;
        reason = default;
        token.ThrowIfCancellationRequested();
        if (rows.IsEmpty) return true;
        // Reuse one sort buffer across the Cartesian product. Only distinct rows
        // from earlier collections must survive until the final admission check.
        for (var index = 0; index < collections.Length; index++)
        {
            var plan = collections[index];
            var count = 0;
            for (var i = 0; i < rows.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                if (index == 0 && RejectParent(i == 0 ? default : rows[0], row) is { } parentFailure)
                {
                    reason = parentFailure;
                    return false;
                }
                if (RejectChild(plan, row, out var hasChild) is { } failure)
                {
                    reason = failure;
                    return false;
                }
                if (hasChild) ordered[count++] = row;
            }
            ordered.AsSpan(0, count).Sort(plan.Compare);
            var distinct = 0;
            for (var i = 0; i < count; i++)
            {
                var row = ordered[i];
                if (distinct != 0 && plan.Compare(ordered[distinct - 1], row) == 0)
                {
                    if (!Matches(plan.Fields, ordered[distinct - 1], row))
                    {
                        reason = PostgresProjectionRejection.ConflictingChild;
                        return false;
                    }
                }
                else ordered[distinct++] = row;
            }
            var admitted = ordered.AsMemory(0, distinct);
            children[index] = index == collections.Length - 1 ? admitted : admitted.ToArray();
        }
        token.ThrowIfCancellationRequested();
        result = construct(rows[0], children);
        return true;
    }

    static bool Matches(Field[] fields, Row first, Row row)
    {
        foreach (var field in fields)
            if (!field.Slot.Present(row) || !Equals(first[field.Slot.Index], row[field.Slot.Index])) return false;
        return true;
    }
}
