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
        if (!type.IsClass || type.IsAbstract || type.BaseType != typeof(object)
            || typeof(System.Collections.IEnumerable).IsAssignableFrom(type)
            || typeof(IJsonOnDeserializing).IsAssignableFrom(type) || typeof(IJsonOnDeserialized).IsAssignableFrom(type)
            || CustomPolicy(type) || type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(m => CustomPolicy(m))) return null;

        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public);
        var scalarFields = fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        if (scalarFields.Count != names.Length || properties.Length != names.Length + (collection is null ? 0 : 1)
            || !scalarFields.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(names)
            || type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(m => CustomPolicy(m))
            || type.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic).Any(p => CustomPolicy(p))
            || properties.Any(p => CustomPolicy(p, allowName: true) || p.GetIndexParameters().Length != 0
                || p.GetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true
                || p.SetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true)) return null;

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
            if (!DefaultClrTypeRefMapper.TryMapScalarTypeKind(target, out var kind) || kind != scalar.Kind
                || (target != typeof(string) && target != typeof(int) && target != typeof(long) && target != typeof(bool))
                || DefaultObservationValueConverterCache.GetStrict(target) is not { } read) return null;
            var expected = kind switch
            {
                ScalarTypeKind.Bool => ObservationValueKind.Bool,
                ScalarTypeKind.String => ObservationValueKind.String,
                _ => ObservationValueKind.Int64
            };
            var value = Expression.ArrayIndex(slots, Expression.Constant(index));
            var check = Expression.Call(typeof(RootedDtoProjection<TResult>), nameof(Admits), null,
                value, Expression.Constant(expected), Expression.Constant(scalar), Expression.Constant(field.Nullability == FieldNullability.Nullable && !target.IsValueType));
            guard = Expression.AndAlso(guard, check);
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

    static bool CustomPolicy(MemberInfo member, bool allowName = false) => member.CustomAttributes.Any(a =>
        typeof(JsonConverterAttribute).IsAssignableFrom(a.AttributeType)
        || (a.AttributeType.Namespace == typeof(JsonConverterAttribute).Namespace
            && !(allowName && a.AttributeType == typeof(JsonPropertyNameAttribute))));

    static bool Admits(ObservationValue value, ObservationValueKind expected, ScalarTypeRef scalar, bool acceptsNull)
    {
        if (value.Kind == ObservationValueKind.Null) return acceptsNull;
        if (value.Kind != expected) return false;
        // A JSON round trip can replace unpaired UTF-16 surrogates. Defer such values to its exact contract.
        if (value.Kind == ObservationValueKind.String
            && value.String.AsSpan().IndexOfAnyInRange('\ud800', '\udfff') >= 0
            && !IsWellFormed(value.String!)) return false;
        return ObservationValidator.TryValidateAgainstType(value, scalar, out _);
    }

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
