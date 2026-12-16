using System.Linq.Expressions;
using System.Reflection;
using Cohesive.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;

namespace Cohesive.Relations.Authoring;

internal interface IRootedRow
{
    RelationQueryExpressionValueBinding Source { get; }
}

internal interface IRootedFragment
{
    void Map<TResult>(NestedQueryResultBuilder<TResult> builder, FieldPath target) where TResult : class;
}

/// <summary>A branch-local collection projection. Reuse its declaration across views by
/// returning a fresh fragment from a helper that takes the current branch's bindings.</summary>
public sealed class RootedCollection<TItem> : IRootedFragment where TItem : class
{
    readonly RelationQueryExpressionValueBinding source;
    readonly LambdaExpression key;
    readonly LambdaExpression select;
    readonly PropertyInfo? order;

    internal RootedCollection(RelationQueryExpressionValueBinding source, LambdaExpression key,
        LambdaExpression select, PropertyInfo? order = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(select);
        this.source = source;
        this.key = key;
        this.select = select;
        this.order = order;
    }

    /// <summary>Insert this collection into a rooted result expression.</summary>
    public IReadOnlyList<TItem> Items => throw new InvalidOperationException("Items is a projection marker.");

    /// <summary>Sort by an integer result property, then by ordinal identity.</summary>
    public RootedCollection<TItem> OrderBy(Expression<Func<TItem, int>> property) => Ordered(property);

    /// <summary>Sort by a long result property, then by ordinal identity.</summary>
    public RootedCollection<TItem> OrderBy(Expression<Func<TItem, long>> property) => Ordered(property);

    RootedCollection<TItem> Ordered(LambdaExpression property)
    {
        if (order != null) throw new InvalidOperationException("Specify child order once.");
        return new(source, key, select, ProjectionBindings.DirectProperty(property));
    }

    void IRootedFragment.Map<TResult>(NestedQueryResultBuilder<TResult> builder, FieldPath target)
        => builder.MapCollection<TItem>(target, source, key, select, order);
}

// Replace captured authoring handles with ordinary query parameters. Never invoke
// a getter, compile a selector, or carry a closure into a stored relation.
internal sealed class ProjectionBindings : ExpressionVisitor
{
    readonly List<ParameterExpression> parameters = [];
    readonly List<RelationQueryExpressionValueBinding> bindings = [];
    internal IReadOnlyList<RelationQueryExpressionValueBinding> Sources => bindings;

    // Use the same semantic identity as page admission, even if the result renames or omits it.
    internal static LambdaExpression ChildIdentity(RelationQueryExpressionValueBinding source)
    {
        var type = source.ClrType;
        if (source.Shape is { } id)
        {
            var shape = source.Owner.Clr.GetShapeDocument(id).Graph.GetShape(id.ShapeId);
            if (RelationQueryInMemorySources.DefaultStringIdentity(shape) is { } name)
            {
                var path = FieldPath.FromField(name);
                var members = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .Where(p => p.PropertyType == typeof(string) && p.CanRead && p.GetIndexParameters().Length == 0
                        && source.Owner.ResolveMemberPath(type, [p]) == path).ToArray();
                if (members is [var property])
                {
                    var row = Expression.Parameter(type, "child");
                    return Expression.Lambda(Expression.Property(row, property), row);
                }
            }
        }
        throw new ArgumentException($"Cannot infer a unique string identity for {type.Name}. " +
            "Pass a direct key selector as the first argument to Select or ProjectMany.");
    }

    internal static bool IsInline(Expression value) =>
        value is MethodCallExpression { Method.Name: "Select", Method.DeclaringType: { IsGenericType: true } type }
        && type.GetGenericTypeDefinition() == typeof(RootedBinding<,>);

    internal static RelationQueryExpressionValueBinding InlineSource(MethodCallExpression call) =>
        ClosureField(call.Object) is IRootedRow row ? row.Source
            : throw new ArgumentException("Capture the child binding in a local before calling Select.");

