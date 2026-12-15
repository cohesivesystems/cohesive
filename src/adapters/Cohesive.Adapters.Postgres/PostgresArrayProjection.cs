using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cohesive.Model;
using Cohesive.Model.Authoring;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Compilation;

namespace Cohesive.Adapters.Postgres;

// Direct arrays and nested DTOs share the same exact, JSON-compatible scalar subset.
internal static class PostgresDtoScalar
{
    internal static Func<PostgresArrayCell, bool>? Bind(TypeRef? semantic, Type target, FieldNullability nullability)
    {
        if (semantic is not ScalarTypeRef { Format: PrimitiveFormat.None } scalar
            || !DefaultClrTypeRefMapper.TryMapScalarTypeKind(target, out var kind) || kind != scalar.Kind)
            return null;
        if (target == typeof(string))
            return nullability == FieldNullability.Nullable
                ? static v => v.Reference is null || ValidText(v.Reference)
                : static v => ValidText(v.Reference);
        if (target == typeof(int)) return static v => v.IsInt32;
        if (target == typeof(long)) return static v => v.IsInt64;
        if (target == typeof(bool)) return static v => v.Reference is bool;
        return null;
    }

    // Admission has already verified the exact width, including for nested DTOs.
    internal static Expression Read(Expression cell, Type target)
    {
        if (target == typeof(int)) return Expression.Property(cell, nameof(PostgresArrayCell.Int32));
        if (target == typeof(long)) return Expression.Property(cell, nameof(PostgresArrayCell.Int64));
        return Expression.Convert(Expression.Property(cell, nameof(PostgresArrayCell.Reference)), target);
    }

    static bool ValidText(object? value) => value is string text && DtoConstructor.IsJsonSafeString(text);
}

// Direct arrays retain scalar values until the entire page is admitted. Keep
// the original integer width so null, zero and a mismatched type stay distinct.
internal readonly struct PostgresArrayCell
{
    // Private tags share the reference slot with strings, booleans and nulls.
    static readonly object Int32Tag = new();
    static readonly object Int64Tag = new();
    readonly object? value;
    readonly long number;

    PostgresArrayCell(object? value, long number) => (this.value, this.number) = (value, number);

    internal static PostgresArrayCell FromInt32(int value) => new(Int32Tag, value);
    internal static PostgresArrayCell FromInt64(long value) => new(Int64Tag, value);
    internal static PostgresArrayCell FromText(string text) => new(text, 0);
    internal static PostgresArrayCell FromObject(object? value) => value switch
    {
        int i => FromInt32(i),
        long l => FromInt64(l),
        _ => new(value, 0)
    };

    internal bool IsInt32 => ReferenceEquals(value, Int32Tag);
    internal bool IsInt64 => ReferenceEquals(value, Int64Tag);
    internal int Int32 => (int)number;
    internal long Int64 => number;
    internal object? Reference => value;

    internal bool SameValue(PostgresArrayCell other) =>
        number == other.number && Equals(value, other.value);

    internal static ImmutableArray<object?> SnapshotRow(PostgresArrayCell[] cells)
    {
        var row = ImmutableArray.CreateBuilder<object?>(cells.Length);
        foreach (var cell in cells) row.Add(cell.Snapshot());
        return row.MoveToImmutable();
    }

    internal object? Snapshot()
    {
        if (IsInt32) return Int32;
        if (IsInt64) return Int64;
        return value;
    }
}

// Only the canonical BuildArrayQuery terminal promises one result per input row.
// Do not infer that contract from the CLR return type of a custom projection.
internal sealed class PostgresArrayProjection<TResult>
{
    readonly Func<PostgresArrayCell, bool>[] checks;
    readonly Func<Buffer, TResult> materialize;

    PostgresArrayProjection(Func<PostgresArrayCell, bool>[] checks, Func<Buffer, TResult> materialize) =>
        (this.checks, this.materialize) = (checks, materialize);

    internal static PostgresArrayProjection<TResult>? Prepare<TInput>(
        RelationQuery<TInput, TResult> query, PostgresRelationQueryCompiledArtifact artifact)
    {
        if (!query.IsDirectRowArray || !typeof(TResult).IsSZArray || !RuntimeFeature.IsDynamicCodeSupported
            || JsonSerializerOptions.Default.RespectNullableAnnotations
            || JsonSerializerOptions.Default.RespectRequiredConstructorParameters
            || artifact.Branch.Kind != RelationQueryNativeResultKind.QueryRows
            || !artifact.Contributors.IsEmpty || !artifact.PresenceBindings.IsEmpty)
            return null;

        var item = typeof(TResult).GetElementType()!;
        if (DtoConstructor.Properties(item) is not { } properties || properties.Length != artifact.ResultFields.Length)
            return null;
        var members = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
        foreach (var property in properties)
            if (!members.TryAdd(DefaultClrTypeRefMapper.GetSerializedMemberName(property), property)) return null;

        var row = Expression.Parameter(typeof(PostgresArrayCell[]));
        var bindings = new Dictionary<PropertyInfo, Expression>();
        var checks = new Func<PostgresArrayCell, bool>[properties.Length];
        for (var index = 0; index < artifact.ResultFields.Length; index++)
        {
            var field = artifact.ResultFields[index];
            if (!field.PresenceDependencies.IsEmpty || !field.Field.Path.TryGetDirectFieldName(out var name)
                || !members.Remove(name, out var property)
                || PostgresDtoScalar.Bind(field.ValueContract.Type, property.PropertyType,
                    field.ValueContract.Nullability) is not { } accept)
                return null;
            var cell = Expression.ArrayIndex(row, Expression.Constant(index));
            checks[index] = accept;
            bindings.Add(property, PostgresDtoScalar.Read(cell, property.PropertyType));
        }

        if (DtoConstructor.Bind(item, bindings) is not { } body) return null;
        return new(checks, CompileArray(item, row, body));
    }

