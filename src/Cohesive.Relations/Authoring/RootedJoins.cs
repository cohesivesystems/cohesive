using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Authoring;

/// <summary>A direct child collection. Filtering preserves the root, including when all children are excluded.</summary>
public sealed class RootedChildren<R, C> : RootedBinding<R, C> where R : notnull where C : notnull
{
    internal RootedChildren(RootedBranch<R> branch, RelationQueryExpressionBoundNode<C> child)
        : base(branch, child) { }

    /// <summary>Expand reusable declarations once in this branch, before compiling the plan.</summary>
    public TResult Include<TContext, TResult>(RootedBinding<R, TContext> context,
        RootedFragment<R, C, TContext, TResult> fragment) where TContext : notnull
    {
        ArgumentNullException.ThrowIfNull(fragment);
        if (context.Branch != Branch) throw new ArgumentException("Use a context from this rooted relation.");
        return fragment(this, context);
    }

    /// <summary>Start a composite or history lookup scoped to each child.</summary>
    public ChildLookup<R, C, T> Optional<T>() where T : class => new(this);
}

/// <summary>A reusable declaration over a collection and a binding in the same relation.
/// Return bindings or projection fragments. No callback runs during page execution.</summary>
public delegate TResult RootedFragment<R, C, TContext, out TResult>(
    RootedChildren<R, C> children, RootedBinding<R, TContext> context)
    where R : notnull where C : notnull where TContext : notnull;

/// <summary>Declare admission predicates on rooted child collections.</summary>
public static class RootedChildFilters
{
    /// <summary>Include rows where a direct Boolean property is true or false. Applied before the source limit.</summary>
    public static RootedChildren<R, C> Where<R, C>(this RootedChildren<R, C> children, Expression<Func<C, bool>> predicate)
        where R : notnull where C : class
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var branch = children.Branch;
        var positive = predicate.Body is not UnaryExpression { NodeType: ExpressionType.Not };
        var member = positive ? predicate.Body : ((UnaryExpression)predicate.Body).Operand;
        var field = RootedOperation.Member(Expression.Lambda(member, predicate.Parameters));
        if (branch.Operations.Any(op => op is ChildFilter<C>))
            throw new InvalidOperationException("Declare one filter per child source.");
        branch.Operations.Add(new ChildFilter<C>(children.Binding.Structural.Id, field, positive));
        return children;
    }
}

/// <summary>First equality of a bounded two-column left lookup.</summary>
public sealed class CompositeLookup<R, T> where R : notnull where T : class
{
    readonly RootedBranch<R> branch;
    internal CompositeLookup(RootedBranch<R> branch) => this.branch = branch;

    /// <summary>Match a field on the root or its optional target against the first lookup column.</summary>
    public CompositeLookup<R, T, A> On<A>(RelationQueryExpressionBoundNode<A> source,
        Expression<Func<A, string?>> key, Expression<Func<T, string>> column) where A : class =>
        new(branch, RootedOperation.Key(branch, source, key, column));
}

/// <summary>Second equality of a bounded two-column left lookup.</summary>
public sealed class CompositeLookup<R, T, A> where R : notnull where T : class where A : class
{
    readonly RootedBranch<R> branch;
    readonly JoinKey first;
    internal CompositeLookup(RootedBranch<R> branch, JoinKey first) => (this.branch, this.first) = (branch, first);

    /// <summary>Match a field on the child or its optional target against the second lookup column.</summary>
    public CompositeLookup<R, T, A, B> On<B>(RelationQueryExpressionBoundNode<B> source,
        Expression<Func<B, string?>> key, Expression<Func<T, string>> column) where B : class =>
        new(branch, first, RootedOperation.Key(branch, source, key, column));
}

/// <summary>Place the joined row in a child collection, preserving unmatched children.</summary>
public sealed class CompositeLookup<R, T, A, B> where R : notnull where T : class where A : class where B : class
{
    readonly RootedBranch<R> branch;
    readonly JoinKey first, second;
    internal CompositeLookup(RootedBranch<R> branch, JoinKey first, JoinKey second) =>
        (this.branch, this.first, this.second) = (branch, first, second);

    /// <summary>Correlate by the same semantic identity used for inline collections.</summary>
    public RootedBinding<R, T> For<C>(RootedChildren<R, C> children) where C : class =>
        For(children, (Expression<Func<C, string>>)ProjectionBindings.ChildIdentity(children.Binding));

