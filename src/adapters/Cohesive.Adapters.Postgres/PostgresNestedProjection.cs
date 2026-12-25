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
    // Native buffers own typed cells. Streaming and injected executors borrow
    // existing object rows through the same admission and construction plan.
    readonly struct ProjectionRow
    {
        readonly Row original;
        internal readonly PostgresArrayCell[]? Cells;

        internal ProjectionRow(int width) => Cells = new PostgresArrayCell[width];
        ProjectionRow(Row row) => original = row;
        public static implicit operator ProjectionRow(Row row) => new(row);
        internal bool IsDefault => Cells is null && original.IsDefault;
        public PostgresArrayCell this[int index] =>
            Cells is null ? PostgresArrayCell.FromObject(original[index]) : Cells[index];
    }

    readonly record struct Slot(int Index, int[] Dependencies)
    {
        internal bool Present(ProjectionRow row)
        {
            foreach (var flag in Dependencies)
                if (row[flag].Reference is not true) return false;
            return true;
        }

        internal object? Read(ProjectionRow row) => Present(row) ? row[Index].Reference : null;
    }

    readonly record struct Field(Slot Slot, Func<PostgresArrayCell, bool> Accept);

    sealed class CollectionPlan(Slot key, Field[] fields)
    {
        internal Slot Key => key;
        internal Field[] Fields => fields;
        internal readonly Comparison<ProjectionRow> Compare = (a, b) =>
            string.CompareOrdinal((string)a[key.Index].Reference!, (string)b[key.Index].Reference!);
    }

    readonly Slot parentKey;
    readonly Field[] parentFields;
    readonly CollectionPlan[] collections;
    readonly Func<ProjectionRow, ReadOnlyMemory<ProjectionRow>[], TResult> construct;

    // Streaming and JSON writers are only prepared for a single reversible collection.
    Slot childKey => collections[0].Key;
    Field[] childFields => collections[0].Fields;

    PostgresNestedProjection(Slot parentKey, Field[] parentFields, CollectionPlan[] collections,
        Func<ProjectionRow, ReadOnlyMemory<ProjectionRow>[], TResult> construct)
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

        var row = Expression.Parameter(typeof(ProjectionRow));
        var children = Expression.Parameter(typeof(ReadOnlyMemory<ProjectionRow>[]));
        var parentFields = new List<Field>();
        var plans = new List<CollectionPlan>();
        var members = new List<PropertyInfo>();
        Expression? collectionValue = null;
        Delegate? itemFactory = null;
        var body = Bind(typeof(TResult), assembly.Fields, parentFields, null);
        if (body is null || plans.Count != targets.Count) return null;
        var plan = new PostgresNestedProjection<TResult>(parentKey, [.. parentFields], [.. plans],
            Expression.Lambda<Func<ProjectionRow, ReadOnlyMemory<ProjectionRow>[], TResult>>(body, row, children).Compile());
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
                    var factory = Expression.Lambda(typeof(Func<,>).MakeGenericType(typeof(ProjectionRow), item), value, row).Compile();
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
                    bindings.Add(property, PostgresDtoScalar.Read(raw, target));
                }
                else if (EnumValues(semantic, graph, target) is { } values)
                {
                    checks.Add(new(slot, v => v.Reference is string text && values.ContainsKey(text)));
                    bindings.Add(property, Expression.Convert(Expression.Property(Expression.Constant(values),
                        "Item", PostgresDtoScalar.Read(raw, typeof(string))), target));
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

    static List<T> Materialize<T>(ReadOnlyMemory<ProjectionRow> rows, Func<ProjectionRow, T> construct)
    {
        var result = new List<T>(rows.Length);
        foreach (var row in rows.Span) result.Add(construct(row));
        return result;
    }

    // Both projection modes apply the same admission policy before construction.
    PostgresProjectionRejection? RejectReason(ProjectionRow first, ProjectionRow row, out bool hasChild)
    {
        hasChild = false;
        return RejectParent(first, row) ?? RejectChild(collections[0], row, out hasChild);
    }

    PostgresProjectionRejection? RejectParent(ProjectionRow first, ProjectionRow row)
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

    static PostgresProjectionRejection? RejectChild(CollectionPlan plan, ProjectionRow row, out bool hasChild)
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
        // Sequential fields share scratch storage within this invocation only.
        // The first non-null field determines each physical mode for this result.
        internal byte[] ScalarBytes { get; } = new byte[128];
        internal PostgresArrayReadMode[] Modes { get; private set; } = [];
        internal PostgresArrayCell[]? PreviousRow => count > 1 ? rows[count - 2].Cells : null;
        readonly List<ProjectionRow> rows = [];
        readonly ReadOnlyMemory<ProjectionRow>[] children = new ReadOnlyMemory<ProjectionRow>[owner.collections.Length];
        ProjectionRow[] ordered = [];
        int count;

        internal PostgresArrayCell[] NextRow(int width)
        {
            // Include the current row in cleanup even on partial decode.
            if (rows.Count == 0) Modes = new PostgresArrayReadMode[width];
            if (count == rows.Count) rows.Add(new(width));
            var values = rows[count++].Cells!;
            if (values.Length != width)
                throw new InvalidOperationException("The native row width changed during projection.");
            return values;
        }

        internal bool TryProject(CancellationToken token, out TResult result, out PostgresProjectionRejection reason)
        {
            if (ordered.Length < count) ordered = new ProjectionRow[count];
            return owner.TryProject(CollectionsMarshal.AsSpan(rows)[..count], ordered, children, token, out result, out reason);
        }

        // Only canonical fallback needs owned, boxed values in provider order.
        internal PostgresNpgsqlCommandResult Snapshot()
        {
            var snapshot = ImmutableArray.CreateBuilder<Row>(count);
            for (var i = 0; i < count; i++)
                snapshot.Add(PostgresArrayCell.SnapshotRow(rows[i].Cells!));
            return new(snapshot.MoveToImmutable());
        }

        public void Dispose()
        {
            Array.Clear(ScalarBytes);
            Array.Clear(Modes);
            Array.Clear(children);
            Array.Clear(ordered);
            for (var i = 0; i < count; i++)
                Array.Clear(rows[i].Cells!);
            count = 0;
            var cells = rows.Count == 0 ? 0 : (long)rows.Count * rows[0].Cells!.Length;
            // Both a cell and a row view occupy two slots.
            if (2L * (cells + rows.Capacity + ordered.Length + children.Length) + Modes.Length <= PostgresNpgsqlExecution.MaximumRetainedSlots)
                Interlocked.CompareExchange(ref owner.spare, this, null);
        }
    }

    internal bool TryProject(ImmutableArray<Row> rows, CancellationToken token, out TResult result) =>
        TryProject(rows, token, out result, out _);

    // Injected executors supply owned rows, which must never become reusable scratch.
    internal bool TryProject(ImmutableArray<Row> rows, CancellationToken token, out TResult result,
        out PostgresProjectionRejection reason)
    {
        var views = new ProjectionRow[rows.Length];
        for (var i = 0; i < rows.Length; i++) views[i] = rows[i];
        return TryProject(views, new ProjectionRow[rows.Length], new ReadOnlyMemory<ProjectionRow>[collections.Length],
            token, out result, out reason);
    }

    bool TryProject(ReadOnlySpan<ProjectionRow> rows, ProjectionRow[] ordered, ReadOnlyMemory<ProjectionRow>[] children,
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

    static bool Matches(Field[] fields, ProjectionRow first, ProjectionRow row)
    {
        foreach (var field in fields)
            if (!field.Slot.Present(row) || !first[field.Slot.Index].SameValue(row[field.Slot.Index])) return false;
        return true;
    }
}
