using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Authoring;

/// <summary>A unique two-column lookup and its optional text payload. Select direct properties.</summary>
public sealed record PairText<T>(Expression<Func<T, string>> First, Expression<Func<T, string>> Second,
    Expression<Func<T, string?>> Value) where T : class;

/// <summary>The effective text for a child identity after resolving its contextual override.</summary>
public sealed record ResolvedText(string Id, string? Value);

/// <summary>Author a contextual field on a rooted collection.</summary>
public static class RootedTextExtensions
{
    /// <summary>Prefer a pair's value over the child target's fallback. Both the root target and
    /// child target must exist to request a pair. Empty text is a value. The optional child
    /// exclusion applies before bounding reads and independently to both change images.</summary>
    public static RelationQueryExpressionBoundNode<ResolvedText> ResolveText<R, C, A, B, P>(
        this RootedBranch<R> branch, RelationQueryExpressionBoundNode<C> children, Expression<Func<C, string>> id,
        RelationQueryExpressionBoundNode<A> context, RelationQueryExpressionBoundNode<B> target,
        Expression<Func<B, string?>> fallback, PairText<P> overrides, Expression<Func<C, bool>>? exclude = null)
        where R : class where C : class where A : class where B : class where P : class
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (branch.Pair != null) throw new NotSupportedException("Only one contextual text lookup per relation is supported.");
        if (context.Binding.Owner != branch.Root.Binding.Owner || target.Binding.Owner != branch.Root.Binding.Owner ||
            children.Binding.Owner != branch.Root.Binding.Owner)
            throw new ArgumentException("Use bindings from the same rooted relation.");
        var pair = new PairDefinition(children.Binding.Structural.Id, context.Binding.Structural.Id,
            target.Binding.Structural.Id, Member(id), Member(fallback), Member(overrides.First),
            Member(overrides.Second), Member(overrides.Value), exclude == null ? null : Member(exclude));
        var result = branch.Optional<C, ResolvedText>(children,
            Expression.Lambda<Func<C, object?>>(id.Body, id.Parameters));
        branch.Pair = new PairPlan<R, C, A, B, P>(pair);
        return result;
    }

    static string Member(LambdaExpression selector) =>
        selector.Body is MemberExpression { Member: PropertyInfo property } member &&
        member.Expression == selector.Parameters[0] ? property.Name :
            throw new ArgumentException("Select one direct property.", nameof(selector));
}

internal sealed record PairDefinition(ValueBindingId Children, ValueBindingId Context, ValueBindingId Target,
    string ChildId, string Fallback, string First, string Second, string Value, string? Exclude);

internal interface IRootedPair { }
internal interface IRootedPair<R> : IRootedPair where R : class
{
    RootedInputs<R> Compile(CompiledRelationQueryPlan plan);
}

public sealed partial class RootedRelation<TResult>
{
    internal IRootedPair? Pair { get; init; }
}

// Resolve references from the compiled edges. The only additional definition is the
// pair and its value policy. The provider receives the same bounded graph as Derive.
internal sealed class PairPlan<R, C, A, B, P>(PairDefinition pair) : IRootedPair<R>
    where R : class where C : class where A : class where B : class where P : class
{
    public RootedInputs<R> Compile(CompiledRelationQueryPlan plan)
    {
        var root = plan.InputContract.Sources.Single();
        RelationshipDefinition Edge(ValueBindingId binding, ValueBindingId from,
            RelationshipTraversalDirection direction)
        {
            // A target used only by this lookup is absent from the projection slice.
            // Resolve it against the authored body and keep its physical change route.
            var node = plan.Definition.Body.Nodes.OfType<TraverseRelationshipQueryNode>()
                .SingleOrDefault(t => t.Result == binding);
            if (node == null || node.From != from || node.Direction != direction)
                throw new ArgumentException("Expected a root context, direct children and a child target.");
            var edge = plan.Provenance.RelationshipCatalogDocument!.Catalog.GetRelationship(node.Relationship);
            if (edge.TargetKey is not ObservationIdentityRelationshipTargetKey)
                throw new ArgumentException("Pair components require identity lookups.");
            return edge;
        }
        var child = Edge(pair.Children, root.Binding, RelationshipTraversalDirection.Inverse);
        var context = Edge(pair.Context, root.Binding, RelationshipTraversalDirection.Forward);
        var target = Edge(pair.Target, pair.Children, RelationshipTraversalDirection.Forward);
        Expression<Func<T, string>> Identity<T>(QualifiedShapeId id)
        {
            var graph = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == id.GraphId).Graph;
            var name = RelationQueryInMemorySources.DefaultStringIdentity(graph.GetShape(id))
                ?? throw new ArgumentException($"Expected one string identity on {typeof(T)}.");
            return Field<T>(FieldPath.FromField(name));
        }
        var childId = Identity<C>(child.SourceShape);
        if (((MemberExpression)childId.Body).Member.Name != pair.ChildId)
            throw new ArgumentException("Resolve text by the child identity.");
        var graph = new RootedInputs<R>("pair-text/v1/" + JsonSerializer.Serialize(pair));
        var parents = graph.One(Identity<A>(context.TargetShape));
        var children = graph.Many(Field<C>(child.SourceReference),
            pair.Exclude == null ? null : Property<C, bool>(pair.Exclude));
        var targets = graph.One(Identity<B>(target.TargetShape));
        var pairs = graph.Pair(Property<P, string>(pair.First), Property<P, string>(pair.Second));
        var parentKey = parents.First.Compile();
        var targetKey = targets.First.Compile();
        var reference = Field<C>(target.SourceReference).Compile();
        var id = childId.Compile();
        var value = Property<P, string?>(pair.Value).Compile();
        var fallback = Property<B, string?>(pair.Fallback).Compile();
        var rootId = Identity<R>(root.Shape).Compile();
        var rows = graph.Root
            .Optional(parents, Field<R>(context.SourceReference).Compile(),
                (root, parent) => new { Owner = rootId(root), Key = parent == null ? null : parentKey(parent) })
            .Children(children, row => row.Owner,
                (row, item) => new { Parent = row.Key, Item = item })
            .Optional(targets, row => reference(row.Item),
                (row, site) => new { row.Parent, Id = id(row.Item), Site = site })
            .Optional(pairs, row => (row.Parent, row.Site == null ? null : targetKey(row.Site)),
                (row, match) => new ResolvedText(row.Id,
                    (match == null ? null : value(match)) ?? (row.Site == null ? null : fallback(row.Site))));
        // Project only retained bindings. Physical reads and reverse memberships
        // still include both resolved targets even if their fields are never copied.
        if (plan.InputContract.Traversals.Any(t => t.Result == pair.Context))
            graph.Supply(parents);
        graph.Supply(children);
        if (plan.InputContract.Traversals.Any(t => t.Result == pair.Target))
            graph.Supply(targets);
        graph.Supply(rows);
        return graph;
    }

    static Expression<Func<T, string>> Field<T>(FieldPath path)
    {
        if (!path.TryGetDirectFieldName(out var name))
            throw new ArgumentException("Contextual lookups require direct fields.");
        var member = typeof(T).GetProperties().Single(p =>
            (p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name) == name);
        return Property<T, string>(member.Name);
    }

    static Expression<Func<T, V>> Property<T, V>(string name)
    {
        var row = Expression.Parameter(typeof(T));
        return Expression.Lambda<Func<T, V>>(Expression.Property(row, name), row);
    }
}