    /// <summary>Correlate matches by the child identity. The target's own fields remain available unchanged.</summary>
    public RootedBinding<R, T> For<C>(RootedChildren<R, C> children,
        Expression<Func<C, string>> identity) where C : class
    {
        if (branch != children.Branch) throw new ArgumentException("Select children from the same rooted relation.");
        if (first.Column == second.Column) throw new ArgumentException("Select two distinct lookup columns.");
        var id = RootedOperation.Member(identity);
        var result = branch.Optional<C, T>(children, Expression.Lambda<Func<C, object?>>(identity.Body, identity.Parameters));
        branch.Operations.Add(new CompositeJoin<A, B, C, T>(children.Binding.Structural.Id, id,
            first, second, result.Binding.Structural.Id));
        return result;
    }
}

internal sealed record JoinKey(ValueBindingId Binding, string Member, string Column);

internal abstract record RootedOperation
{
    internal virtual ValueBindingId? Scope => null;
    internal abstract void Lower<R>(RootedJoinCompiler<R> compiler) where R : class;

    internal static JoinKey Key<R, S, T>(RootedBranch<R> branch, RelationQueryExpressionBoundNode<S> source,
        Expression<Func<S, string?>> key, Expression<Func<T, string>> column) where R : notnull where S : class
    {
        if (branch.Root.Binding.Owner != source.Binding.Owner)
            throw new ArgumentException("Use bindings from the same rooted relation.");
        return new(source.Binding.Structural.Id, Member(key), Member(column));
    }

    internal static string Member(LambdaExpression selector) =>
        selector.Body is MemberExpression { Member: PropertyInfo property } member &&
        member.Expression == selector.Parameters[0] ? property.Name :
            throw new ArgumentException("Select one direct property.", nameof(selector));
}

internal sealed record ChildFilter<C>(ValueBindingId Child, string Field, bool Positive) : RootedOperation where C : class
{
    internal override void Lower<R>(RootedJoinCompiler<R> compiler)
    {
        var flag = RootedJoinCompiler<R>.Property<C, bool>(Field);
        var exclude = Positive ? Expression.Lambda<Func<C, bool>>(Expression.Not(flag.Body), flag.Parameters) : flag;
        var children = compiler.Children(Child, exclude);
        if (!compiler.Joined.Contains(Child))
            compiler.Graph.Root.Children(children, compiler.RootKey, (_, row) => row);
    }
}

internal sealed record CompositeJoin<A, B, C, T>(ValueBindingId Child, string Identity, JoinKey First,
    JoinKey Second, ValueBindingId Result) : RootedOperation where A : class where B : class where C : class where T : class
{
    internal override ValueBindingId? Scope => Child;
    internal override void Lower<R>(RootedJoinCompiler<R> compiler) => compiler.Join(this);
}

public sealed partial class RootedRelation<TResult>
{
    internal ImmutableArray<RootedOperation> Operations { get; init; } = [];
    internal RootedInputs<R> CompileInputs<R>() where R : class
    {
        var definition = Operations.Select(op => JsonSerializer.Serialize(op, op.GetType()));
        var compiler = new RootedJoinCompiler<R>(Plan, "rooted-joins/v1/" + JsonSerializer.Serialize(definition));
        // Register filters before any path opens its source, regardless of declaration order.
        foreach (var operation in Operations)
            if (operation.Scope is { } id) compiler.Joined.Add(id);
        foreach (var operation in Operations.OrderBy(op => op.Scope.HasValue)) operation.Lower(compiler);
        return compiler.Graph;
    }
}

// Each physical relation has one source, even when several joins use the same
// binding. Only fields demanded by the projection need a second, logical binding.
internal sealed partial class RootedJoinCompiler<R>(CompiledRelationQueryPlan plan, string version) where R : class
{
    readonly Dictionary<ValueBindingId, object> sources = [];
    readonly RelationQuerySourceInputContract root = plan.InputContract.Sources.Single();
    internal RootedInputs<R> Graph { get; } = new(version);
    internal HashSet<ValueBindingId> Joined { get; } = [];
    internal Func<R, string> RootKey => Identity<R>(root.Shape).Compile();

    bool Retained(ValueBindingId binding) => plan.InputContract.Traversals.Any(t => t.Result == binding);

    RelationshipDefinition Edge(ValueBindingId binding, ValueBindingId from, RelationshipTraversalDirection direction)
    {
        // Projection slicing may bypass a source used only to form the join keys.
        var node = plan.Definition.Body.Nodes.OfType<TraverseRelationshipQueryNode>()
            .SingleOrDefault(t => t.Result == binding);
        if (node == null || node.From != from || node.Direction != direction)
            throw new ArgumentException($"Binding {binding} must be a direct {direction} traversal from {from}.");
        var edge = plan.Provenance.RelationshipCatalogDocument!.Catalog.GetRelationship(node.Relationship);
        if (edge.TargetKey is not ObservationIdentityRelationshipTargetKey)
            throw new ArgumentException("Composite join inputs require identity references.");
        return edge;
    }