    internal static LambdaExpression Selector(Expression argument) =>
        argument is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression selector }
            ? selector : throw new ArgumentException("Supply a lambda directly to the inline Select marker.");

    internal static PropertyInfo DirectProperty(LambdaExpression selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return selector.Body is MemberExpression { Member: PropertyInfo property } access
            && access.Expression == selector.Parameters[0] ? property
            : throw new ArgumentException("Select one direct property.", nameof(selector));
    }

    internal static T? Marker<T>(Expression value, string name) where T : class
    {
        if (value is not MemberExpression { Member: PropertyInfo property,
                Expression: MemberExpression { Member: FieldInfo field } access }
            || property.Name != name || !typeof(T).IsAssignableFrom(field.FieldType))
            return null;
        return ClosureField(access) as T
            ?? throw new ArgumentException($"Expected a captured projection binding for '{field.Name}'.");
    }

    // A block-local fragment can close over a binding in an enclosing display class.
    static object? ClosureField(Expression? expression) => expression switch
    {
        ConstantExpression { Value: not null } constant
            when ExpressionLowerer.IsCompilerGeneratedClosure(constant.Value.GetType()) => constant.Value,
        MemberExpression { Member: FieldInfo field } member
            when field.DeclaringType != null && ExpressionLowerer.IsCompilerGeneratedClosure(field.DeclaringType)
                && ClosureField(member.Expression) is { } closure => field.GetValue(closure),
        _ => null
    };

    internal LambdaExpression Bind(Expression value, ParameterExpression row, RelationQueryExpressionValueBinding source)
    {
        parameters.Add(row);
        bindings.Add(source);
        var body = Visit(value);
        return Expression.Lambda(body, parameters);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (Marker<IRootedRow>(node, "Row") is not { } row) return base.VisitMember(node);
        var index = bindings.IndexOf(row.Source);
        if (index >= 0) return parameters[index];
        var parameter = Expression.Parameter(node.Type, "row" + parameters.Count);
        parameters.Add(parameter);
        bindings.Add(row.Source);
        return parameter;
    }
}

public sealed partial class NestedQueryResultBuilder<TResult>
{
    internal void MapRoot(RelationQueryExpressionValueBinding source, LambdaExpression key, LambdaExpression select)
        => MapObject(shape, source, key, select, identity, fields, true);

    delegate void CollectionMapper(FieldPath target, RelationQueryExpressionValueBinding source,
        LambdaExpression key, LambdaExpression select, PropertyInfo? order);

    void MapInline(FieldPath target, MethodCallExpression call)
    {
        var source = ProjectionBindings.InlineSource(call);
        author.RequireBindingVisible(input!.Value, source, nameof(source));
        var key = call.Arguments.Count == 2 ? ProjectionBindings.Selector(call.Arguments[0])
            : ProjectionBindings.ChildIdentity(source);
        var select = ProjectionBindings.Selector(call.Arguments[^1]);
        // Recover the marker's result type only during authoring. Both syntaxes use the
        // same typed shape registration, scalar lowering and collection assembly.
        CollectionMapper template = MapCollection<object>;
        var map = template.Method.GetGenericMethodDefinition().MakeGenericMethod(call.Method.GetGenericArguments())
            .CreateDelegate<CollectionMapper>(this);
        map(target, source, key, select, null);
    }

    internal void MapCollection<TItem>(FieldPath target, RelationQueryExpressionValueBinding source,
        LambdaExpression key, LambdaExpression select, PropertyInfo? order) where TItem : class
    {
        var item = author.ResultShape<TItem>();
        var childKey = AddSlot<string>(author.ResultValue(input!.Value, [source], key));
        List<QueryResultFieldMapping> mappings = [];
        MapObject(item, source, key, select, childKey, mappings, false);
        collections.Add(new(target, childKey, [.. mappings])
        {
            OrderBy = order == null ? null : item.ResolveMemberPath([order])
        });
    }

    void MapObject<T>(ClrAuthoringShape<T> destination, RelationQueryExpressionValueBinding source,
        LambdaExpression key, LambdaExpression select, FieldPath keySlot,
        List<QueryResultFieldMapping> mappings, bool rootObject) where T : class
    {
        if (select.Body.Type != typeof(T)) throw new ArgumentException($"Construct {typeof(T).Name} directly.");
        var property = ProjectionBindings.DirectProperty(key);
        var row = select.Parameters[0];
        foreach (var (member, value, _) in author.ExpressionLowerer.ProjectionEntries(select.Body, "rooted/project"))
        {
            var path = destination.ResolveMemberPath([member]);
            if (value is MemberExpression access && access.Expression == row && access.Member == property)
            {
                if (rootObject)
                {
                    var result = Expression.Parameter(typeof(TResult), "result");
                    Identity(Expression.Lambda<Func<TResult, string>>(Expression.Property(result, member), result));
                }
                else mappings.Add(new(keySlot, path));
                continue;
            }
            if (ProjectionBindings.IsInline(value))
            {
                if (!rootObject) throw new ArgumentException("Only root results support collections.");
                MapInline(path, (MethodCallExpression)value);
                continue;
            }
            if (ProjectionBindings.Marker<IRootedFragment>(value, "Items") is { } collection)
            {
                if (!rootObject) throw new ArgumentException("Only root results support collections.");
                collection.Map(this, path);
                continue;
            }
            var scope = new ProjectionBindings();
            var expression = scope.Bind(value, row, source);
            var slot = AddSlot(member.PropertyType, author.ResultValue(input!.Value, scope.Sources, expression));
            mappings.Add(new(slot, path));
        }
    }
}