    // Compile one loop per prepared shape. The constructor reads the current row
    // directly, without a second compiled delegate call for each array element.
    static Func<Buffer, TResult> CompileArray(Type item, ParameterExpression row, Expression construct)
    {
        var rows = Expression.Parameter(typeof(Buffer), "rows");
        var result = Expression.Variable(typeof(TResult), "result");
        var index = Expression.Variable(typeof(int), "index");
        var done = Expression.Label();
        var loop = Expression.Loop(Expression.IfThenElse(
            Expression.LessThan(index, Expression.ArrayLength(result)),
            Expression.Block(
                Expression.Assign(row, Expression.Property(rows, "Item", index)),
                Expression.Assign(Expression.ArrayAccess(result, index), construct),
                Expression.PostIncrementAssign(index)),
            Expression.Break(done)), done);
        var body = Expression.Block([result, index, row],
            Expression.Assign(result, Expression.NewArrayBounds(item, Expression.Property(rows, nameof(Buffer.Count)))),
            loop,
            result);
        return Expression.Lambda<Func<Buffer, TResult>>(body, rows).Compile();
    }

    // A prepared reader retains at most one small, cleared workspace. Overlapping
    // reads (including reentrant DTO constructors) always own distinct buffers.
    Buffer? spare;

    internal Buffer Begin() => Interlocked.Exchange(ref spare, null) ?? new(this);

    internal sealed class Buffer : IDisposable
    {
        // Cap retention by both row and cell count, independently of the query's
        // admission limits. Larger results still grow on demand for this call.
        readonly List<PostgresArrayCell[]> rows = [];
        readonly PostgresArrayProjection<TResult> owner;
        // Shared by successive fields only while this workspace is exclusively leased.
        internal byte[] ScalarBytes { get; } = new byte[128];

        // The ordinal metadata is valid for one result only. Reset on release,
        // including after a cancelled or partially consumed row.
        internal PostgresArrayReadMode[] Modes { get; }

        internal Buffer(PostgresArrayProjection<TResult> owner)
        {
            this.owner = owner;
            Modes = new PostgresArrayReadMode[owner.checks.Length];
        }

        internal int Count { get; private set; }
        internal PostgresArrayCell[] this[int index] => rows[index];

        // NextRow includes the row being filled. Never look at retained slots
        // from a previous invocation, even when this page is shorter.
        internal PostgresArrayCell[]? PreviousRow => Count > 1 ? rows[Count - 2] : null;

        internal PostgresArrayCell[] NextRow()
        {
            if (Count == rows.Count) rows.Add(new PostgresArrayCell[owner.checks.Length]);
            // Include partial rows in cleanup if decoding fails or is cancelled.
            return rows[Count++];
        }

        internal void Add(ReadOnlySpan<object?> values)
        {
            if (values.Length != owner.checks.Length)
                throw new InvalidOperationException("The native row width differs from its compiled projection.");
            var row = NextRow();
            for (var i = 0; i < row.Length; i++) row[i] = PostgresArrayCell.FromObject(values[i]);
        }

        internal PostgresNpgsqlCommandResult Snapshot()
        {
            var snapshot = ImmutableArray.CreateBuilder<ImmutableArray<object?>>(Count);
            for (var i = 0; i < Count; i++)
                snapshot.Add(PostgresArrayCell.SnapshotRow(rows[i]));
            return new(snapshot.MoveToImmutable());
        }

        public void Dispose()
        {
            Array.Clear(ScalarBytes);
            Array.Clear(Modes);
            // Account for both the reference and the integer in each cell.
            if (2L * rows.Count * owner.checks.Length + rows.Capacity > PostgresNpgsqlExecution.MaximumRetainedSlots)
            {
                rows.Clear();
                Count = 0;
                return;
            }
            for (var i = 0; i < Count; i++) Array.Clear(rows[i]);
            Count = 0;
            Interlocked.CompareExchange(ref owner.spare, this, null);
        }
    }

    internal bool TryProject(Buffer rows, CancellationToken token, out TResult result)
    {
        // Check the whole buffer before invoking user code. A late rejection must
        // be able to hand the original rows to canonical assembly exactly once.
        result = default!;
        for (var index = 0; index < rows.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[index];
            for (var i = 0; i < checks.Length; i++)
                if (!checks[i](row[i])) return false;
        }
        token.ThrowIfCancellationRequested();
        result = materialize(rows);
        return true;
    }
}
