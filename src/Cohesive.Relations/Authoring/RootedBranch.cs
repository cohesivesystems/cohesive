using System.Linq.Expressions;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

public sealed partial class RelationQueryExpressionAuthoring
{
    /// <summary>Start a single-root branch with optional left traversals and inferred relationship IDs.</summary>
    public RootedBranch<T> Rooted<T>(Expression<Func<T, string>> key) where T : notnull => new(this, key);
}

/// <summary>Tracks the joined rowset separately from each edge's typed parent. All edges lower through
/// the existing expression author. Use explicit traversal authoring for required or non-left joins.</summary>
public sealed class RootedBranch<TRoot> where TRoot : notnull
{
    internal IRootedPair? Pair { get; set; }
    readonly RelationQueryExpressionAuthoring author;
    readonly Expression<Func<TRoot, string>> key;
    RelationQueryNodeHandle<LogicalQueryNode> tail;

    internal RootedBranch(RelationQueryExpressionAuthoring author, Expression<Func<TRoot, string>> key)
    {
        this.author = author;
        this.key = key ?? throw new ArgumentNullException(nameof(key));
        Root = author.Source<TRoot>();
        tail = Root.StructuralNode;
    }

    /// <summary>The root binding, also available after traversing other sources.</summary>
    public RelationQueryExpressionBoundNode<TRoot> Root { get; }

    /// <summary>Include zero or more children by their reference to the root.</summary>
    public RelationQueryExpressionBoundNode<TChild> Children<TChild>(Expression<Func<TChild, object?>> owner)
        where TChild : notnull
        => Children(Root, owner);

    /// <summary>Include children of an earlier binding. Their collection groups by the original root.</summary>
    public RelationQueryExpressionBoundNode<TChild> Children<TParent, TChild>(
        RelationQueryExpressionBoundNode<TParent> parent, Expression<Func<TChild, object?>> owner)
        where TParent : notnull where TChild : notnull
    {
        ArgumentNullException.ThrowIfNull(parent);
        var child = author.TraverseInverse(tail, parent.Binding, author.Relationship<TChild, TParent>(owner),
            requirement: QueryInputRequirement.Optional);
        tail = child.StructuralNode;
        return child;
    }

    /// <summary>Include an optional target referenced by the root.</summary>
    public RelationQueryExpressionBoundNode<T> Optional<T>(Expression<Func<TRoot, object?>> reference)
        where T : notnull => Optional<TRoot, T>(Root, reference);

    /// <summary>Include an optional target referenced by an earlier binding.</summary>
    public RelationQueryExpressionBoundNode<T> Optional<TParent, T>(RelationQueryExpressionBoundNode<TParent> parent,
        Expression<Func<TParent, object?>> reference) where TParent : notnull where T : notnull
    {
        ArgumentNullException.ThrowIfNull(parent);
        var target = author.Traverse(tail, parent.Binding, author.Relationship<TParent, T>(reference),
            requirement: QueryInputRequirement.Optional);
        tail = target.StructuralNode;
        return target;
    }

    /// <summary>Project the current branch grouped by the original root key.</summary>
    public NestedQueryResultBuilder<TResult> Project<TResult>() where TResult : class
    {
        var result = new NestedQueryResultBuilder<TResult>(author) { Pair = Pair };
        result.Initialize(tail, Root, key);
        return result;
    }
}
