using System.Linq.Expressions;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

public sealed partial class RelationQueryExpressionAuthoring
{
    /// <summary>Start a single-root branch with optional left traversals and inferred relationship IDs.</summary>
    public RootedBranch<T> Rooted<T>(Expression<Func<T, string>> key) where T : notnull => new(this, key);
}

/// <summary>A binding that can start further forward and inverse traversals on its rooted branch.</summary>
public class RootedBinding<TRoot, T> : RelationQueryExpressionBoundNode<T>, IRootedRow
    where TRoot : notnull where T : notnull
{
    internal RootedBinding(RootedBranch<TRoot> branch, RelationQueryExpressionBoundNode<T> node)
        : base(node.StructuralNode, node.Binding, node.RelationRoot) => Branch = branch;

    internal RootedBranch<TRoot> Branch { get; }

    RelationQueryExpressionValueBinding IRootedRow.Source => Binding;

    /// <summary>Reference a joined row inside a rooted projection expression only.</summary>
    public T Row => throw new InvalidOperationException("Row is a projection marker.");

    /// <summary>Project children inline inside Project, grouping by the source's string identity.</summary>
    public IReadOnlyList<TItem> Select<TItem>(Expression<Func<T, TItem>> select) where TItem : class
        => throw new InvalidOperationException("Select is a rooted projection marker. Use ProjectMany for a fragment.");

    /// <summary>Project children inline using an explicit direct string property as the grouping key.</summary>
    public IReadOnlyList<TItem> Select<TItem>(Expression<Func<T, string>> key,
        Expression<Func<T, TItem>> select) where TItem : class
        => throw new InvalidOperationException("Select is a rooted projection marker. Use ProjectMany for a fragment.");

    /// <summary>Describe a reusable collection grouped by the source's string identity.</summary>
    public RootedCollection<TItem> ProjectMany<TItem>(Expression<Func<T, TItem>> select) where TItem : class
        => new(Binding, ProjectionBindings.ChildIdentity(Binding), select);

    /// <summary>Describe a distinct child collection with a direct string identity.</summary>
    public RootedCollection<TItem> ProjectMany<TItem>(Expression<Func<T, string>> key,
        Expression<Func<T, TItem>> select) where TItem : class => new(Binding, key, select);

    // Append to the current rowset, even when the caller revisits an earlier sibling.
    /// <summary>Follow an optional reference on this binding.</summary>
    public RootedBinding<TRoot, TTarget> Optional<TTarget>(Expression<Func<T, object?>> reference)
        where TTarget : notnull => Branch.Optional<T, TTarget>(this, reference);

    /// <summary>Follow an inverse reference to this binding, retaining the original root owner.</summary>
    public RootedBinding<TRoot, TChild> Children<TChild>(Expression<Func<TChild, object?>> owner)
        where TChild : notnull => Branch.Children<T, TChild>(this, owner);
}

/// <summary>Tracks the joined rowset separately from each edge's typed parent. All edges lower through
/// the existing expression author. Use explicit traversal authoring for required or non-left joins.</summary>
public sealed class RootedBranch<TRoot> where TRoot : notnull
{
    internal List<RootedOperation> Operations { get; } = [];
    readonly RelationQueryExpressionAuthoring author;
    readonly Expression<Func<TRoot, string>> key;
    RelationQueryNodeHandle<LogicalQueryNode> tail;

    internal RootedBranch(RelationQueryExpressionAuthoring author, Expression<Func<TRoot, string>> key)
    {
        this.author = author;
        this.key = key ?? throw new ArgumentNullException(nameof(key));
        Root = new(this, author.Source<TRoot>());
        tail = Root.StructuralNode;
    }

    /// <summary>The root binding, also available after traversing other sources.</summary>
    public RootedBinding<TRoot, TRoot> Root { get; }

    /// <summary>Include zero or more children by their reference to the root.</summary>
    public RootedChildren<TRoot, TChild> Children<TChild>(Expression<Func<TChild, object?>> owner)
        where TChild : notnull
        => new(this, TraverseChildren(Root, owner));

    /// <summary>Include children of an earlier binding. Their collection groups by the original root.</summary>
    public RootedBinding<TRoot, TChild> Children<TParent, TChild>(
        RelationQueryExpressionBoundNode<TParent> parent, Expression<Func<TChild, object?>> owner)
        where TParent : notnull where TChild : notnull
        => new(this, TraverseChildren(parent, owner));

    RelationQueryExpressionBoundNode<TChild> TraverseChildren<TParent, TChild>(
        RelationQueryExpressionBoundNode<TParent> parent, Expression<Func<TChild, object?>> owner)
        where TParent : notnull where TChild : notnull
    {
        ArgumentNullException.ThrowIfNull(parent);
        var child = author.TraverseInverse(tail, parent.Binding, author.Relationship<TChild, TParent>(owner),
            requirement: QueryInputRequirement.Optional);
        tail = child.StructuralNode;
        return child;
    }

    /// <summary>Start an optional composite lookup. Declare two key equalities and the child scope.</summary>
    public CompositeLookup<TRoot, T> Optional<T>() where T : class => new(this);

    /// <summary>Include an optional target referenced by the root.</summary>
    public RootedBinding<TRoot, T> Optional<T>(Expression<Func<TRoot, object?>> reference)
        where T : notnull => Optional<TRoot, T>(Root, reference);

    /// <summary>Include an optional target referenced by an earlier binding.</summary>
    public RootedBinding<TRoot, T> Optional<TParent, T>(RelationQueryExpressionBoundNode<TParent> parent,
        Expression<Func<TParent, object?>> reference) where TParent : notnull where T : notnull
    {
        ArgumentNullException.ThrowIfNull(parent);
        var target = author.Traverse(tail, parent.Binding, author.Relationship<TParent, T>(reference),
            requirement: QueryInputRequirement.Optional);
        tail = target.StructuralNode;
        return new(this, target);
    }

    /// <summary>Map a DTO initializer or record constructor, including captured Row and Items markers.</summary>
    public NestedQueryResultBuilder<TResult> Project<TResult>(Expression<Func<TRoot, TResult>> select)
        where TResult : class
    {
        ArgumentNullException.ThrowIfNull(select);
        var result = Project<TResult>();
        result.MapRoot(Root.Binding, key, select);
        return result;
    }

    /// <summary>Project the current branch grouped by the original root key.</summary>
    public NestedQueryResultBuilder<TResult> Project<TResult>() where TResult : class
    {
        var result = new NestedQueryResultBuilder<TResult>(author) { Operations = [.. Operations] };
        result.Initialize(tail, Root, key);
        return result;
    }
}
