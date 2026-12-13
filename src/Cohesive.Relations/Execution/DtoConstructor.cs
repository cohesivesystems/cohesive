using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("Cohesive.Adapters.Postgres")]

namespace Cohesive.Relations.Execution;

// Both row and rooted projections must honor the default JSON constructor contract.
internal static class DtoConstructor
{
    internal static PropertyInfo[]? Properties(Type type)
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

    internal static Expression? Bind(Type type, Dictionary<PropertyInfo, Expression> bindings)
    {
        var properties = bindings.Keys;
        Expression? body = null;
        if (type.GetConstructor(Type.EmptyTypes) is { } empty && properties.All(p => p.SetMethod?.IsPublic == true))
            body = Expression.MemberInit(Expression.New(empty), bindings.Select(pair => Expression.Bind(pair.Key, pair.Value)));
        else if (type.GetConstructors() is [var ctor] && ctor.GetParameters().Length == properties.Count)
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
        return body;
    }

    // Defer unpaired surrogates to the JSON materializer, which can replace them.
    internal static bool IsJsonSafeString(string text) =>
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

    static bool CustomPolicy(MemberInfo member, bool allowName = false) => member.CustomAttributes.Any(a =>
        typeof(JsonConverterAttribute).IsAssignableFrom(a.AttributeType)
        || (a.AttributeType.Namespace == typeof(JsonConverterAttribute).Namespace
            && !(allowName && a.AttributeType == typeof(JsonPropertyNameAttribute))));
}
