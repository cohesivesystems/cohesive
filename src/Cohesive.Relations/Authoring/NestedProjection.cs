using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

/// <summary>A constructor projection over the referencing rows of one declared relationship.</summary>
public sealed class QueryChildren<TParent, TSource, TChild> : IQueryChildren<TParent>
    where TParent : notnull where TSource : notnull where TChild : class
{
    readonly RelationQueryExpressionRelationship<TSource, TParent> relationship;
    readonly Expression<Func<TSource, TChild>> projection;

    internal QueryChildren(RelationQueryExpressionRelationship<TSource, TParent> relationship,
        Expression<Func<TSource, TChild>> projection)
    {
        this.relationship = relationship;
        this.projection = projection ?? throw new ArgumentNullException(nameof(projection));
    }

    /// <summary>Include this collection in a SingleOrDefault constructor. Never executes a separate query.</summary>
    public IReadOnlyList<TChild> For(TParent parent) =>
        throw new InvalidOperationException("Use For(parent) inside a query result constructor.");

    Action<NestedQueryResultBuilder<TResult>> IQueryChildren<TParent>.Join<TResult>(
        RelationQueryExpressionBoundNode<TParent> root, ref RelationQueryNodeHandle<LogicalQueryNode> tail,
        PropertyInfo target)
    {
        var author = root.Binding.Owner;
        var children = author.TraverseInverse(tail, root.Binding, relationship);
        tail = children.StructuralNode;
        var item = NestedProjection.Read(children, projection);
        var collection = NestedProjection.Target<TResult, IReadOnlyList<TChild>>(target);
        return result => result.Collection(collection, children, item.Key, item.Identity, child =>
        {
            foreach (var field in item.Fields)
                child.MapField(field.Target, children, field.Value);
        });
    }
}

// Keep each edge's types while building one joined branch, then map all fields on that final branch.
internal interface IQueryChildren<TParent> where TParent : notnull
{
    Action<NestedQueryResultBuilder<TResult>> Join<TResult>(RelationQueryExpressionBoundNode<TParent> root,
        ref RelationQueryNodeHandle<LogicalQueryNode> tail, PropertyInfo target) where TResult : class;
}

internal static class NestedProjection
{
    internal sealed record Field(PropertyInfo Target, LambdaExpression Value);
    internal sealed record Mapping<TSource, TResult>(Expression<Func<TSource, string>> Key,
        Expression<Func<TResult, string>> Identity, List<Field> Fields);

    internal static NestedQueryResultBuilder<TResult> Build<TParent, TResult>(
        RelationQueryExpressionBoundNode<TParent> root, Expression<Func<TParent, TResult>> projection)
        where TParent : notnull where TResult : class
    {
        var parent = Read(root, projection);
        var tail = root.StructuralNode;
        List<Action<NestedQueryResultBuilder<TResult>>> collections = [];
        List<Field> scalars = [];
        foreach (var field in parent.Fields)
        {
            if (Collection<TParent>(field.Value) is { } children)
                collections.Add(children.Join<TResult>(root, ref tail, field.Target));
            else
                scalars.Add(field);
        }

        var result = new NestedQueryResultBuilder<TResult>(root.Binding.Owner);
        result.Initialize(tail, root, parent.Key);
        result.Identity(parent.Identity);
        foreach (var field in scalars)
            result.MapField(field.Target, root, field.Value);
        foreach (var configure in collections) configure(result);
        return result;
    }

    internal static Mapping<TSource, TResult> Read<TSource, TResult>(
        RelationQueryExpressionBoundNode<TSource> source, Expression<Func<TSource, TResult>> projection)
        where TSource : notnull where TResult : class
    {
        var author = source.Binding.Owner;
        if (projection.Body is not NewExpression created || created.Type != typeof(TResult))
            throw new ArgumentException("Use a direct result constructor.", nameof(projection));
        var targets = author.ExpressionLowerer.ConstructorProjectionMembers(created, "nested-result/select");
        var shape = author.Clr.Shape<TSource>();
        var key = RelationQueryInMemorySources.DefaultStringIdentity(shape.Document.Graph.GetShape(shape.Id))
            ?? throw new ArgumentException($"No unambiguous string identity for {typeof(TSource).Name}. Use an explicit Key mapping.");
        var row = projection.Parameters[0];
        Expression<Func<TSource, string>>? identity = null;
        PropertyInfo? destination = null;
        List<Field> fields = [];
        for (int i = 0; i < targets.Length; i++)
        {
            var argument = created.Arguments[i];
            if (argument is MemberExpression { Member: PropertyInfo property } member && member.Expression == row
                && shape.ResolveMemberPath([property]) == FieldPath.FromField(key))
            {
                if (identity is not null)
                    throw new ArgumentException($"Project the identity '{key}' only once.", nameof(projection));
                identity = Expression.Lambda<Func<TSource, string>>(member, row);
                destination = targets[i];
            }
            else
                fields.Add(new(targets[i], Expression.Lambda(argument, row)));
        }
        if (identity is null || destination is null)
            throw new ArgumentException($"Project the identity '{key}' directly.", nameof(projection));
        return new(identity, Target<TResult, string>(destination), fields);
    }

    internal static Expression<Func<TResult, TValue>> Target<TResult, TValue>(PropertyInfo property)
    {
        var result = Expression.Parameter(typeof(TResult), "result");
        return Expression.Lambda<Func<TResult, TValue>>(Expression.Property(result, property), result);
    }

    static IQueryChildren<TParent>? Collection<TParent>(LambdaExpression value) where TParent : notnull
    {
        if (value.Body is not MethodCallExpression { Method.DeclaringType: { IsGenericType: true } type } call
            || type.GetGenericTypeDefinition() != typeof(QueryChildren<,,>)) return null;
        // Read only the compiler's local field. Never run a property getter or evaluate a captured expression.
        if (call is
            {
                Object: MemberExpression { Expression: ConstantExpression { Value: { } closure }, Member: FieldInfo field },
                Arguments: [var row]
            } && row == value.Parameters[0] && closure.GetType().IsDefined(typeof(CompilerGeneratedAttribute), false)
            && field.GetValue(closure) is IQueryChildren<TParent> children)
            return children;
        throw new ArgumentException("Use a local child projection and call For with the current parent.");
    }
}
