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
    internal static Func<object?, bool>? Bind(TypeRef? semantic, Type target, FieldNullability nullability)
    {
        if (semantic is not ScalarTypeRef { Format: PrimitiveFormat.None } scalar
            || !DefaultClrTypeRefMapper.TryMapScalarTypeKind(target, out var kind) || kind != scalar.Kind)
            return null;
        if (target == typeof(string))
            return nullability == FieldNullability.Nullable ? static v => v is null || ValidText(v) : ValidText;
        if (target == typeof(int) || target == typeof(long) || target == typeof(bool))
            return target.IsInstanceOfType;
        return null;
    }

    static bool ValidText(object? value) => value is string text && DtoConstructor.IsJsonSafeString(text);
}

// Only the canonical BuildArrayQuery terminal promises one result per input row.
// Do not infer that contract from the CLR return type of a custom projection.
internal sealed class PostgresArrayProjection<TResult>
{
    readonly Func<object?, bool>[] checks;
    readonly Func<Buffer, TResult> materialize;

    PostgresArrayProjection(Func<object?, bool>[] checks, Func<Buffer, TResult> materialize) =>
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

        var row = Expression.Parameter(typeof(object[]));
        var bindings = new Dictionary<PropertyInfo, Expression>();
        var checks = new Func<object?, bool>[properties.Length];
        for (var index = 0; index < artifact.ResultFields.Length; index++)
        {
            var field = artifact.ResultFields[index];
            if (!field.PresenceDependencies.IsEmpty || !field.Field.Path.TryGetDirectFieldName(out var name)
                || !members.Remove(name, out var property)
                || PostgresDtoScalar.Bind(field.ValueContract.Type, property.PropertyType,
                    field.ValueContract.Nullability) is not { } accept)
                return null;
            checks[index] = accept;
            var value = Expression.ArrayIndex(row, Expression.Constant(index));
            bindings.Add(property, Expression.Convert(value, property.PropertyType));
        }

        if (DtoConstructor.Bind(item, bindings) is not { } body) return null;
        var factory = Expression.Lambda(typeof(Func<,>).MakeGenericType(typeof(object[]), item), body, row).Compile();
        var rows = Expression.Parameter(typeof(Buffer));
        var call = Expression.Call(typeof(PostgresArrayProjection<TResult>), nameof(CreateArray),
            [item], rows, Expression.Constant(factory));
        return new(checks, Expression.Lambda<Func<Buffer, TResult>>(call, rows).Compile());
    }

    static T[] CreateArray<T>(Buffer rows, Func<object?[], T> create)
    {
        var result = new T[rows.Count];
        for (var i = 0; i < rows.Count; i++) result[i] = create(rows[i]);
        return result;
    }

    // A prepared reader retains at most one small, cleared workspace. Overlapping
    // reads (including reentrant DTO constructors) always own distinct buffers.
    Buffer? spare;

    internal Buffer Begin() => Interlocked.Exchange(ref spare, null) ?? new(this);

    internal sealed class Buffer : IDisposable
    {
        // Cap retention by both row and cell count, independently of the query's
        // admission limits. Larger results still grow on demand for this call.
        const int MaximumRetainedSlots = 1024;
        readonly List<object?[]> rows = [];
        readonly PostgresArrayProjection<TResult> owner;
        internal Action<object?[]> Accept { get; }
        internal byte[] IntegerBytes { get; } = new byte[sizeof(int)];

        internal Buffer(PostgresArrayProjection<TResult> owner)
        {
            this.owner = owner;
            Accept = values => Add(values);
        }

        internal int Count { get; private set; }
        internal object?[] this[int index] => rows[index];

        internal void Add(ReadOnlySpan<object?> values)
        {
            if (values.Length != owner.checks.Length)
                throw new InvalidOperationException("The native row width differs from its compiled projection.");
            if (Count == rows.Count) rows.Add(new object?[values.Length]);
            values.CopyTo(rows[Count++]);
        }

        internal PostgresNpgsqlCommandResult Snapshot()
        {
            var snapshot = ImmutableArray.CreateBuilder<ImmutableArray<object?>>(Count);
            for (var i = 0; i < Count; i++) snapshot.Add(ImmutableArray.CreateRange(rows[i]));
            return new(snapshot.MoveToImmutable());
        }

        public void Dispose()
        {
            Array.Clear(IntegerBytes);
            if ((long)rows.Count * owner.checks.Length + rows.Capacity > MaximumRetainedSlots)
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
