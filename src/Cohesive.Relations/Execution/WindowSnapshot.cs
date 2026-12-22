using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cohesive.Relations.Execution;

// Share the compiled copy across windows. A failed inference must not prevent
// the same row type from being used with an explicit capture callback.
internal static class WindowSnapshot<T> where T : class
{
    internal static readonly Lazy<Func<T, T>> Capture = new(Build);

    static Func<T, T> Build()
    {
        var root = typeof(T);
        while (Element(root) is { } item) root = item;
        ClrShapeGraphBuildResult? shape = null;
        if (!Scalar(root))
        {
            try
            {
                var builder = new ClrShapeGraphBuilder();
                builder.InferResultProperties(root);
                shape = builder.AddShape(root).BuildResult();
            }
            catch (InvalidOperationException error)
            {
                throw Unsupported(root, error);
            }
        }

        var row = Expression.Parameter(typeof(T));
        var copy = Copy(row, shape, []);
        return Expression.Lambda<Func<T, T>>(copy, row).Compile();
    }

    static Expression Copy(Expression source, ClrShapeGraphBuildResult? shape, HashSet<Type> path)
    {
        var type = source.Type;
        if (Scalar(type)) return source;
        if (!path.Add(type)) throw Unsupported(type);
        Expression body;
        if (Element(type) is { } element)
        {
            var item = Expression.Parameter(element);
            var copied = Copy(item, shape, path);
            var items = copied == item ? source : Expression.Call(typeof(Enumerable), nameof(Enumerable.Select),
                [element, element], source, Expression.Lambda(copied, item));
            var method = type.IsArray || type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
                ? nameof(Enumerable.ToArray) : nameof(Enumerable.ToList);
            body = Expression.Convert(Expression.Call(typeof(Enumerable), method, [element], items), type);
        }
        else
        {
            if (shape == null || !shape.TypeIds.ContainsKey(type) || !type.IsClass || type.IsAbstract
                || type.BaseType != typeof(object) || type.GetFields(BindingFlags.Public | BindingFlags.Instance).Length != 0)
                throw Unsupported(type);

            Dictionary<PropertyInfo, Expression> bindings = [];
            foreach (var property in ShapeTypeInspector.GetReadableProperties(type))
            {
                // Result inference omits computed properties. Never evaluate them to take a snapshot.
                if (!shape.FieldNames.ContainsKey(property)) continue;
                if (property.GetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true)
                    throw Unsupported(type);
                bindings.Add(property, Copy(Expression.Property(source, property), shape, path));
            }
            if (bindings.Count == 0) throw Unsupported(type);
            body = DtoConstructor.Bind(type, bindings) ?? throw Unsupported(type);
            if (!type.IsSealed)
            {
                // A derived instance could carry state outside the declared contract.
                body = Expression.Condition(Expression.TypeEqual(source, type), body,
                    Expression.Throw(Expression.New(typeof(NotSupportedException).GetConstructor([typeof(string)])!,
                        Expression.Constant($"Polymorphic {type.Name} rows require an explicit capture callback.")), type));
            }
        }
        path.Remove(type);
        return Expression.Condition(Expression.ReferenceEqual(source, Expression.Constant(null, type)),
            Expression.Default(type), body);
    }

    static Type? Element(Type type)
    {
        if (type.IsSZArray) return type.GetElementType();
        if (!type.IsGenericType) return null;
        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(List<>) || definition == typeof(IReadOnlyList<>) || definition == typeof(IList<>)
            ? type.GetGenericArguments()[0] : null;
    }

    static bool Scalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
            || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(DateTime)
            || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid);
    }

    static NotSupportedException Unsupported(Type type, Exception? cause = null) =>
        new($"Cannot snapshot {type.Name} automatically. Supply an explicit capture callback.", cause);
}
