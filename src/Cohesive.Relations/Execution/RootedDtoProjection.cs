using Cohesive.Model.Authoring;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cohesive.Relations.Execution;

// A complete, scalar-only projection with one collection of structural items. Coverage and
// cardinality are proved at preparation. Validate all staged rows before running user constructors.
sealed record RootedDtoProjection<TResult>(
    Func<ObservationValue[], bool> AcceptParent,
    Func<ObservationValue[], bool> AcceptChild,
    Func<ObservationValue[], ObservationValue[][], TResult> Construct)
{
    readonly record struct Scalar(string Name, TypeRef Type, FieldNullability Nullability);

    internal static RootedDtoProjection<TResult>? Prepare(ShapeGraph graph, Shape shape, string collection,
        string[] parentNames, string[] childNames)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || JsonSerializerOptions.Default.RespectNullableAnnotations
            || JsonSerializerOptions.Default.RespectRequiredConstructorParameters || !shape.Constraints.IsEmpty
            || shape.Fields.Any(f => !f.Constraints.IsEmpty)
            || shape.Fields.SingleOrDefault(f => f.Name.Value == collection) is not
                { Cardinality: FieldCardinality.Many, Type: NamedTypeRef element }
            || !graph.TryGetType(element.TypeId, out var definition)
            || definition is not TypeDefinition.Structural child || !child.Constraints.IsEmpty
            || child.Fields.Any(f => f.Cardinality != FieldCardinality.Single || !f.Constraints.IsEmpty))
            return null;

        var parents = shape.Fields.Where(f => f.Name.Value != collection).ToArray();
        if (parents.Any(f => f.Cardinality != FieldCardinality.Single)) return null;
        var parent = Expression.Parameter(typeof(ObservationValue[]), "parent");
        var children = Expression.Parameter(typeof(ObservationValue[][]), "children");
        var item = Expression.Parameter(typeof(ObservationValue[]), "item");
        Func<ObservationValue[], bool>? acceptChild = null;
        Expression? Collection(Type type)
        {
            // The strict JSON materializer returns a new List<T> for these interfaces.
            if (!type.IsGenericType || !(type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
                || type.GetGenericTypeDefinition() == typeof(List<>))) return null;
            var itemType = type.GetGenericArguments()[0];
            var body = Bind(itemType, child.Fields.Select(f => new Scalar(f.Name.Value, f.Type, f.Nullability)),
                childNames, item, null, null, out acceptChild);
            if (body is null) return null;
            var factory = Expression.Lambda(typeof(Func<,>).MakeGenericType(typeof(ObservationValue[]), itemType),
                body, item).Compile();
            return Expression.Convert(Expression.Call(typeof(RootedDtoProjection<TResult>), nameof(CreateItems),
                [itemType], children, Expression.Constant(factory)), type);
        }

        var result = Bind(typeof(TResult), parents.Select(f => new Scalar(f.Name.Value, f.Type, f.Nullability)),
            parentNames, parent, collection, Collection, out var acceptParent);
        if (result is null || acceptChild is null || acceptParent is null) return null;
        return new(acceptParent, acceptChild,
            Expression.Lambda<Func<ObservationValue[], ObservationValue[][], TResult>>(result, parent, children).Compile());
    }

    static Expression? Bind(Type type, IEnumerable<Scalar> fields, string[] names, ParameterExpression slots,
        string? collection, Func<Type, Expression?>? makeCollection, out Func<ObservationValue[], bool>? validate)
    {
        validate = null;
        if (PlainProperties(type) is not { } properties) return null;
        var scalarFields = fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        if (scalarFields.Count != names.Length || properties.Length != names.Length + (collection is null ? 0 : 1)
            || !scalarFields.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(names)) return null;

        var bindings = new Dictionary<PropertyInfo, Expression>();
        Expression guard = Expression.Constant(true);
        // Plain JSON visits the emitted object's properties in ordinal wire-name order.
        foreach (var property in properties.OrderBy(DefaultClrTypeRefMapper.GetSerializedMemberName, StringComparer.Ordinal))
        {
            var name = DefaultClrTypeRefMapper.GetSerializedMemberName(property);
            if (collection is not null && name == collection)
            {
                if (makeCollection!(property.PropertyType) is not { } items) return null;
                bindings.Add(property, items);
                continue;
            }
            var index = Array.IndexOf(names, name);
            if (!scalarFields.Remove(name, out var field) || field.Type is not ScalarTypeRef
                { Format: PrimitiveFormat.None } scalar || index < 0)
                return null;
            var target = property.PropertyType;
            if (!DirectScalar(target, scalar.Kind)
                || DefaultObservationValueConverterCache.GetStrict(target) is not { } read) return null;
            var value = Expression.ArrayIndex(slots, Expression.Constant(index));
            var acceptsNull = field.Nullability == FieldNullability.Nullable && !target.IsValueType;
            guard = Expression.AndAlso(guard, ScalarCheck(value, scalar.Kind, acceptsNull));
            bindings.Add(property, Expression.Invoke(Expression.Constant(read), value));
        }
        if (scalarFields.Count != 0) return null;

        Expression? body = null;
        if (type.GetConstructor(Type.EmptyTypes) is { } empty && properties.All(p => p.SetMethod?.IsPublic == true))
            body = Expression.MemberInit(Expression.New(empty), bindings.Select(pair => Expression.Bind(pair.Key, pair.Value)));
        else if (type.GetConstructors() is [var ctor] && ctor.GetParameters().Length == properties.Length)
        {
            var remaining = bindings.Keys.ToList();
            var args = new List<Expression>();
            foreach (var parameter in ctor.GetParameters())
            {
                var matches = remaining.Where(p => p.PropertyType == parameter.ParameterType
                    && string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches is not [var property]) return null;
                remaining.Remove(property);
                args.Add(bindings[property]);
            }
            body = Expression.New(ctor, args);
        }
        if (body is not null) validate = Expression.Lambda<Func<ObservationValue[], bool>>(guard, slots).Compile();
        return body;
    }

    static PropertyInfo[]? PlainProperties(Type type)
    {
        if (!type.IsClass || type.IsAbstract || type.BaseType != typeof(object)
            || typeof(System.Collections.IEnumerable).IsAssignableFrom(type)
            || typeof(IJsonOnDeserializing).IsAssignableFrom(type) || typeof(IJsonOnDeserialized).IsAssignableFrom(type)
            || CustomPolicy(type) || type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(m => CustomPolicy(m))) return null;

        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public);
        if (type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(m => CustomPolicy(m))
            || type.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic).Any(p => CustomPolicy(p))
            || properties.Any(p => CustomPolicy(p, allowName: true) || p.GetIndexParameters().Length != 0
                || p.GetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true
                || p.SetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true)) return null;
        return properties;
    }

    // Patching an observation skips the DTO round trip. Auto-properties alone do
    // not prove that its constructor preserves the inputs or leaves children alone.
    internal static HashSet<string> DirectTextMembers() => DirectProperties(typeof(TResult))
        .Where(p => p.PropertyType == typeof(string))
        .Select(DefaultClrTypeRefMapper.GetSerializedMemberName).ToHashSet(StringComparer.Ordinal);

    static bool DirectScalar(Type type, ScalarTypeKind kind) =>
        (type == typeof(string) || type == typeof(int) || type == typeof(long) || type == typeof(bool))
        && DefaultClrTypeRefMapper.TryMapScalarTypeKind(type, out var mapped) && mapped == kind;

    internal static bool DirectChildren(string name, TypeDefinition.Structural child)
    {
        if (JsonSerializerOptions.Default.RespectNullableAnnotations
            || JsonSerializerOptions.Default.RespectRequiredConstructorParameters) return false;
        var property = DirectProperties(typeof(TResult))
            .FirstOrDefault(p => DefaultClrTypeRefMapper.GetSerializedMemberName(p) == name);
        if (property is null) return false;
        var type = property.PropertyType;
        Type? item = null;
        if (type.IsSZArray) item = type.GetElementType();
        else if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(List<>)
            || type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)))
            item = type.GetGenericArguments()[0];
        if (item is null) return false;
        var members = DirectProperties(item);
        return members.Length == child.Fields.Length && child.Fields.All(f =>
            f.Cardinality == FieldCardinality.Single && f.Constraints.IsEmpty
            && f.Type is ScalarTypeRef { Format: PrimitiveFormat.None } scalar
            && members.FirstOrDefault(p => DefaultClrTypeRefMapper.GetSerializedMemberName(p) == f.Name.Value)
                ?.PropertyType is { } target && DirectScalar(target, scalar.Kind));
    }

    static PropertyInfo[] DirectProperties(Type type)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || PlainProperties(type) is not { } properties
            || type.GetConstructors() is not [var constructor]
            || constructor.GetParameters().Length != properties.Length)
            return [];

        var members = new List<PropertyInfo>();
        foreach (var parameter in constructor.GetParameters())
        {
            var matches = properties.Where(p => p.PropertyType == parameter.ParameterType
                && string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches is not [var property]) return [];
            members.Add(property);
        }
        if (!Cohesive.Authoring.ExpressionLowerer.TryVerifyDirectConstructorProjection(constructor, [.. members], out _))
            return [];
        return properties;
    }

    static bool CustomPolicy(MemberInfo member, bool allowName = false) => member.CustomAttributes.Any(a =>
        typeof(JsonConverterAttribute).IsAssignableFrom(a.AttributeType)
        || (a.AttributeType.Namespace == typeof(JsonConverterAttribute).Namespace
            && !(allowName && a.AttributeType == typeof(JsonPropertyNameAttribute))));

    static Expression ScalarCheck(Expression value, ScalarTypeKind kind, bool acceptsNull)
    {
        var expected = kind switch
        {
            ScalarTypeKind.String => ObservationValueKind.String,
            ScalarTypeKind.Bool => ObservationValueKind.Bool,
            ScalarTypeKind.Int32 or ScalarTypeKind.Int64 => ObservationValueKind.Int64,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var valueKind = Expression.Property(value, nameof(ObservationValue.Kind));
        Expression check = Expression.Equal(valueKind, Expression.Constant(expected));
        if (kind == ScalarTypeKind.Int32)
        {
            var number = Expression.Property(value, nameof(ObservationValue.Int64));
            var inRange = Expression.AndAlso(
                Expression.GreaterThanOrEqual(number, Expression.Constant((long)int.MinValue)),
                Expression.LessThanOrEqual(number, Expression.Constant((long)int.MaxValue)));
            check = Expression.AndAlso(check, inRange);
        }
        else if (kind == ScalarTypeKind.String)
        {
            var text = Expression.Property(value, nameof(ObservationValue.String));
            check = Expression.AndAlso(check,
                Expression.Call(typeof(RootedDtoProjection<TResult>), nameof(IsJsonSafeString), null, text));
        }
        return acceptsNull
            ? Expression.OrElse(Expression.Equal(valueKind, Expression.Constant(ObservationValueKind.Null)), check)
            : check;
    }

    // Defer unpaired surrogates to the JSON materializer, which can replace them.
    static bool IsJsonSafeString(string text) =>
        text.AsSpan().IndexOfAnyInRange('\ud800', '\udfff') < 0 || IsWellFormed(text);

    static bool IsWellFormed(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            if (System.Text.Rune.DecodeFromUtf16(text, out _, out var consumed) != System.Buffers.OperationStatus.Done)
                return false;
            text = text[consumed..];
        }
        return true;
    }

    static List<T> CreateItems<T>(ObservationValue[][] items, Func<ObservationValue[], T> create)
    {
        var result = new List<T>(items.Length);
        foreach (var item in items) result.Add(create(item));
        return result;
    }
}
