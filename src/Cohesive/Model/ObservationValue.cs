using System.Collections;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cohesive.Model.Serialization;

namespace Cohesive.Model;

/// <summary>
/// Compact scalar/object/array JSON-like value container used by observation and entity-state snapshots.
/// </summary>
/// <remarks>
/// Caller-owned mutable object dictionaries, arrays, and byte buffers are snapshotted during construction.
/// Subsequent mutation of the supplied storage does not change the observation value. Immutable collection
/// storage may be retained directly because its ownership contract prevents subsequent mutation.
/// Only the payload selected by <see cref="Kind"/> is retained; inactive payload accessors are unspecified.
/// </remarks>
[JsonConverter(typeof(ObservationValueJsonConverter))]
public readonly struct ObservationValue : IEquatable<ObservationValue>
{
    /// <summary>Structural changes to observations. Arrays use replacement unless supplied a keyed collection edit.</summary>
    public static IChangeStructure<ObservationValue, ObservationChange> Changes => StructuralChanges;

    internal static ObservationChangeStructure StructuralChanges { get; } = new();

    static readonly Lazy<JsonSerializerOptions> DeclaredJsonOptions = new(() =>
    {
        var options = new JsonSerializerOptions { AllowDuplicateProperties = false };
        options.Converters.Add(new DeclaredJsonValueConverterFactory());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    });
    internal static JsonSerializerOptions DeclaredJsonProfile => DeclaredJsonOptions.Value;

    // Only immutable reflection facts are shared; property values and traversal state stay local.
    static readonly WeakPreparationCache<Type, ClrProjectionProperty[]> ProjectionProperties = new();
    readonly record struct ClrProjectionProperty(PropertyInfo Property, string Name, bool UseDeclaredJson);

    static ClrProjectionProperty[] GetProjectionProperties(Type type) =>
        ProjectionProperties.Get(type, static owner =>
        {
            var properties = GetReadableProperties(owner);
            var prepared = new ClrProjectionProperty[properties.Length];
            var count = 0;
            foreach (var property in properties)
                if (!ShouldIgnoreProperty(property))
                    prepared[count++] = new(property, ResolvePropertyName(property),
                        ShouldProjectWithDeclaredJsonType(property.PropertyType));
            if (count != prepared.Length) System.Array.Resize(ref prepared, count);
            return prepared;
        });

    // Binds only exact CLR property bags whose entire projection is known. Keep the regular
    // projection's property order and exception behavior even when the layout order differs.
    internal delegate void ScalarProjection(object source, ObservationValue[] values, int offset);

    internal static ScalarProjection? CompileCompleteScalarProjection(Type type, ObservationLayout layout)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !type.IsClass || type.IsAbstract
            || type == typeof(string) || typeof(Uri).IsAssignableFrom(type)
            || typeof(IEnumerable).IsAssignableFrom(type) || typeof(JsonNode).IsAssignableFrom(type)
            || type == typeof(JsonDocument) || UsesDeclaredJsonConversion(type))
            return null;

        var properties = GetProjectionProperties(type);
        if (properties.Length != layout.Count)
            return null;

        var source = Expression.Parameter(typeof(object), "source");
        var values = Expression.Parameter(typeof(ObservationValue[]), "values");
        var offset = Expression.Parameter(typeof(int), "offset");
        var instance = Expression.Convert(source, type);
        var exception = Expression.Parameter(typeof(Exception), "exception");
        var wrapper = typeof(TargetInvocationException).GetConstructor([typeof(Exception)])!;
        var occupied = new bool[layout.Count];
        List<Expression> steps = [];
        foreach (var property in properties)
        {
            var propertyType = property.Property.PropertyType;
            if (property.UseDeclaredJson || property.Property.GetMethod is not { IsPublic: true }
                || string.IsNullOrWhiteSpace(property.Name)
                || !layout.TryGetOrdinal(property.Name, out var ordinal) || occupied[ordinal])
                return null;

            var factory = propertyType == typeof(string) ? nameof(FromString)
                : propertyType == typeof(decimal) ? nameof(FromDecimal)
                : propertyType == typeof(int) ? nameof(FromInt64) : null;
            if (factory is null)
                return null;

            occupied[ordinal] = true;
            var get = Expression.TryCatch(Expression.Property(instance, property.Property),
                Expression.Catch(exception, Expression.Throw(Expression.New(wrapper, exception), propertyType)));
            steps.Add(Expression.Assign(Expression.ArrayAccess(values, Expression.Add(offset, Expression.Constant(ordinal))),
                Expression.Call(typeof(ObservationValue), factory, Type.EmptyTypes,
                    propertyType == typeof(int) ? Expression.Convert(get, typeof(long)) : get)));
        }
        return Expression.Lambda<ScalarProjection>(Expression.Block(typeof(void), steps), source, values, offset).Compile();
    }

    readonly ScalarPayload scalar;
    readonly object? reference;

    // Composite storage is immutable after construction: public inputs are snapshotted or
    // use framework immutable collections. Identity scopes derived structural evidence only.
    // A page identifies many rows. Caching evidence under its identity would mix them.
    internal object? CompositeStorage => Kind is ObservationValueKind.Object or ObservationValueKind.Array
        && reference is not (OrdinalPage or ScalarPage) ? reference : null;

    /// <summary>Creates a value whose active payload is selected by <paramref name="kind"/>.</summary>
    /// <param name="kind">The logical value kind that selects the active payload.</param>
    /// <param name="int64">The Int64 payload when <paramref name="kind"/> is <see cref="ObservationValueKind.Int64"/>.</param>
    /// <param name="d">The binary floating-point payload when <paramref name="kind"/> is <see cref="ObservationValueKind.Double"/>.</param>
    /// <param name="b">The Boolean payload when <paramref name="kind"/> is <see cref="ObservationValueKind.Bool"/>.</param>
    /// <param name="s">The string or temporal text payload for string-backed kinds.</param>
    /// <param name="fields">The object properties when <paramref name="kind"/> is <see cref="ObservationValueKind.Object"/>.</param>
    /// <param name="array">The array items when <paramref name="kind"/> is <see cref="ObservationValueKind.Array"/>.</param>
    /// <param name="bytes">The binary payload when <paramref name="kind"/> is <see cref="ObservationValueKind.Bytes"/>.</param>
    /// <param name="dec">The exact base-10 payload when <paramref name="kind"/> is <see cref="ObservationValueKind.Decimal"/>.</param>
    public ObservationValue(
        ObservationValueKind kind,
        long int64 = 0,
        double d = 0,
        bool b = false,
        string? s = null,
        IReadOnlyDictionary<string, ObservationValue>? fields = null,
        ObservationValue[]? array = null,
        ReadOnlyMemory<byte> bytes = default,
        decimal dec = 0m)
    {
        Kind = kind;
        scalar = kind switch
        {
            ObservationValueKind.Int64 => new(int64),
            ObservationValueKind.Double => new(d),
            ObservationValueKind.Bool => new(b),
            ObservationValueKind.Decimal => new(dec),
            _ => default
        };
        reference = kind switch
        {
            ObservationValueKind.String
                or ObservationValueKind.DateTimeOffset
                or ObservationValueKind.DateOnly
                or ObservationValueKind.TimeOnly
                or ObservationValueKind.TimeSpan => s,
            ObservationValueKind.Object => SnapshotFields(fields),
            ObservationValueKind.Array => SnapshotArray(array),
            ObservationValueKind.Bytes => SnapshotBytes(bytes),
            _ => null
        };
    }

    ObservationValue(ImmutableArray<ObservationValue> array)
    {
        Kind = ObservationValueKind.Array;
        scalar = default;
        reference = ImmutableCollectionsMarshal.AsArray(array) ?? EmptyArrayValues;
    }

    internal ObservationValue(ChildSequence<ObservationValue> items)
    {
        Kind = ObservationValueKind.Array;
        scalar = default;
        reference = items;
    }

    internal ChildSequence<ObservationValue> ChildItems =>
        reference as ChildSequence<ObservationValue> ?? new(Array);

    ObservationValue(byte[] ownedBytes)
    {
        Kind = ObservationValueKind.Bytes;
        scalar = default;
        reference = ownedBytes.Length == 0 ? null : ownedBytes;
    }

    ObservationValue(Dictionary<string, ObservationValue> ownedFields)
    {
        Kind = ObservationValueKind.Object;
        scalar = default;
        reference = ownedFields.Count == 0
            ? EmptyObjectValues
            : new OwnedObservationFields(ownedFields);
    }

    /// <summary>
    /// Value shape kind.
    /// </summary>
    public ObservationValueKind Kind { get; }

    /// <summary>
    /// 64-bit integer payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Int64"/>.
    /// </summary>
    public long Int64 => scalar.Int64;

    /// <summary>
    /// Floating-point payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Double"/>.
    /// </summary>
    public double Double => scalar.Double;

    /// <summary>
    /// Base-10 numeric payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Decimal"/>.
    /// </summary>
    public decimal Decimal => scalar.Decimal;

    /// <summary>
    /// Boolean payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Bool"/>.
    /// </summary>
    public bool Bool => scalar.Bool;

    /// <summary>
    /// String payload when <see cref="Kind"/> is <see cref="ObservationValueKind.String"/>
    /// or a temporal string-backed kind.
    /// </summary>
    public string? String => reference as string;

    /// <summary>
    /// Object payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Object"/>.
    /// </summary>
    public IReadOnlyDictionary<string, ObservationValue>? Fields =>
        reference is OrdinalPage page ? page.View((int)scalar.Int64)
            : reference is ScalarPage compact ? compact.View((int)scalar.Int64)
            : reference as IReadOnlyDictionary<string, ObservationValue>;

    /// <summary>
    /// Immutable array payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Array"/>.
    /// </summary>
    public ImmutableArray<ObservationValue> Array =>
        reference is ObservationValue[] values
            ? ImmutableCollectionsMarshal.AsImmutableArray(values)
            : reference is ChildSequence<ObservationValue> items ? items.Array : [];

    /// <summary>
    /// Binary payload when <see cref="Kind"/> is <see cref="ObservationValueKind.Bytes"/>.
    /// </summary>
    public ReadOnlyMemory<byte> Bytes =>
        reference is byte[] values
            ? values
            : ReadOnlyMemory<byte>.Empty;

    /// <summary>Attempts to resolve a direct or nested field from this object value.</summary>
    /// <param name="path">Canonical field-only path to resolve. A default path is treated as absent.</param>
    /// <param name="value">The resolved value when present; otherwise the default value.</param>
    /// <returns>
    /// <see langword="true"/> when this value is an object containing the complete path; otherwise
    /// <see langword="false"/>. A default path is treated as absent.
    /// </returns>
    /// <exception cref="NotSupportedException"><paramref name="path"/> contains collection-element navigation.</exception>
    public bool TryGetField(FieldPath path, out ObservationValue value) =>
        TryGetFieldSegments(path.Segments.AsSpan(), out value);

    /// <summary>Builds one owned object from field assignments without copying every intermediate object.</summary>
    /// <param name="assignments">Invocation-owned field-only paths and values, applied in enumeration order.</param>
    /// <returns>An immutable object with ordinal field enumeration.</returns>
    /// <remarks>Equivalent to applying WithField repeatedly to EmptyObject, including overwrite and removal semantics.</remarks>
    /// <exception cref="ArgumentNullException">Assignments are null.</exception>
    /// <exception cref="ArgumentException">A path is empty.</exception>
    /// <exception cref="NotSupportedException">A path contains a non-field segment.</exception>
    /// <exception cref="InvalidOperationException">An assignment traverses a scalar or array.</exception>
    public static ObservationValue FromFieldAssignments(IEnumerable<KeyValuePair<FieldPath, ObservationValue>> assignments) =>
        EmptyObject.WithFields(assignments);

    /// <summary>Applies field assignments to this object in one immutable update.</summary>
    /// <param name="assignments">Field-only paths and values, applied in enumeration order; Undefined removes a field.</param>
    /// <returns>The updated value, or this value when no assignments are supplied.</returns>
    /// <remarks>
    /// Equivalent to repeated WithField calls, while preparing each touched object once. Untouched immutable
    /// subtrees retain their storage. No partial-document admission or durable patch protocol is implied.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Assignments are null.</exception>
    /// <exception cref="ArgumentException">An assignment path is empty.</exception>
    /// <exception cref="NotSupportedException">A path contains a non-field segment.</exception>
    /// <exception cref="InvalidOperationException">An assignment traverses a scalar or array.</exception>
    public ObservationValue WithFields(IEnumerable<KeyValuePair<FieldPath, ObservationValue>> assignments)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        switch (assignments)
        {
            case KeyValuePair<FieldPath, ObservationValue>[] array: return WithFieldSpan(array);
            case ArraySegment<KeyValuePair<FieldPath, ObservationValue>> segment: return WithFieldSpan(segment);
            case ImmutableArray<KeyValuePair<FieldPath, ObservationValue>> immutable: return WithFieldSpan(immutable.AsSpan());
            case List<KeyValuePair<FieldPath, ObservationValue>> list: return WithFieldSpan(CollectionsMarshal.AsSpan(list));
        }
        // Other sequences are buffered once into pooled storage, so every form shares one implementation.
        var buffer = ArrayPool<KeyValuePair<FieldPath, ObservationValue>>.Shared.Rent(
            assignments.TryGetNonEnumeratedCount(out var known) ? Math.Max(known, 1) : 8);
        var count = 0;
        try
        {
            foreach (var assignment in assignments)
            {
                if (count == buffer.Length)
                {
                    var grown = ArrayPool<KeyValuePair<FieldPath, ObservationValue>>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, count).CopyTo(grown);
                    ArrayPool<KeyValuePair<FieldPath, ObservationValue>>.Shared.Return(buffer, clearArray: true);
                    buffer = grown;
                }
                buffer[count++] = assignment;
            }
            return WithFieldSpan(buffer.AsSpan(0, count));
        }
        finally
        {
            ArrayPool<KeyValuePair<FieldPath, ObservationValue>>.Shared.Return(buffer, clearArray: true);
        }
    }

    // The single WithFields implementation. Direct fields need no assignment tree: one owned copy receives the
    // ordered updates. Nested paths prepare each touched object once. The span is read and never retained.
    ObservationValue WithFieldSpan(ReadOnlySpan<KeyValuePair<FieldPath, ObservationValue>> assignments)
    {
        if (assignments.IsEmpty) return this;
        if (Kind is not (ObservationValueKind.Object or ObservationValueKind.Null or ObservationValueKind.Undefined))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be updated as an object.");
        var direct = true;
        foreach (var assignment in assignments)
            if (assignment.Key.Segments.IsDefaultOrEmpty || !assignment.Key.TryGetDirectFieldName(out var name)
                || string.IsNullOrWhiteSpace(name)) { direct = false; break; }
        if (direct)
        {
            var fields = Kind == ObservationValueKind.Object ? Fields : null;
            var owned = new Dictionary<string, ObservationValue>((fields?.Count ?? 0) + assignments.Length, StringComparer.Ordinal);
            if (fields is not null)
            {
                // The shared storage traversal copies built-in stores through their unboxed enumerators.
                var copier = new FieldDictionaryCopier(owned);
                ObservationFieldTraversal.Visit(fields, ref copier);
            }
            foreach (var assignment in assignments)
            {
                assignment.Key.TryGetDirectFieldName(out var name);
                if (assignment.Value.Kind == ObservationValueKind.Undefined) owned.Remove(name);
                else owned[name] = assignment.Value;
            }
            return FromOwnedObjectInOrdinalOrder(owned);
        }
        var root = new AssignmentObject(this);
        foreach (var assignment in assignments)
        {
            if (assignment.Key.Segments.IsDefaultOrEmpty) throw new ArgumentException("An object assignment requires a non-empty field path.", "path");
            root.Set(assignment.Key, 0, assignment.Value);
        }
        return root.Freeze();
    }

    readonly struct FieldDictionaryCopier(Dictionary<string, ObservationValue> target) : IObservationFieldVisitor
    {
        public void Visit<TEnumerator>(TEnumerator fields, bool canonical)
            where TEnumerator : IEnumerator<KeyValuePair<string, ObservationValue>>
        {
            try { while (fields.MoveNext()) target.Add(fields.Current.Key, fields.Current.Value); }
            finally { fields.Dispose(); }
        }
    }

    sealed class AssignmentObject
    {
        readonly Dictionary<string, AssignmentField> fields = new(StringComparer.Ordinal);
        internal AssignmentObject(ObservationValue initial)
        {
            if (initial.Fields is not null)
                foreach (var field in initial.Fields) fields.Add(field.Key, new(field.Value));
        }
        internal void Set(FieldPath path, int index, ObservationValue value)
        {
            var segment = path.Segments[index];
            if (segment.Kind != SegmentKind.Field || string.IsNullOrWhiteSpace(segment.Segment))
                throw new NotSupportedException($"Observation value assignment does not support collection-element path '{path}'.");
            var name = segment.Segment;
            if (index == path.Segments.Length - 1)
            {
                if (value.Kind == ObservationValueKind.Undefined) fields.Remove(name);
                else fields[name] = new(value);
                return;
            }
            fields.TryGetValue(name, out var field);
            var child = field.Children;
            if (child is null)
            {
                if (field.Value.Kind is not (ObservationValueKind.Object or ObservationValueKind.Null or ObservationValueKind.Undefined))
                    throw new InvalidOperationException($"Field path '{path}' cannot be assigned through value kind '{field.Value.Kind}'.");
                child = new(field.Value);
            }
            child.Set(path, index + 1, value);
            if (child.fields.Count == 0) fields.Remove(name);
            else fields[name] = new(Undefined, child);
        }
        internal ObservationValue Freeze()
        {
            var owned = new Dictionary<string, ObservationValue>(fields.Count, StringComparer.Ordinal);
            foreach (var field in fields)
                owned.Add(field.Key, field.Value.Children is { } child ? child.Freeze() : field.Value.Value);
            return FromOwnedObjectInOrdinalOrder(owned);
        }
        readonly record struct AssignmentField(ObservationValue Value, AssignmentObject? Children = null);
    }

    /// <summary>Returns an object value with one direct or nested field assigned immutably.</summary>
    /// <param name="path">Non-empty canonical field-only path to assign.</param>
    /// <param name="value">
    /// Value to assign. <see cref="Undefined"/> removes the terminal field and every empty object ancestor
    /// encountered along <paramref name="path"/>.
    /// </param>
    /// <returns>
    /// A new object value containing the assignment. Existing object properties are retained and ordered ordinally.
    /// </returns>
    /// <remarks>
    /// An <see cref="Undefined"/> or <see cref="Null"/> receiver is treated as an empty object. An existing object is
    /// copied; this value and its dictionaries are never mutated.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// An assignment traverses an existing scalar or array value.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="path"/> contains a non-field segment, including collection-element navigation.
    /// </exception>
    public ObservationValue WithField(FieldPath path, ObservationValue value)
    {
        if (path.Segments.IsDefaultOrEmpty)
            throw new ArgumentException("An object assignment requires a non-empty field path.", nameof(path));

        return WithFieldCore(this, path, segmentIndex: 0, value);
    }

    /// <summary>Returns an object value with one direct or nested field removed immutably.</summary>
    /// <param name="path">Non-empty canonical field-only path to remove.</param>
    /// <returns>
    /// A new object value without the terminal field. Every empty object ancestor encountered along
    /// <paramref name="path"/> is removed as well.
    /// </returns>
    /// <remarks>
    /// An <see cref="Undefined"/> or <see cref="Null"/> receiver is treated as an empty object, so removing from either
    /// produces an empty object value. An existing object is copied and is never mutated.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// The removal traverses an existing scalar or array value.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="path"/> contains a non-field segment, including collection-element navigation.
    /// </exception>
    public ObservationValue WithoutField(FieldPath path) =>
        Kind == ObservationValueKind.Object && Fields is SmallObservationFields small
            && path.TryGetDirectFieldName(out var name)
            ? FromObject(small.Without(name))
            : WithField(path, Undefined);

    /// <summary>
    /// Attempts to resolve a direct or nested field from this object value without materializing a
    /// <see cref="FieldPath"/>.
    /// </summary>
    /// <param name="path">Canonical field-only path segments to resolve. An empty span is treated as absent.</param>
    /// <param name="value">The resolved value when present; otherwise the default value.</param>
    /// <returns>
    /// <see langword="true"/> when this value is an object containing the complete path using ordinal field-name
    /// matching; otherwise <see langword="false"/>.
    /// </returns>
    /// <exception cref="NotSupportedException"><paramref name="path"/> contains collection-element navigation.</exception>
    public bool TryGetFieldSegments(ReadOnlySpan<FieldPathSegment> path, out ObservationValue value)
    {
        if (path.IsEmpty)
        {
            value = default;
            return false;
        }

        var current = this;
        foreach (var segment in path)
        {
            if (segment.Kind != SegmentKind.Field)
            {
                throw new NotSupportedException(
                    "Observation value field lookup does not support collection-element navigation.");
            }

            if (!current.TryGetProperty(segment.Segment!, out var next))
            {
                value = default;
                return false;
            }

            current = next;
        }

        value = current;
        return true;
    }

    static IReadOnlyDictionary<string, ObservationValue>? SnapshotFields(
        IReadOnlyDictionary<string, ObservationValue>? fields)
    {
        if (fields is null)
            return null;
        // Retain owned immutable storage, including nested views over it, exactly as supplied.
        if (ObservationFieldStorage.Of(fields).IsOwnedImmutable)
            return fields;
        if (fields.Count == 0)
            return EmptyObjectValues;
        if (fields is ImmutableDictionary<string, ObservationValue> immutable
            && ReferenceEquals(immutable.KeyComparer, StringComparer.Ordinal))
        {
            return fields;
        }
        if (fields is ImmutableSortedDictionary<string, ObservationValue> sorted
            && ReferenceEquals(sorted.KeyComparer, StringComparer.Ordinal))
        {
            return fields;
        }

        Dictionary<string, ObservationValue> snapshot = new(fields.Count, StringComparer.Ordinal);
        foreach (var (name, value) in fields)
            snapshot.Add(name, value);
        return new OwnedObservationFields(snapshot);
    }

    static ObservationValue[] SnapshotArray(ObservationValue[]? array) => array switch
    {
        null => EmptyArrayValues,
        { Length: 0 } => EmptyArrayValues,
        _ => [.. array]
    };

    static byte[]? SnapshotBytes(ReadOnlyMemory<byte> bytes) =>
        bytes.IsEmpty ? null : bytes.ToArray();

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    readonly struct ScalarPayload
    {
        [FieldOffset(0)]
        public readonly long Int64;

        [FieldOffset(0)]
        public readonly double Double;

        [FieldOffset(0)]
        public readonly decimal Decimal;

        [FieldOffset(0)]
        public readonly bool Bool;

        public ScalarPayload(long value)
        {
            this = default;
            Int64 = value;
        }

        public ScalarPayload(double value)
        {
            this = default;
            Double = value;
        }

        public ScalarPayload(decimal value)
        {
            this = default;
            Decimal = value;
        }

        public ScalarPayload(bool value)
        {
            this = default;
            Bool = value;
        }
    }

    static ObservationValue WithFieldCore(
        ObservationValue current,
        FieldPath path,
        int segmentIndex,
        ObservationValue value)
    {
        var segment = path.Segments[segmentIndex];
        if (segment.Kind != SegmentKind.Field || string.IsNullOrWhiteSpace(segment.Segment))
        {
            throw new NotSupportedException(
                $"Observation value assignment does not support collection-element path '{path}'.");
        }

        var name = segment.Segment;
        var fields = ImmutableSortedDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
        if (current.Kind == ObservationValueKind.Object && current.Fields is not null)
        {
            foreach (var (key, existing) in current.Fields)
                fields[key] = existing;
        }
        else if (current.Kind is not ObservationValueKind.Undefined and not ObservationValueKind.Null)
        {
            throw new InvalidOperationException(
                $"Field path '{path}' cannot be assigned through value kind '{current.Kind}'.");
        }

        if (segmentIndex == path.Segments.Length - 1)
        {
            if (value.Kind == ObservationValueKind.Undefined)
                fields.Remove(name);
            else
                fields[name] = value;
        }
        else
        {
            var child = fields.GetValueOrDefault(name, EmptyObject);
            var updated = WithFieldCore(child, path, segmentIndex + 1, value);
            if (updated.Kind == ObservationValueKind.Object && updated.Fields?.Count == 0)
                fields.Remove(name);
            else
                fields[name] = updated;
        }

        return FromObject(fields.ToImmutable());
    }

    static readonly ObservationValue[] EmptyArrayValues = [];
    static readonly IReadOnlyDictionary<string, ObservationValue> EmptyObjectValues = new ReadOnlyDictionary<string, ObservationValue>(new Dictionary<string, ObservationValue>(capacity: 0, comparer: StringComparer.Ordinal));
    const int UndefinedHash = unchecked((int)0x5F9A43C1);
    const int NullHash = unchecked((int)0x4A0F1B77);
    const int FalseHash = unchecked((int)0x11F1C2A3);
    const int TrueHash = unchecked((int)0x22E4D5B1);
    const int NumericHashMarker = unchecked((int)0x4E554D31);
    const int StringHashMarker = unchecked((int)0x53545231);
    const int DateTimeOffsetHashMarker = unchecked((int)0x44544F31);
    const int DateOnlyHashMarker = unchecked((int)0x444F4E31);
    const int TimeOnlyHashMarker = unchecked((int)0x544F4E31);
    const int TimeSpanHashMarker = unchecked((int)0x54535031);
    const int BytesHashSeed = unchecked((int)0x42595445);
    const int ObjectHashSeed = unchecked((int)0x4F424A31);
    const int ArrayHashSeed = unchecked((int)0x41525231);

    /// <summary>
    /// Creates an undefined observation value.
    /// </summary>
    public static ObservationValue Undefined => new(ObservationValueKind.Undefined);

    /// <summary>
    /// Creates a null observation value.
    /// </summary>
    public static ObservationValue Null => new(ObservationValueKind.Null);

    /// <summary>Gets the shared immutable empty object value.</summary>
    public static ObservationValue EmptyObject => new(ObservationValueKind.Object, fields: EmptyObjectValues);

    /// <summary>
    /// Creates an Int64 observation value.
    /// </summary>
    public static ObservationValue FromInt64(long value) => new(ObservationValueKind.Int64, int64: value);

    /// <summary>
    /// Creates a Double observation value.
    /// </summary>
    public static ObservationValue FromDouble(double value) => new(ObservationValueKind.Double, d: value);

    /// <summary>
    /// Creates a Boolean observation value.
    /// </summary>
    public static ObservationValue FromBool(bool value) => new(ObservationValueKind.Bool, b: value);

    /// <summary>
    /// Creates a String observation value, or <see cref="Null"/> when <paramref name="value"/> is null.
    /// </summary>
    public static ObservationValue FromString(string? value) => value is null ? Null : new(ObservationValueKind.String, s: value);

    /// <summary>
    /// Creates a DateTimeOffset observation value, stored in round-trip string form.
    /// </summary>
    public static ObservationValue FromDateTimeOffset(DateTimeOffset value)
        => new(ObservationValueKind.DateTimeOffset, s: value.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>
    /// Creates a DateOnly observation value, stored in round-trip string form.
    /// </summary>
    public static ObservationValue FromDateOnly(DateOnly value)
        => new(ObservationValueKind.DateOnly, s: value.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>
    /// Creates a TimeOnly observation value, stored in round-trip string form.
    /// </summary>
    public static ObservationValue FromTimeOnly(TimeOnly value)
        => new(ObservationValueKind.TimeOnly, s: value.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>
    /// Creates a TimeSpan observation value, stored in constant string form.
    /// </summary>
    public static ObservationValue FromTimeSpan(TimeSpan value)
        => new(ObservationValueKind.TimeSpan, s: value.ToString("c", CultureInfo.InvariantCulture));

    /// <summary>
    /// Creates a bytes observation value and copies the source buffer.
    /// </summary>
    /// <param name="value">Caller-owned bytes to snapshot.</param>
    /// <returns>A bytes observation value backed by an owned snapshot of <paramref name="value"/>.</returns>
    public static ObservationValue FromBytes(ReadOnlyMemory<byte> value) =>
        new(ObservationValueKind.Bytes, bytes: value);

    internal static ObservationValue FromOwnedBytes(byte[] value) => new(value);

    /// <summary>
    /// Creates an object observation value, snapshotting mutable properties when necessary.
    /// </summary>
    /// <param name="values">
    /// Properties that may be retained when they use built-in immutable storage with ordinal key semantics;
    /// otherwise caller-owned properties to snapshot.
    /// </param>
    /// <returns>An object observation value backed by ordinal, immutable or read-only property storage.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
    public static ObservationValue FromObject(IReadOnlyDictionary<string, ObservationValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new(ObservationValueKind.Object, fields: values);
    }

    internal static ObservationValue FromOwnedObject(Dictionary<string, ObservationValue> values) => new(values);

    // A complete row uses the otherwise inactive scalar payload for its slot offset.
    // The writer transfers each range once and may continue filling later ranges.
    internal sealed class OrdinalPage(Observation.CompleteProjectionAdmission admission, ObservationValue[] slots)
    {
        internal ObservationValue Admit(int offset)
        {
            admission.ValidateRow(slots, offset);
            return new(this, offset);
        }

        internal bool TryRead(int offset, string name, out ObservationValue value)
        {
            value = admission.Layout.TryGetOrdinal(name, out var ordinal) ? slots[offset + ordinal] : default;
            return value.Kind != ObservationValueKind.Undefined;
        }

        internal OrdinalObservationFields View(int offset) => new(admission.Layout,
            ImmutableCollectionsMarshal.AsImmutableArray(slots), admission.Layout.Count, offset);
    }

    // Append-only page for validated string, Int32 and null values. Row handles never
    // expose storage, and the general evaluator can request a full row on demand.
    internal sealed class ScalarPage(ObservationLayout layout, int capacity)
    {
        readonly string?[] text = new string?[capacity * layout.Count];
        int?[]? numbers;
        int next;

        internal bool Full => next == text.Length;
        internal int Width => layout.Count;
        internal bool TryOrdinal(string field, out int ordinal) => layout.TryGetOrdinal(field, out ordinal);

        internal (string Id, ObservationValue Value) Row(int position, int identity)
        {
            var offset = position * layout.Count;
            return (text[offset + identity]!, new(this, offset));
        }

        internal ObservationValue Append(ReadOnlySpan<ObservationValue> row)
        {
            if (Full || row.Length != layout.Count) throw new InvalidOperationException("Invalid page range.");
            var offset = next;
            foreach (var value in row)
            {
                switch (value.Kind)
                {
                    case ObservationValueKind.String: text[next] = value.String; break;
                    case ObservationValueKind.Int64: (numbers ??= new int?[text.Length])[next] = value.GetInt32(); break;
                    case ObservationValueKind.Null: break;
                    default: throw new InvalidOperationException("Unexpected scalar type.");
                }
                next++;
            }
            return new(this, offset);
        }

        internal ObservationLayout Layout => layout;
        internal ObservationValue Read(int i) => numbers?[i] is int n ? FromInt64(n) : FromString(text[i]);

        internal bool TryRead(int offset, string name, out ObservationValue value)
        {
            value = layout.TryGetOrdinal(name, out var ordinal) ? Read(offset + ordinal) : default;
            return value.Kind != ObservationValueKind.Undefined;
        }

        internal OrdinalObservationFields View(int offset)
        {
            var fields = new ObservationValue[layout.Count];
            for (var i = 0; i < fields.Length; i++) fields[i] = Read(offset + i);
            return new(layout, ImmutableCollectionsMarshal.AsImmutableArray(fields), fields.Length, 0);
        }
    }

    // Ordinals are valid only for the layout that admitted this snapshot.
    internal bool TryReadSnapshot(ObservationLayout layout, int ordinal, string name, out ObservationValue value)
    {
        if (reference is ScalarPage page && ReferenceEquals(page.Layout, layout) && (uint)ordinal < (uint)layout.Count)
        {
            value = page.Read((int)scalar.Int64 + ordinal);
            return true;
        }
        return TryGetProperty(name, out value);
    }

    internal ScalarPage? PageAt(int position) =>
        reference is ScalarPage page && scalar.Int64 == (long)position * page.Width ? page : null;

    ObservationValue(ScalarPage page, int offset)
    {
        Kind = ObservationValueKind.Object;
        scalar = new((long)offset);
        reference = page;
    }

    ObservationValue(OrdinalPage page, int offset)
    {
        Kind = ObservationValueKind.Object;
        scalar = new((long)offset);
        reference = page;
    }

    internal static ObservationValue FromOrdinalFields(OrdinalObservationFields fields) => new(fields);

    ObservationValue(OrdinalObservationFields fields)
    {
        Kind = ObservationValueKind.Object;
        scalar = default;
        reference = fields;
    }

    /// <summary>
    /// Creates an array observation value and copies the provided items.
    /// </summary>
    /// <param name="values">Caller-owned array items to snapshot.</param>
    /// <returns>An array observation value backed by an owned snapshot of <paramref name="values"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
    public static ObservationValue FromArray(ObservationValue[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new(ObservationValueKind.Array, array: values);
    }

    /// <summary>
    /// Creates an array observation value backed directly by immutable item storage.
    /// </summary>
    /// <param name="values">Immutable array items whose backing storage is retained without copying.</param>
    /// <returns>An array observation value backed by <paramref name="values"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="values"/> is the default immutable array.</exception>
    /// <remarks>
    /// Unlike <see cref="FromArray(ObservationValue[])"/>, this factory does not copy the supplied storage because
    /// <see cref="ImmutableArray{T}"/> carries an immutable ownership contract. Callers must not mutate its backing
    /// storage through unsafe or interop APIs after construction.
    /// </remarks>
    public static ObservationValue FromImmutableArray(ImmutableArray<ObservationValue> values)
    {
        if (values.IsDefault)
            throw new ArgumentException("Observation array items must be initialized.", nameof(values));

        return new(values);
    }

    /// <summary>
    /// Converts a <see cref="JsonElement"/> into an <see cref="ObservationValue"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Unsupported JsonValueKind.</exception>
    public static ObservationValue FromJsonElement(JsonElement element)
    {
        if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)
            || System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(element).Length < 1024)
            return FromJsonElement(element, null);
        using var names = new ObservationJsonPropertyNames();
        return FromJsonElement(element, names);
    }

    // Scalars and small payloads bypass table preparation; recursive calls share the root decision.
    internal static ObservationValue FromStrictJsonElement(JsonElement element) => FromJsonElement(element, null, rejectDuplicates: true);

    internal static ObservationValue FromJsonElement(JsonElement element, ObservationJsonPropertyNames? names, bool rejectDuplicates = false) => element.ValueKind switch
    {
        JsonValueKind.Undefined => Undefined,
        JsonValueKind.Null => Null,
        JsonValueKind.True => FromBool(true),
        JsonValueKind.False => FromBool(false),
        JsonValueKind.String => FromString(names?.GetString(element) ?? element.GetString()),
        JsonValueKind.Number when element.TryGetInt64(out var int64) => FromInt64(int64),
        JsonValueKind.Number when TryParseExactJsonDecimal(element.GetRawText(), out var dec) => FromDecimal(dec),
        JsonValueKind.Number when element.TryGetDouble(out var dbl) => FromDouble(dbl),
        JsonValueKind.Number => FromDouble(double.Parse(element.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture)),
        JsonValueKind.Object => ReadObject(element, names, rejectDuplicates),
        JsonValueKind.Array => FromImmutableArray(ReadArray(element, names, rejectDuplicates)),
        _ => throw new InvalidOperationException($"Unsupported JsonValueKind '{element.ValueKind}'.")
    };

    /// <summary>
    /// Converts a <see cref="JsonNode"/> into an <see cref="ObservationValue"/>.
    /// </summary>
    /// <param name="node"></param>
    /// <returns></returns>
    /// <exception cref="NotSupportedException">Unknown JsonNode type.</exception>
    public static ObservationValue FromJsonNode(JsonNode? node)
    {
        if (node is null)
            return Null;

        if (node is JsonValue value)
        {
            if (value.TryGetValue<JsonElement>(out var element))
                return FromJsonElement(element);

            if (value.TryGetValue<bool>(out var boolean))
                return FromBool(boolean);

            if (value.TryGetValue<long>(out var int64))
                return FromInt64(int64);

            if (value.TryGetValue<decimal>(out var dec))
                return FromDecimal(dec);

            if (value.TryGetValue<double>(out var dbl))
                return FromDouble(dbl);

            if (value.TryGetValue<string>(out var text))
                return FromString(text);
        }

        return node switch
        {
            JsonObject obj => FromObject(ReadJsonObject(obj)),
            JsonArray arr => FromImmutableArray(ReadJsonArray(arr)),
            _ => throw new NotSupportedException($"Unknown JsonNode type '{node.GetType().Name}'.")
        };

        static IImmutableDictionary<string, ObservationValue> ReadJsonObject(JsonObject obj)
        {
            var values = ImmutableSortedDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
            foreach (var (key, value) in obj)
                values[key] = FromJsonNode(value);
            return values.ToImmutable();
        }

        static ImmutableArray<ObservationValue> ReadJsonArray(JsonArray arr)
        {
            var values = ImmutableArray.CreateBuilder<ObservationValue>(arr.Count);
            foreach (var item in arr)
                values.Add(FromJsonNode(item));
            return values.MoveToImmutable();
        }
    }

    /// <summary>
    /// Converts an arbitrary CLR value into an <see cref="ObservationValue"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="float"/> values use their shortest round-trip single-precision decimal representation so their
    /// projection agrees with the portable Decimal contract inferred for the CLR type. <see cref="double"/> values
    /// retain the Double observation kind, while <see cref="decimal"/> values retain the Decimal kind.
    /// Explicit deeply immutable declared JSON values reuse prepared storage by exact object identity and
    /// declared type. Different document envelopes can share the same immutable payload; contextual
    /// validation and external admission remain the consumer's responsibility.
    /// </remarks>
    /// <param name="value">CLR value to project, or <see langword="null"/> for an explicit null observation.</param>
    /// <returns>The recursively projected portable observation value.</returns>
    /// <exception cref="NotSupportedException"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    /// <exception cref="JsonException">Declared JSON conversion produces malformed JSON, including duplicate object properties.</exception>
    public static ObservationValue FromObject(object? value)
    {
        ProjectionPath path = default;
        return FromObjectCore(value, ref path);
    }

    static ObservationValue FromObjectCore(object? value, ref ProjectionPath path)
    {
        switch (value)
        {
            case null: return Null;
            case ObservationValue observed: return observed;
            case IImmutableObservationProjection immutable when PortableJsonValueAttribute.TryGetKind(immutable.GetType(), out _):
                return PreparedDeclaredObservationProjection.Project(immutable, immutable.GetType());
            case JsonElement element: return FromJsonElement(element);
            case JsonDocument document: return FromJsonElement(document.RootElement);
            case JsonNode node: return FromJsonNode(node);
            case IReadOnlyDictionary<string, ObservationValue> objectValue: return FromObject(objectValue);
        }

        if (TryProjectJsonConvertedValue(value, out var jsonConverted))
            return jsonConverted;

        if (TryProjectKnownScalar(value, out var scalar))
            return scalar;

        return value switch
        {
            IDictionary dictionary => FromDictionary(dictionary, ref path),
            IEnumerable enumerable and not string => FromEnumerable(enumerable, ref path),
            _ => FromClrObjectProperties(value, ref path)
        };
    }

    /// <summary>
    /// Projects a CLR input object into an object-shaped observation value keyed by CLR property name.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public static ObservationValue FromClrPropertyBag(object? value, JsonSerializerOptions? options = null)
    {
        ProjectionPath path = default;
        if (value is null)
            return FromObject(EmptyObjectValues);

        if (value is ObservationValue observationValue)
        {
            return observationValue.Kind switch
            {
                ObservationValueKind.Undefined or ObservationValueKind.Null => FromObject(EmptyObjectValues),
                ObservationValueKind.Object when observationValue.Fields is not null => FromObject(observationValue.Fields),
                ObservationValueKind.Object => FromObject(EmptyObjectValues),
                _ => throw new InvalidOperationException($"CLR input kind '{observationValue.Kind}' cannot be projected as an object property bag.")
            };
        }

        var observed = value is IDictionary dictionary
            ? FromDictionary(dictionary, ref path)
            : FromClrObjectProperties(value, ref path);

        if (observed.Kind == ObservationValueKind.Object && observed.Fields is not null)
            return observed;

        throw new InvalidOperationException($"CLR input type '{value.GetType().FullName}' cannot be projected as an object property bag.");
    }

    /// <summary>
    /// Projects a known non-primitive CLR object into field values keyed by canonical field names.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public static IReadOnlyDictionary<string, ObservationValue> ToFieldDictionary(object value, JsonSerializerOptions? options = null)
    {
        var observed = value is ObservationValue observationValue ? observationValue : FromClrPropertyBag(value, options);
        if (observed.Kind != ObservationValueKind.Object || observed.Fields is null)
            throw new InvalidOperationException($"Value of CLR type '{value.GetType().FullName}' did not project to an object-shaped observation value.");

        return observed.Fields;
    }

    static PropertyInfo[] GetReadableProperties(Type type) => ShapeTypeInspector.GetReadableProperties(type);

    static bool TryProjectKnownScalar(object value, out ObservationValue observed)
    {
        switch (value)
        {
            case byte[] bytes:
                observed = FromBytes(bytes);
                return true;
            case ReadOnlyMemory<byte> bytes:
                observed = FromBytes(bytes);
                return true;
            case Memory<byte> bytes:
                observed = FromBytes(bytes);
                return true;
            case ArraySegment<byte> bytes:
                observed = FromBytes(bytes.AsMemory());
                return true;
            case bool boolean:
                observed = FromBool(boolean);
                return true;
            case byte b:
                observed = FromInt64(b);
                return true;
            case sbyte b:
                observed = FromInt64(b);
                return true;
            case short i:
                observed = FromInt64(i);
                return true;
            case ushort i:
                observed = FromInt64(i);
                return true;
            case int i:
                observed = FromInt64(i);
                return true;
            case uint i:
                observed = FromInt64(i);
                return true;
            case long i:
                observed = FromInt64(i);
                return true;
            case ulong i when i <= long.MaxValue:
                observed = FromInt64((long)i);
                return true;
            case ulong i:
                observed = FromDouble(i);
                return true;
            case float f:
                observed = FromSingle(f);
                return true;
            case double d:
                observed = FromDouble(d);
                return true;
            case decimal d:
                observed = FromDecimal(d);
                return true;
            case char ch:
                observed = FromString(ch.ToString());
                return true;
            case string s:
                observed = FromString(s);
                return true;
            case Guid guid:
                observed = FromString(guid.ToString());
                return true;
            case DateTime dateTime:
                observed = FromString(dateTime.ToString("O", CultureInfo.InvariantCulture));
                return true;
            case DateTimeOffset dateTimeOffset:
                observed = FromDateTimeOffset(dateTimeOffset);
                return true;
            case DateOnly dateOnly:
                observed = FromDateOnly(dateOnly);
                return true;
            case TimeOnly timeOnly:
                observed = FromTimeOnly(timeOnly);
                return true;
            case TimeSpan timeSpan:
                observed = FromTimeSpan(timeSpan);
                return true;
            case Uri uri:
                observed = FromString(uri.ToString());
                return true;
            case Enum @enum:
                observed = FromString(@enum.ToString());
                return true;
        }

        observed = default;
        return false;
    }

    static ObservationValue FromSingle(float value)
    {
        // Preserve the float's own shortest round-trip value. Widening first would expose binary noise that can
        // contradict the Decimal contract authored for the same CLR type.
        if (float.IsFinite(value)
            && decimal.TryParse(
                value.ToString("R", CultureInfo.InvariantCulture),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var canonical))
        {
            return FromDecimal(canonical);
        }

        return FromDouble(value);
    }

    // Reflection facts only; every projected value is still converted per call.
    static readonly WeakPreparationCache<Type, bool> DeclaredJsonConversionByType = new();

    static bool UsesDeclaredJsonConversion(Type type) =>
        DeclaredJsonConversionByType.Get(type, static owner =>
            owner.GetCustomAttribute<JsonConverterAttribute>(inherit: true) is not null
            || PortableJsonValueAttribute.TryGetKind(owner, out _));

    static bool TryProjectJsonConvertedValue(object value, out ObservationValue observed)
    {
        var type = value.GetType();
        if (!UsesDeclaredJsonConversion(type))
        {
            observed = default;
            return false;
        }

        observed = ProjectDeclaredJsonValue(value, type);
        return true;
    }

    static ObservationValue FromDictionary(IDictionary dictionary, ref ProjectionPath path)
    {
        var entered = path.Enter(dictionary);
        try
        {
            if (dictionary.Count == 0)
                return FromObject(EmptyObjectValues);

            var values = ImmutableSortedDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dictionary)
            {
                if (!TryProjectDictionaryKey(entry.Key, out var key))
                    throw new InvalidOperationException("CLR input dictionary keys must be strings.");
                values[key] = FromObjectCore(entry.Value, ref path);
            }

            return FromObject(values.ToImmutable());
        }
        finally
        {
            if (entered)
                path.Exit(dictionary);
        }
    }

    static bool TryProjectDictionaryKey(object? value, out string key)
    {
        switch (value)
        {
            case string text:
                key = text;
                return true;
            case null:
                key = "";
                return false;
        }

        var type = value.GetType();
        if (type.GetCustomAttribute<JsonConverterAttribute>(inherit: true) is not null)
        {
            var projected = ProjectDeclaredJsonValue(value, type);
            if (projected.Kind == ObservationValueKind.String && projected.String is { } converted && !string.IsNullOrWhiteSpace(converted))
            {
                key = converted;
                return true;
            }
        }

        key = "";
        return false;
    }

    static ObservationValue FromEnumerable(IEnumerable enumerable, ref ProjectionPath path)
    {
        var entered = path.Enter(enumerable);
        try
        {
            var capacity = enumerable is ICollection collection ? collection.Count : 0;
            var values = ImmutableArray.CreateBuilder<ObservationValue>(capacity);
            foreach (var item in enumerable)
                values.Add(FromObjectCore(item, ref path));

            var immutableValues = values.Count == values.Capacity
                ? values.MoveToImmutable()
                : values.ToImmutable();
            return FromImmutableArray(immutableValues);
        }
        finally
        {
            if (entered)
                path.Exit(enumerable);
        }
    }

    static ObservationValue FromClrObjectProperties(object value, ref ProjectionPath path)
    {
        var entered = path.Enter(value);
        try
        {
            var properties = GetProjectionProperties(value.GetType());
            if (properties.Length == 0)
                return FromObject(EmptyObjectValues);

            if (properties.Length <= SmallObservationFields.ProjectionLimit)
            {
                // Read every getter in source order, even when JSON aliases collide.
                // As with the sorted builder below, the last property wins.
                var fields = new KeyValuePair<string, ObservationValue>[properties.Length];
                var count = 0;
                foreach (var property in properties)
                {
                    var index = SmallObservationFields.FindSlot(fields.AsSpan(0, count), property.Name);
                    fields[index] = new(property.Name, FromPropertyValue(value, property, ref path));
                    if (index == count) count++;
                }
                return FromObject(SmallObservationFields.FromOwnedProperties(fields, count));
            }

            var values = ImmutableSortedDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
            foreach (var property in properties)
                values[property.Name] = FromPropertyValue(value, property, ref path);

            return values.Count == 0
                ? FromObject(EmptyObjectValues)
                : FromObject(values.ToImmutable());
        }
        finally
        {
            if (entered)
                path.Exit(value);
        }
    }

    static ObservationValue FromPropertyValue(object source, ClrProjectionProperty property, ref ProjectionPath path)
    {
        var value = property.Property.GetValue(source);
        if (value is null)
            return Null;

        if (property.UseDeclaredJson)
            return ProjectDeclaredJsonValue(value, property.Property.PropertyType);

        return FromObjectCore(value, ref path);
    }

    static ObservationValue ProjectDeclaredJsonValue(object value, Type declaredType)
    {
        if (value is IImmutableObservationProjection && !value.GetType().IsValueType)
            return PreparedDeclaredObservationProjection.Project(value, declaredType);
        using var document = JsonSerializer.SerializeToDocument(value, declaredType, DeclaredJsonOptions.Value);
        // The declared serializer rejects duplicate properties while parsing converter output.
        // Public token projection keeps its established last-property-wins behavior.
        return FromJsonElement(document.RootElement);
    }

    static bool ShouldProjectWithDeclaredJsonType(Type type)
    {
        if (type.GetCustomAttribute<JsonConverterAttribute>(inherit: true) is not null
            || type.GetCustomAttribute<JsonPolymorphicAttribute>(inherit: true) is not null
            || PortableJsonValueAttribute.TryGetKind(type, out _))
        {
            return true;
        }

        return TryGetSequenceElementType(type, out var elementType)
               && (elementType.GetCustomAttribute<JsonConverterAttribute>(inherit: true) is not null
                   || elementType.GetCustomAttribute<JsonPolymorphicAttribute>(inherit: true) is not null
                   || PortableJsonValueAttribute.TryGetKind(elementType, out _));
    }

    static bool TryGetSequenceElementType(Type type, out Type elementType)
    {
        if (type == typeof(string))
        {
            elementType = typeof(void);
            return false;
        }

        if (type.IsArray)
        {
            elementType = type.GetElementType() ?? typeof(void);
            return elementType != typeof(void);
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        var interfaces = type.GetInterfaces();
        for (var i = 0; i < interfaces.Length; i++)
        {
            var candidate = interfaces[i];
            if (!candidate.IsGenericType || candidate.GetGenericTypeDefinition() != typeof(IEnumerable<>))
                continue;

            elementType = candidate.GetGenericArguments()[0];
            return true;
        }

        elementType = typeof(void);
        return false;
    }

    static bool ShouldIgnoreProperty(PropertyInfo property)
        => property.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is not null;

    static string ResolvePropertyName(PropertyInfo property)
        => property.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true)?.Name
           ?? property.Name;

    // Track only active reference ancestors. Flat objects and their immediate
    // children need no heap storage. Deeper paths share a set for this traversal.
    ref struct ProjectionPath
    {
        object? root;
        object? child;
        HashSet<object>? deeper;

        internal bool Enter(object value)
        {
            if (!value.GetType().IsClass)
                return false;

            if (ReferenceEquals(root, value) || ReferenceEquals(child, value))
                ThrowCycle();

            if (root is null)
                root = value;
            else if (child is null)
                child = value;
            else if (!(deeper ??= new(ReferenceEqualityComparer.Instance)).Add(value))
                ThrowCycle();
            return true;
        }

        internal void Exit(object value)
        {
            if (ReferenceEquals(child, value))
                child = null;
            else if (ReferenceEquals(root, value))
                root = null;
            else
                deeper!.Remove(value);
        }

        static void ThrowCycle() =>
            throw new InvalidOperationException("Cyclic CLR object graphs are not supported by ObservationValue projection.");
    }

    /// <summary>
    /// Attempts to read the value as <see cref="long"/>.
    /// </summary>
    public bool TryGetInt64(out long value)
    {
        switch (Kind)
        {
            case ObservationValueKind.Int64:
                value = Int64;
                return true;
            case ObservationValueKind.Decimal when Decimal is >= long.MinValue and <= long.MaxValue:
            {
                var truncated = decimal.Truncate(Decimal);
                if (truncated == Decimal)
                {
                    value = (long)truncated;
                    return true;
                }

                break;
            }
            case ObservationValueKind.Double
                when Math.TryGetCanonicalDecimalFromDouble(Double, out var canonical)
                     && canonical is >= long.MinValue and <= long.MaxValue:
            {
                var truncated = decimal.Truncate(canonical);
                if (truncated == canonical)
                {
                    value = (long)truncated;
                    return true;
                }

                break;
            }
            case ObservationValueKind.String when long.TryParse(String, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="long"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public long GetInt64()
    {
        if (!TryGetInt64(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Int64.");
        return value;
    }

    /// <summary>
    /// Attempts to read the value as <see cref="int"/>.
    /// </summary>
    public bool TryGetInt32(out int value)
    {
        if (TryGetInt64(out var int64) && int64 >= int.MinValue && int64 <= int.MaxValue)
        {
            value = (int)int64;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="int"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public int GetInt32()
    {
        if (!TryGetInt32(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Int32.");
        return value;
    }

    /// <summary>
    /// Attempts to read the value as <see cref="double"/>.
    /// </summary>
    public bool TryGetDouble(out double value)
    {
        switch (Kind)
        {
            case ObservationValueKind.Int64:
                value = Int64;
                return true;
            case ObservationValueKind.Double:
                value = Double;
                return true;
            case ObservationValueKind.Decimal:
                value = (double)Decimal;
                return true;
            case ObservationValueKind.String when double.TryParse(String, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="double"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public double GetDouble()
    {
        if (!TryGetDouble(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Double.");
        return value;
    }

    /// <summary>
    /// Attempts to recover the canonical base-10 value used to compare and persist numeric values.
    /// </summary>
    /// <param name="value">
    /// The exact canonical decimal when this value is an Int64, Decimal, or a Double whose shortest
    /// round-trip JSON representation is exactly representable by <see cref="decimal"/>; otherwise zero.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when this numeric value has an exact canonical decimal representation;
    /// otherwise <see langword="false"/>.
    /// </returns>
    public bool TryGetCanonicalNumericDecimal(out decimal value)
    {
        switch (Kind)
        {
            case ObservationValueKind.Int64:
                value = Int64;
                return true;
            case ObservationValueKind.Decimal:
                value = Decimal;
                return true;
            case ObservationValueKind.Double:
                return Math.TryGetCanonicalDecimalFromDouble(Double, out value);
            default:
                value = default;
                return false;
        }
    }

    /// <summary>
    /// Attempts to read the value as <see cref="decimal"/>.
    /// </summary>
    /// <param name="value">
    /// The exact canonical numeric value, or an invariant-culture decimal parsed from a string value.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the value has an exact decimal representation or contains a valid
    /// invariant-culture decimal string; otherwise <see langword="false"/>.
    /// </returns>
    /// <remarks>The string coercion retains BCL NumberStyles.Float syntax and rounding behavior.
    /// Use <see cref="TryParseExactDecimal"/> when text must be representable without precision loss.</remarks>
    public bool TryGetDecimal(out decimal value)
    {
        if (TryGetCanonicalNumericDecimal(out value))
            return true;

        if (Kind == ObservationValueKind.String
            && decimal.TryParse(
                String,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value))
        {
            return true;
        }

        value = 0m;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="decimal"/>.
    /// </summary>
    /// <returns>The decimal value.</returns>
    /// <exception cref="InvalidOperationException"></exception>
    public decimal GetDecimal()
    {
        if (!TryGetDecimal(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Decimal.");
        return value;
    }

    /// <summary>
    /// Attempts to read the value as <see cref="bool"/>.
    /// </summary>
    /// <param name="value">The parsed boolean value when conversion succeeds; otherwise false.</param>
    /// <returns><c>true</c> when conversion succeeds; otherwise <c>false</c>.</returns>
    public bool TryGetBoolean(out bool value)
    {
        switch (Kind)
        {
            case ObservationValueKind.Bool:
                value = Bool;
                return true;
            case ObservationValueKind.String when bool.TryParse(String, out var parsed):
                value = parsed;
                return true;
        }

        value = false;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="bool"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public bool GetBoolean()
    {
        if (!TryGetBoolean(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Boolean.");
        return value;
    }

    /// <summary>
    /// Reads the value as <see cref="string"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value kind cannot be read as a string.</exception>
    public string? GetString()
    {
        return Kind switch
        {
            ObservationValueKind.String => String,
            ObservationValueKind.DateTimeOffset => String,
            ObservationValueKind.DateOnly => String,
            ObservationValueKind.TimeOnly => String,
            ObservationValueKind.TimeSpan => String,
            ObservationValueKind.Null => null,
            _ => throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as String.")
        };
    }

    /// <summary>
    /// Attempts to read the value as a string.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException">The value kind cannot be read as a string, or the string is null.</exception>
    public string GetRequiredString() => GetString() ?? throw new InvalidOperationException("The string value is null.");

    /// <summary>
    /// Attempts to read the value as <see cref="DateTimeOffset"/>.
    /// </summary>
    public bool TryGetDateTimeOffset(out DateTimeOffset value)
    {
        if (Kind == ObservationValueKind.DateTimeOffset
            && TryParseDateTimeOffset(String, exact: true, out value))
        {
            return true;
        }

        if (Kind == ObservationValueKind.String
            && TryParseDateTimeOffset(String, exact: false, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Attempts to read the value as an absolute instant.
    /// </summary>
    /// <param name="value">The parsed instant, including its declared offset, when conversion succeeds; otherwise default.</param>
    /// <returns>
    /// <see langword="true"/> for a valid dedicated <see cref="ObservationValueKind.DateTimeOffset"/> value,
    /// or for a parseable string whose time is followed by an explicit <c>Z</c>, <c>z</c>, or numeric offset;
    /// otherwise <see langword="false"/>. In particular, offset-less civil date-time strings are not instants.
    /// </returns>
    public bool TryGetInstant(out DateTimeOffset value)
    {
        if (Kind == ObservationValueKind.DateTimeOffset)
            return TryParseDateTimeOffset(String, exact: true, out value);

        if (Kind == ObservationValueKind.String
            && HasExplicitDateTimeOffset(String)
            && TryParseDateTimeOffset(String, exact: false, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="DateTimeOffset"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public DateTimeOffset GetDateTimeOffset()
    {
        if (!TryGetDateTimeOffset(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as DateTimeOffset.");
        return value;
    }

    /// <summary>
    /// Attempts to read the value as <see cref="DateOnly"/>.
    /// </summary>
    public bool TryGetDateOnly(out DateOnly value)
    {
        if (Kind == ObservationValueKind.DateOnly
            && TryParseDateOnly(String, exact: true, out value))
        {
            return true;
        }

        if (Kind == ObservationValueKind.String
            && TryParseDateOnly(String, exact: false, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="DateOnly"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public DateOnly GetDateOnly()
    {
        if (!TryGetDateOnly(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as DateOnly.");
        return value;
    }

    /// <summary>
    /// Attempts to read the value as <see cref="TimeOnly"/>.
    /// </summary>
    public bool TryGetTimeOnly(out TimeOnly value)
    {
        if (Kind == ObservationValueKind.TimeOnly
            && TryParseTimeOnly(String, exact: true, out value))
        {
            return true;
        }

        if (Kind == ObservationValueKind.String
            && TryParseTimeOnly(String, exact: false, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="TimeOnly"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public TimeOnly GetTimeOnly()
    {
        if (!TryGetTimeOnly(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as TimeOnly.");
        return value;
    }

    /// <summary>
    /// Attempts to read the value as <see cref="TimeSpan"/>.
    /// </summary>
    public bool TryGetTimeSpan(out TimeSpan value)
    {
        if (Kind == ObservationValueKind.TimeSpan
            && TryParseTimeSpan(String, exact: true, out value))
        {
            return true;
        }

        if (Kind == ObservationValueKind.String
            && TryParseTimeSpan(String, exact: false, out value))
        {
            return true;
        }

        value = TimeSpan.Zero;
        return false;
    }

    /// <summary>
    /// Reads the value as <see cref="TimeSpan"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public TimeSpan GetTimeSpan()
    {
        if (!TryGetTimeSpan(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as TimeSpan.");
        return value;
    }

    /// <summary>
    /// Converts a scalar value to its string representation.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public string? ToScalarString(
        IFormatProvider? formatProvider = null,
        ObservationBytesJsonEncoding bytesEncoding = ObservationBytesJsonEncoding.Throw
        )
    {
        formatProvider ??= CultureInfo.InvariantCulture;
        return Kind switch
        {
            ObservationValueKind.Undefined => null,
            ObservationValueKind.Null => null,
            ObservationValueKind.String => String,
            ObservationValueKind.DateTimeOffset => String,
            ObservationValueKind.DateOnly => String,
            ObservationValueKind.TimeOnly => String,
            ObservationValueKind.TimeSpan => String,
            ObservationValueKind.Int64 => Int64.ToString(formatProvider),
            ObservationValueKind.Double => Double.ToString(formatProvider),
            ObservationValueKind.Decimal => Decimal.ToString(formatProvider),
            ObservationValueKind.Bool => Bool ? "true" : "false",
            ObservationValueKind.Bytes => bytesEncoding switch
            {
                ObservationBytesJsonEncoding.Throw => throw new InvalidOperationException(
                    "ObservationValue bytes cannot be converted to scalar string with the current policy."),
                ObservationBytesJsonEncoding.Base64String => Convert.ToBase64String(Bytes.Span),
                _ => throw new InvalidOperationException($"Unknown bytes JSON encoding '{bytesEncoding}'.")
            },
            _ => throw new InvalidOperationException($"Value kind '{Kind}' cannot be interpreted as a scalar string.")
        };
    }

    /// <summary>
    /// Attempts to read the value as bytes.
    /// </summary>
    /// <param name="value">The bytes when the value kind is <see cref="ObservationValueKind.Bytes"/>; otherwise default.</param>
    /// <returns><c>true</c> when the value is bytes; otherwise <c>false</c>.</returns>
    public bool TryGetBytes(out ReadOnlyMemory<byte> value)
    {
        if (Kind == ObservationValueKind.Bytes)
        {
            value = Bytes;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Reads the value as bytes.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public ReadOnlyMemory<byte> GetBytes()
    {
        if (!TryGetBytes(out var value))
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Bytes.");
        return value;
    }

    /// <summary>
    /// Attempts to get an object property value.
    /// </summary>
    /// <param name="propertyName">The property name to read.</param>
    /// <param name="value">The property value when found; otherwise default.</param>
    /// <returns>
    /// <c>true</c> when this value is an object containing the ordinally matched
    /// <paramref name="propertyName"/>; otherwise <c>false</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="propertyName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="propertyName"/> is empty or white space.</exception>
    public bool TryGetProperty(string propertyName, out ObservationValue value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        if (reference is OrdinalPage page)
            return page.TryRead((int)scalar.Int64, propertyName, out value);
        if (reference is ScalarPage compact)
            return compact.TryRead((int)scalar.Int64, propertyName, out value);
        if (reference is not IReadOnlyDictionary<string, ObservationValue> fields)
        {
            value = default;
            return false;
        }

        return fields.TryGetValue(propertyName, out value);
    }

    /// <summary>
    /// Gets an object property value.
    /// </summary>
    /// <exception cref="ArgumentException"></exception>
    /// <exception cref="KeyNotFoundException"></exception>
    public ObservationValue GetProperty(string propertyName)
    {
        if (!TryGetProperty(propertyName, out var value))
            throw new KeyNotFoundException($"Object value does not contain property '{propertyName}'.");
        return value;
    }

    /// <summary>
    /// Gets the length of an array value.
    /// </summary>
    /// <returns>The number of retained array items.</returns>
    /// <exception cref="InvalidOperationException">
    /// This value is not an array or does not retain an array payload.
    /// </exception>
    public int GetArrayLength()
    {
        if (Kind != ObservationValueKind.Array)
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Array.");

        return reference is ChildSequence<ObservationValue> items ? items.Length : Array.Length;
    }

    /// <summary>
    /// Gets the immutable retained array items without copying.
    /// </summary>
    /// <returns>The immutable retained array payload.</returns>
    /// <exception cref="InvalidOperationException">
    /// This value is not an array or does not retain an array payload.
    /// </exception>
    public ImmutableArray<ObservationValue> EnumerateArray()
    {
        if (Kind != ObservationValueKind.Array || Array.IsDefault)
            throw new InvalidOperationException($"Value kind '{Kind}' cannot be read as Array.");

        return Array;
    }

    /// <summary>
    /// Deserializes this value into a CLR type using JSON conversion.
    /// </summary>
    /// <param name="options">CLR deserialization options; observation JSON encoding retains its plain-value contract.</param>
    /// <param name="bytesEncoding">Encoding for binary values, including nested values.</param>
    /// <returns>The typed value, owning any retained JSON storage after temporary pooled bytes are returned.</returns>
    /// <remarks>
    /// Explicit <see cref="IImmutableObservationProjection"/> results may be shared for this exact immutable
    /// object payload and frozen serializer profile. Other CLR results remain independent on every call.
    /// Reuse conveys no contextual validation or admission evidence.
    /// </remarks>
    /// <exception cref="JsonException">JSON cannot be converted to the requested CLR contract.</exception>
    /// <exception cref="NotSupportedException">The requested CLR contract is unsupported by its serializer.</exception>
    /// <exception cref="InvalidOperationException">A value has no JSON representation under the selected binary encoding.</exception>
    public T? Deserialize<T>(JsonSerializerOptions? options = null, ObservationBytesJsonEncoding bytesEncoding = ObservationBytesJsonEncoding.Throw)
    {
        if (Kind == ObservationValueKind.Object && Fields is { Count: > 0 } && typeof(IImmutableObservationProjection).IsAssignableFrom(typeof(T))
            && (options is null || options.IsReadOnly))
            return ImmutableObservationProjectionCache.Read<T>(this, options, bytesEncoding);
        return DeserializeIndependent<T>(options, bytesEncoding);
    }

    internal T? DeserializeIndependent<T>(JsonSerializerOptions? options, ObservationBytesJsonEncoding bytesEncoding = ObservationBytesJsonEncoding.Throw)
    {
        using var scratch = DecodeScratch.Rent();
        WriteTo(scratch.Writer, bytesEncoding);
        scratch.Writer.Flush();
        return JsonSerializer.Deserialize<T>(scratch.Buffer.WrittenSpan, options);
    }

    // Plain observation JSON uses default escaping and depth, independent of canonical JSON.
    // Retain one empty writer pair per thread, never the rented bytes or serializer options.
    sealed class DecodeScratch : IDisposable
    {
        [ThreadStatic]
        static DecodeScratch? idle;

        internal PooledByteBufferWriter Buffer { get; } = new();
        internal Utf8JsonWriter Writer { get; }

        DecodeScratch() => Writer = new(Buffer);

        internal static DecodeScratch Rent()
        {
            var scratch = idle;
            if (scratch is null)
                return new();

            // A converter can reenter Deserialize while still reading the outer span.
            idle = null;
            scratch.Buffer.Reset();
            return scratch;
        }

        public void Dispose()
        {
            // Drop any pending output (including partial writes after an exception)
            // and release the writer's memory before returning the cleared array.
            Writer.Reset(Buffer);
            Buffer.Dispose();
            idle ??= this;
        }
    }

    /// <summary>
    /// Writes this value as JSON using the provided writer.
    /// </summary>
    /// <param name="writer">Destination JSON writer.</param>
    /// <param name="bytesEncoding">How bytes values are encoded when encountered.</param>
    /// <exception cref="ArgumentNullException"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    public void WriteTo(Utf8JsonWriter writer, ObservationBytesJsonEncoding bytesEncoding = ObservationBytesJsonEncoding.Throw)
    {
        ArgumentNullException.ThrowIfNull(writer);
        WriteValue(writer, this, bytesEncoding);
        return;

        static void WriteValue(Utf8JsonWriter writer, ObservationValue value, ObservationBytesJsonEncoding bytesEncoding)
        {
            switch (value.Kind)
            {
                case ObservationValueKind.Undefined:
                case ObservationValueKind.Null:
                    writer.WriteNullValue();
                    return;

                case ObservationValueKind.Int64:
                    writer.WriteNumberValue(value.Int64);
                    return;

                case ObservationValueKind.Double:
                    writer.WriteNumberValue(value.Double);
                    return;

                case ObservationValueKind.Decimal:
                    writer.WriteNumberValue(value.Decimal);
                    return;

                case ObservationValueKind.Bool:
                    writer.WriteBooleanValue(value.Bool);
                    return;

                case ObservationValueKind.String:
                    writer.WriteStringValue(value.String);
                    return;

                case ObservationValueKind.DateTimeOffset:
                case ObservationValueKind.DateOnly:
                case ObservationValueKind.TimeOnly:
                case ObservationValueKind.TimeSpan:
                    writer.WriteStringValue(value.String);
                    return;

                case ObservationValueKind.Bytes:
                    switch (bytesEncoding)
                    {
                        case ObservationBytesJsonEncoding.Throw:
                            throw new InvalidOperationException("ObservationValue bytes cannot be encoded as JSON with the current policy.");
                        case ObservationBytesJsonEncoding.Base64String:
                            writer.WriteStringValue(Convert.ToBase64String(value.Bytes.Span));
                            return;
                        default:
                            throw new InvalidOperationException($"Unknown bytes JSON encoding '{bytesEncoding}'.");
                    }

                case ObservationValueKind.Object:
                    writer.WriteStartObject();
                    var fields = value.Fields;
                    if (fields is not null)
                    {
                        // These built-in stores expose resource-free struct enumerators. Keep the
                        // recursive writer's call shape; callback helpers add overhead per object.
                        // Other stores retain the interface enumerator's normal disposal contract.
                        if (fields is SmallObservationFields small)
                            foreach (var (key, childValue) in small)
                            {
                                writer.WritePropertyName(key);
                                WriteValue(writer, childValue, bytesEncoding);
                            }
                        else if (fields is OwnedObservationFields owned)
                            foreach (var (key, childValue) in owned)
                            {
                                writer.WritePropertyName(key);
                                WriteValue(writer, childValue, bytesEncoding);
                            }
                        else if (fields is OrdinalObservationFields ordinal)
                            foreach (var (key, childValue) in ordinal)
                            {
                                writer.WritePropertyName(key);
                                WriteValue(writer, childValue, bytesEncoding);
                            }
                        else
                            foreach (var (key, childValue) in fields)
                            {
                                writer.WritePropertyName(key);
                                WriteValue(writer, childValue, bytesEncoding);
                            }
                    }

                    writer.WriteEndObject();
                    return;

                case ObservationValueKind.Array:
                    writer.WriteStartArray();
                    if (!value.Array.IsDefault)
                    {
                        foreach (var item in value.Array)
                            WriteValue(writer, item, bytesEncoding);
                    }

                    writer.WriteEndArray();
                    return;

                default:
                    throw new InvalidOperationException($"Unsupported observation value kind '{value.Kind}'.");
            }
        }
    }

    /// <summary>
    /// Serializes this value into raw JSON text.
    /// </summary>
    /// <param name="bytesEncoding">How bytes values are encoded when encountered.</param>
    /// <returns>The JSON text representation of this value.</returns>
    /// <exception cref="InvalidOperationException"></exception>
    public string GetRawText(ObservationBytesJsonEncoding bytesEncoding = ObservationBytesJsonEncoding.Throw)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        WriteTo(writer, bytesEncoding);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Compares two values for deep semantic equality.
    /// </summary>
    public static bool DeepEquals(ObservationValue left, ObservationValue right)
    {
        if (IsNumericKind(left.Kind) && IsNumericKind(right.Kind))
        {
            var leftIsDecimal = left.TryGetCanonicalNumericDecimal(out var leftDecimal);
            var rightIsDecimal = right.TryGetCanonicalNumericDecimal(out var rightDecimal);
            if (leftIsDecimal || rightIsDecimal)
                return leftIsDecimal && rightIsDecimal && leftDecimal == rightDecimal;

            return left.Kind == ObservationValueKind.Double
                   && right.Kind == ObservationValueKind.Double
                   && left.Double.Equals(right.Double);
        }

        if (left.Kind == right.Kind)
        {
            return left.Kind switch
            {
                ObservationValueKind.Undefined => true,
                ObservationValueKind.Null => true,
                ObservationValueKind.Bool => left.Bool == right.Bool,
                ObservationValueKind.String => string.Equals(left.String, right.String, StringComparison.Ordinal),
                ObservationValueKind.DateTimeOffset => string.Equals(left.String, right.String, StringComparison.Ordinal),
                ObservationValueKind.DateOnly => string.Equals(left.String, right.String, StringComparison.Ordinal),
                ObservationValueKind.TimeOnly => string.Equals(left.String, right.String, StringComparison.Ordinal),
                ObservationValueKind.TimeSpan => string.Equals(left.String, right.String, StringComparison.Ordinal),
                ObservationValueKind.Bytes => left.Bytes.Span.SequenceEqual(right.Bytes.Span),
                ObservationValueKind.Object => AreObjectsEqual(left.Fields, right.Fields),
                ObservationValueKind.Array => AreArraysEqual(left.Array, right.Array),
                _ => false
            };
        }

        return false;

        static bool AreObjectsEqual(IReadOnlyDictionary<string, ObservationValue>? left, IReadOnlyDictionary<string, ObservationValue>? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null)
                return false;
            if (left.Count != right.Count)
                return false;

            foreach (var (key, leftValue) in left)
            {
                if (!right.TryGetValue(key, out var rightValue))
                    return false;
                if (!DeepEquals(leftValue, rightValue))
                    return false;
            }

            return true;
        }

        static bool AreArraysEqual(
            ImmutableArray<ObservationValue> left,
            ImmutableArray<ObservationValue> right)
        {
            if (left.IsDefault || right.IsDefault)
                return left.IsDefault == right.IsDefault;
            if (left.Length != right.Length)
                return false;

            for (var i = 0; i < left.Length; i++)
            {
                if (!DeepEquals(left[i], right[i]))
                    return false;
            }

            return true;
        }
    }

    static ObservationValue ReadObject(JsonElement element, ObservationJsonPropertyNames? names, bool rejectDuplicates)
    {
        var count = element.GetPropertyCount();
        if (count == 0) return FromObject(EmptyObjectValues);
        if (count <= SmallObservationFields.JsonFieldLimit) return FromObject(SmallObservationFields.Read(element, count, names, rejectDuplicates));
        var values = new Dictionary<string, ObservationValue>(count, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            var key = names?.Get(property) ?? property.Name;
            var value = FromJsonElement(property.Value, names, rejectDuplicates);
            if (rejectDuplicates && values.ContainsKey(key)) throw new JsonException("Duplicate object property.");
            values[key] = value;
        }
        return FromOwnedObjectInOrdinalOrder(values);
    }

    // Called only with invocation-owned storage; the ordering helper copies before it is cleared.
    internal static ObservationValue FromOwnedObjectInOrdinalOrder(Dictionary<string, ObservationValue> values)
    {
        if (values.Count == 0) return FromObject(EmptyObjectValues);
        using var ordered = new OrderedObservationFields(values);
        values.Clear();
        foreach (var property in ordered) values.Add(property.Key, property.Value);
        return FromOwnedObject(values);
    }

    static ImmutableArray<ObservationValue> ReadArray(JsonElement element, ObservationJsonPropertyNames? names, bool rejectDuplicates)
    {
        var values = ImmutableArray.CreateBuilder<ObservationValue>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
            values.Add(FromJsonElement(item, names, rejectDuplicates));
        return values.MoveToImmutable();
    }

    /// <summary>Parses invariant signed decimal text without rounding or precision loss.</summary>
    /// <param name="text">ASCII integer digits, an optional leading sign, and an optional nonempty fraction.</param>
    /// <param name="result">Exact Decimal value on success; zero on failure.</param>
    /// <returns>False for malformed text, whitespace, exponents, overflow or a value not exactly representable as Decimal.</returns>
    /// <remarks>Leading integer zeros and trailing fractional zeros are accepted. Input is scanned without allocation;
    /// coefficient parsing uses bounded stack storage, independent of input length. No input is retained.</remarks>
    public static bool TryParseExactDecimal(ReadOnlySpan<char> text, out decimal result) =>
        TryParseExactDecimalCore(text, allowExponent: false, out result);

    // JSON readers own JSON lexical admission (including leading-zero and sign rules).
    // This entry point shares exact representability with text conversion, while permitting JSON exponents.
    internal static bool TryParseExactJsonDecimal(ReadOnlySpan<char> text, out decimal result) =>
        TryParseExactDecimalCore(text, allowExponent: true, out result);

    static bool TryParseExactDecimalCore(ReadOnlySpan<char> text, bool allowExponent, out decimal result)
    {
        result = default;
        var negative = !text.IsEmpty && text[0] == '-';
        var index = !text.IsEmpty && text[0] is '+' or '-' ? 1 : 0;
        var digits = 0;
        var fractionDigits = 0;
        var inFraction = false;
        var firstNonzero = -1;
        var lastNonzero = -1;
        var firstNonzeroOrdinal = 0;
        var lastNonzeroOrdinal = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (character is >= '0' and <= '9')
            {
                if (character != '0')
                {
                    if (firstNonzero < 0)
                    {
                        firstNonzero = index;
                        firstNonzeroOrdinal = digits;
                    }
                    lastNonzero = index;
                    lastNonzeroOrdinal = digits;
                }
                digits++;
                if (inFraction) fractionDigits++;
                index++;
            }
            else if (character == '.' && !inFraction && digits > 0)
            {
                inFraction = true;
                index++;
            }
            else break;
        }
        if (digits == 0 || inFraction && fractionDigits == 0)
            return false;

        var exponent = 0;
        if (allowExponent && index < text.Length && text[index] is 'e' or 'E')
        {
            if (!int.TryParse(text[(index + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                return false;
            index = text.Length;
        }
        if (index != text.Length)
            return false;
        if (firstNonzero < 0)
            return true;

        var trailingZeros = digits - lastNonzeroOrdinal - 1;
        var significantDigits = lastNonzeroOrdinal - firstNonzeroOrdinal + 1;
        var scale = (long)fractionDigits - exponent - trailingZeros;
        if (scale > 28 || significantDigits > 29 || scale < 0 && significantDigits - scale > 29)
            return false;

        // Delegate numeric parsing to the BCL after bounding the coefficient. A direct decimal.TryParse
        // could round a 29-digit fractional coefficient above Decimal's 96-bit limit.
        Span<char> coefficientText = stackalloc char[29];
        var count = 0;
        for (var position = firstNonzero; position <= lastNonzero; position++)
            if (text[position] != '.') coefficientText[count++] = text[position];
        while (scale < 0)
        {
            coefficientText[count++] = '0';
            scale++;
        }
        if (!UInt128.TryParse(coefficientText[..count], NumberStyles.None, CultureInfo.InvariantCulture, out var coefficient)
            || coefficient > ((UInt128.One << 96) - UInt128.One))
            return false;
        result = new decimal(unchecked((int)coefficient), unchecked((int)(coefficient >> 32)),
            unchecked((int)(coefficient >> 64)), negative, (byte)scale);
        return true;
    }

    /// <summary>
    /// Creates a numeric value from <see cref="decimal"/>, preserving integer shape when possible.
    /// </summary>
    /// <param name="value">The base-10 value to preserve.</param>
    /// <returns>
    /// An Int64 value for integral inputs in the Int64 range; otherwise an exact Decimal value.
    /// </returns>
    public static ObservationValue FromDecimal(decimal value)
    {
        if (value == Math.Truncate(value) && value is >= long.MinValue and <= long.MaxValue)
            return FromInt64((long)value);

        return new(ObservationValueKind.Decimal, dec: value);
    }

    /// <summary>
    /// Compares this value with another value using deep equality semantics.
    /// </summary>
    public bool Equals(ObservationValue other) => DeepEquals(this, other);

    /// <summary>
    /// Compares this value with another object using deep equality semantics.
    /// </summary>
    public override bool Equals(object? obj) => obj is ObservationValue other && Equals(other);

    /// <summary>
    /// Computes a hash code compatible with <see cref="DeepEquals"/>.
    /// </summary>
    public override int GetHashCode()
    {
        return Kind switch
        {
            ObservationValueKind.Undefined => UndefinedHash,
            ObservationValueKind.Null => NullHash,
            ObservationValueKind.Int64 => HashNumericDecimal(Int64),
            ObservationValueKind.Double => HashNumericDouble(Double),
            ObservationValueKind.Decimal => HashNumericDecimal(Decimal),
            ObservationValueKind.Bool => Bool ? TrueHash : FalseHash,
            ObservationValueKind.String => CombineHash(StringHashMarker, StringComparer.Ordinal.GetHashCode(String ?? string.Empty)),
            ObservationValueKind.DateTimeOffset => CombineHash(DateTimeOffsetHashMarker, StringComparer.Ordinal.GetHashCode(String ?? string.Empty)),
            ObservationValueKind.DateOnly => CombineHash(DateOnlyHashMarker, StringComparer.Ordinal.GetHashCode(String ?? string.Empty)),
            ObservationValueKind.TimeOnly => CombineHash(TimeOnlyHashMarker, StringComparer.Ordinal.GetHashCode(String ?? string.Empty)),
            ObservationValueKind.TimeSpan => CombineHash(TimeSpanHashMarker, StringComparer.Ordinal.GetHashCode(String ?? string.Empty)),
            ObservationValueKind.Bytes => HashBytes(Bytes.Span),
            ObservationValueKind.Object => HashObject(Fields),
            ObservationValueKind.Array => HashArray(Array),
            _ => 0
        };

        static int HashNumericDouble(double value)
        {
            if (Math.TryGetCanonicalDecimalFromDouble(value, out var exact))
                return HashNumericDecimal(exact);
            return CombineHash(NumericHashMarker, value.GetHashCode());
        }

        static int HashNumericDecimal(decimal value)
            => CombineHash(NumericHashMarker, value.GetHashCode());

        static int HashBytes(ReadOnlySpan<byte> bytes)
        {
            unchecked
            {
                var hash = BytesHashSeed;
                foreach (var b in bytes)
                    hash = CombineHash(hash, b);
                return hash;
            }
        }

        static int HashObject(IReadOnlyDictionary<string, ObservationValue>? values)
        {
            if (values is null || values.Count == 0)
                return ObjectHashSeed;

            unchecked
            {
                var xor = 0;
                var sum = 0;
                var product = 1;
                foreach (var (key, value) in values)
                {
                    var entryHash = CombineHash(StringComparer.Ordinal.GetHashCode(key), value.GetHashCode());
                    xor ^= entryHash;
                    sum += entryHash;
                    product *= (entryHash | 1);
                }

                var hash = ObjectHashSeed;
                hash = CombineHash(hash, values.Count);
                hash = CombineHash(hash, xor);
                hash = CombineHash(hash, sum);
                hash = CombineHash(hash, product);
                return hash;
            }
        }

        static int HashArray(ImmutableArray<ObservationValue> values)
        {
            if (values.IsDefaultOrEmpty)
                return ArrayHashSeed;

            unchecked
            {
                var hash = ArrayHashSeed;
                for (var i = 0; i < values.Length; i++)
                    hash = CombineHash(hash, values[i].GetHashCode());
                return CombineHash(hash, values.Length);
            }
        }

        static int CombineHash(int seed, int value)
        {
            unchecked
            {
                return (seed * 16777619) ^ value;
            }
        }
    }

    /// <summary>
    /// Returns a diagnostic string representation of this value.
    /// </summary>
    public override string ToString()
    {
        return Kind switch
        {
            ObservationValueKind.Null => "null",
            ObservationValueKind.String => String ?? string.Empty,
            ObservationValueKind.DateTimeOffset => String ?? string.Empty,
            ObservationValueKind.DateOnly => String ?? string.Empty,
            ObservationValueKind.TimeOnly => String ?? string.Empty,
            ObservationValueKind.TimeSpan => String ?? string.Empty,
            ObservationValueKind.Bytes => $"bytes:{Bytes.Length.ToString(CultureInfo.InvariantCulture)}",
            _ => GetRawText(ObservationBytesJsonEncoding.Base64String)
        };
    }

    static bool TryParseDateTimeOffset(string? text, bool exact, out DateTimeOffset value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = default;
            return false;
        }

        return exact
            ? DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value)
            : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }

    static bool HasExplicitDateTimeOffset(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var span = text.AsSpan().Trim();
        var timeBoundary = span.IndexOfAny('T', 't');
        if (timeBoundary < 0)
            timeBoundary = span.IndexOf(':');
        if (timeBoundary < 0)
            return false;

        if (span[^1] is 'Z' or 'z')
            return true;

        return span.LastIndexOf('+') > timeBoundary
            || span.LastIndexOf('-') > timeBoundary;
    }

    static bool TryParseDateOnly(string? text, bool exact, out DateOnly value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = default;
            return false;
        }

        return exact
            ? DateOnly.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
            : DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    static bool TryParseTimeOnly(string? text, bool exact, out TimeOnly value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = default;
            return false;
        }

        return exact
            ? TimeOnly.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
            : TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    static bool TryParseTimeSpan(string? text, bool exact, out TimeSpan value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = default;
            return false;
        }

        return exact
            ? TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out value)
            : TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out value);
    }

    static bool IsNumericKind(ObservationValueKind kind)
        => kind is ObservationValueKind.Int64
            or ObservationValueKind.Double
            or ObservationValueKind.Decimal;

    /// <summary>
    /// Equality operator based on deep semantic equality.
    /// </summary>
    public static bool operator ==(ObservationValue left, ObservationValue right) => left.Equals(right);

    /// <summary>
    /// Inequality operator based on deep semantic equality.
    /// </summary>
    public static bool operator !=(ObservationValue left, ObservationValue right) => !left.Equals(right);
}

/// <summary>
/// Logical observation-value kind.
/// </summary>
public enum ObservationValueKind
{
    /// <summary>Represents the undefined option.</summary>
    Undefined = 0,
    /// <summary>Represents the null option.</summary>
    Null = 1,
    /// <summary>Represents the int64 option.</summary>
    Int64 = 2,
    /// <summary>Represents the double option.</summary>
    Double = 3,
    /// <summary>Represents the bool option.</summary>
    Bool = 4,
    /// <summary>Represents the string option.</summary>
    String = 5,
    /// <summary>Represents the object option.</summary>
    Object = 6,
    /// <summary>Represents the array option.</summary>
    Array = 7,
    /// <summary>Represents the bytes option.</summary>
    Bytes = 8,
    /// <summary>Represents the date time offset option.</summary>
    DateTimeOffset = 9,
    /// <summary>Represents the date only option.</summary>
    DateOnly = 10,
    /// <summary>Represents the time only option.</summary>
    TimeOnly = 11,
    /// <summary>Represents the time span option.</summary>
    TimeSpan = 12,
    /// <summary>Represents the exact base-10 decimal option.</summary>
    Decimal = 13
}

/// <summary>
/// Policy for encoding binary observation values when writing JSON.
/// </summary>
public enum ObservationBytesJsonEncoding
{
    /// <summary>Represents the throw option.</summary>
    Throw = 0,
    /// <summary>Represents the base64 string option.</summary>
    Base64String = 1
}

sealed class OwnedObservationFields(Dictionary<string, ObservationValue> fields)
    : IReadOnlyDictionary<string, ObservationValue>, IDictionary<string, ObservationValue>
{
    public int Count => fields.Count;

    public IEnumerable<string> Keys => fields.Keys;

    public IEnumerable<ObservationValue> Values => fields.Values;

    public ObservationValue this[string key] => fields[key];

    ObservationValue IDictionary<string, ObservationValue>.this[string key]
    {
        get => fields[key];
        set => throw new NotSupportedException("Observation fields are read-only.");
    }

    ICollection<string> IDictionary<string, ObservationValue>.Keys => fields.Keys;

    ICollection<ObservationValue> IDictionary<string, ObservationValue>.Values => fields.Values;

    bool ICollection<KeyValuePair<string, ObservationValue>>.IsReadOnly => true;

    public bool ContainsKey(string key) => fields.ContainsKey(key);

    public bool TryGetValue(string key, out ObservationValue value) => fields.TryGetValue(key, out value);

    void IDictionary<string, ObservationValue>.Add(string key, ObservationValue value) =>
        throw new NotSupportedException("Observation fields are read-only.");

    bool IDictionary<string, ObservationValue>.Remove(string key) =>
        throw new NotSupportedException("Observation fields are read-only.");

    void ICollection<KeyValuePair<string, ObservationValue>>.Add(
        KeyValuePair<string, ObservationValue> item) =>
        throw new NotSupportedException("Observation fields are read-only.");

    void ICollection<KeyValuePair<string, ObservationValue>>.Clear() =>
        throw new NotSupportedException("Observation fields are read-only.");

    bool ICollection<KeyValuePair<string, ObservationValue>>.Contains(
        KeyValuePair<string, ObservationValue> item) =>
        ((ICollection<KeyValuePair<string, ObservationValue>>)fields).Contains(item);

    void ICollection<KeyValuePair<string, ObservationValue>>.CopyTo(
        KeyValuePair<string, ObservationValue>[] array,
        int arrayIndex) =>
        ((ICollection<KeyValuePair<string, ObservationValue>>)fields).CopyTo(array, arrayIndex);

    bool ICollection<KeyValuePair<string, ObservationValue>>.Remove(
        KeyValuePair<string, ObservationValue> item) =>
        throw new NotSupportedException("Observation fields are read-only.");

    public Dictionary<string, ObservationValue>.Enumerator GetEnumerator() => fields.GetEnumerator();

    IEnumerator<KeyValuePair<string, ObservationValue>>
        IEnumerable<KeyValuePair<string, ObservationValue>>.GetEnumerator() => fields.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => fields.GetEnumerator();
}