    internal RootedInputs<R>.Source<C, string> Children<C>(ValueBindingId binding,
        Expression<Func<C, bool>>? exclude = null) where C : class
    {
        if (sources.TryGetValue(binding, out var existing))
            return (RootedInputs<R>.Source<C, string>)existing;
        var edge = Edge(binding, root.Binding, RelationshipTraversalDirection.Inverse);
        var children = Graph.Many(Field<C>(edge.SourceReference), exclude);
        sources.Add(binding, children);
        Graph.Supply(children);
        return children;
    }

    RootedInputs<R>.Source<S, string> Target<S>(ValueBindingId binding, RelationshipDefinition edge) where S : class
    {
        if (sources.TryGetValue(binding, out var existing))
            return (RootedInputs<R>.Source<S, string>)existing;
        var source = Graph.One(Identity<S>(edge.TargetShape));
        sources.Add(binding, source);
        if (Retained(binding)) Graph.Supply(source);
        return source;
    }

    sealed record Scope<C>(C Row, string? Left, string? Right);

    internal void Join<A, B, C, T>(CompositeJoin<A, B, C, T> join)
        where A : class where B : class where C : class where T : class
    {
        if (!Retained(join.Result))
            throw new ArgumentException("Project at least one field from the composite lookup.");
        var child = Edge(join.Child, root.Binding, RelationshipTraversalDirection.Inverse);
        var id = Identity<C>(child.SourceShape);
        if (RootedOperation.Member(id) != join.Identity)
            throw new ArgumentException("Correlate a composite lookup by the child identity.");
        var first = Property<A, string?>(join.First.Member).Compile();
        var second = Property<B, string?>(join.Second.Member).Compile();
        var rootKey = RootKey;
        var children = Children<C>(join.Child);
        RootedInputs<R>.Path<Scope<C>> path;
        if (join.First.Binding == root.Binding)
            path = Graph.Root.Children(children, rootKey, (r, c) => new Scope<C>(c, first((A)(object)r), null));
        else
        {
            var parent = Edge(join.First.Binding, root.Binding, RelationshipTraversalDirection.Forward);
            path = Graph.Root.Optional(Target<A>(join.First.Binding, parent), Field<R>(parent.SourceReference).Compile(),
                    (r, a) => new { Id = rootKey(r), Left = a == null ? null : first(a) })
                .Children(children, r => r.Id, (r, c) => new Scope<C>(c, r.Left, null));
        }
        if (join.Second.Binding != join.Child)
        {
            var target = Edge(join.Second.Binding, join.Child, RelationshipTraversalDirection.Forward);
            var reference = Field<C>(target.SourceReference).Compile();
            path = path.Optional(Target<B>(join.Second.Binding, target), x => reference(x.Row),
                (x, b) => x with { Right = b == null ? null : second(b) });
        }
        var lookup = Graph.Pair(Property<T, string>(join.First.Column), Property<T, string>(join.Second.Column));
        var childId = id.Compile();
        Graph.SupplyMatches(path.Optional(lookup,
            x => (x.Left, join.Second.Binding == join.Child ? second((B)(object)x.Row) : x.Right),
            (x, match) => new ChildMatch<T>(childId(x.Row), match)));
    }

    Expression<Func<T, string>> Identity<T>(QualifiedShapeId id)
    {
        var graph = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == id.GraphId).Graph;
        var name = RelationQueryInMemorySources.DefaultStringIdentity(graph.GetShape(id))
            ?? throw new ArgumentException($"Expected one string identity on {typeof(T)}.");
        return Field<T>(FieldPath.FromField(name));
    }

    internal static Expression<Func<T, string>> Field<T>(FieldPath path)
    {
        if (!path.TryGetDirectFieldName(out var name))
            throw new ArgumentException($"Expected a direct lookup field on {typeof(T)} at {path}.");
        var matches = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p =>
            (p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name) == name).ToArray();
        if (matches is not [var member] || member.PropertyType != typeof(string) || !member.CanRead)
            throw new ArgumentException($"Expected one readable string property on {typeof(T)} at {path}.");
        return Property<T, string>(member.Name);
    }

    internal static Expression<Func<T, V>> Property<T, V>(string name)
    {
        var row = Expression.Parameter(typeof(T));
        return Expression.Lambda<Func<T, V>>(Expression.Property(row, name), row);
    }
}
