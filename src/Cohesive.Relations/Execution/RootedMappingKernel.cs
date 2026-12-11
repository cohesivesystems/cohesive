using System.Collections.Immutable;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Execution;

// A physical projection compiled from direct root-owned lookups and one terminal child collection.
// Inputs have already passed canonical shape admission. No mutable CLR object is captured for replay.
sealed class RootedMappingKernel
{
    sealed record Edge(RelationQueryTraversalInputContract Contract, string Key);
    readonly record struct Read(int Binding, string Field);
    readonly record struct Write(string Target, Read Read);
    sealed record Filter(Read Requested, Read Actual);
    static readonly WeakPreparationCache<CompiledRelationQueryPlan, RootedMappingKernel?> cache = new();

    readonly Edge[] forwards;
    readonly Edge inverse;
    readonly Filter? filter;
    readonly Read identity;
    readonly Read childIdentity;
    readonly Write[] parentFields;
    readonly Write[] childFields;
    readonly string collection;
    readonly bool[] allowNull;
    readonly ShapeGraph graph;
    readonly Shape shape;

    RootedMappingKernel(Edge[] forwards, Edge inverse, Filter? filter, Read identity, Read childIdentity,
        Write[] parentFields, Write[] childFields, string collection, bool[] allowNull, ShapeGraph graph, Shape shape)
    {
        this.forwards = forwards;
        this.inverse = inverse;
        this.filter = filter;
        this.identity = identity;
        this.childIdentity = childIdentity;
        this.parentFields = parentFields;
        this.childFields = childFields;
        this.collection = collection;
        this.allowNull = allowNull;
        this.graph = graph;
        this.shape = shape;
    }

    internal static RootedMappingKernel? For(CompiledRelationQueryPlan plan) => cache.Get(plan, Compile);

    static RootedMappingKernel? Compile(CompiledRelationQueryPlan plan)
    {
        if (plan.Definition is not RelationDefinition { Assembly: { Collections.Length: 1 } assembly }
            || plan.ExecutionSlice.RelationOutput is not { KeySite: null, Invariants.IsEmpty: true } terminal
            || terminal.Definition.Mode != RelationOutputMode.ManyPerRoot
            || plan.InputContract.Sources.Length != 1 || !plan.InputContract.Parameters.IsEmpty
            || !plan.InputContract.Expansions.IsEmpty)
            return null;
        var nodes = plan.ExecutionSlice.Nodes.Select(n => n.CanonicalNode).ToArray();
        if (nodes.Length < 3 || nodes[0] is not SourceQueryNode root || root.Binding != terminal.RootBinding
            || nodes[^1] is not ProjectQueryNode project || nodes[^2] is not TraverseRelationshipQueryNode last
            || last.Direction != RelationshipTraversalDirection.Inverse
            || nodes.Skip(1).Where((n, i) => n.Inputs.Length != 1 || n.Inputs[0] != nodes[i].Id).Any())
            return null;

        var bindings = new Dictionary<ValueBindingId, int> { [root.Binding] = 0 };
        List<Edge> edges = [];
        Filter? filter = null;
        Read? Field(Expr expr) => expr is FieldExpr { Binding: { } id } f && bindings.TryGetValue(id, out var slot)
            && f.Path.TryGetDirectFieldName(out var name) ? new(slot, name) : null;
        for (var i = 1; i < nodes.Length - 1; i++)
        {
            if (nodes[i] is FilterQueryNode predicate)
            {
                // Optional string equality on the root and an already resolved required lookup.
                if (i != nodes.Length - 3 || predicate.Predicate is not BinaryExpr
                    {
                        Operator: BinaryOperator.Or,
                        Left: BinaryExpr { Operator: BinaryOperator.Eq, Right: ConstantExpr { Value.Kind: ObservationValueKind.Null } } test,
                        Right: BinaryExpr { Operator: BinaryOperator.Eq } equal
                    }
                    || Field(test.Left) is not { Binding: 0 } requested || Field(equal.Right) != requested
                    || Field(equal.Left) is not { } actual || actual.Binding == 0
                    || edges[actual.Binding - 1].Contract.Input.Requirement != QueryInputRequirement.Required)
                    return null;
                filter = new(requested, actual);
                continue;
            }
            if (nodes[i] is not TraverseRelationshipQueryNode traversal || traversal.From != root.Binding
                || traversal.JoinKind != JoinKind.Left
                || (traversal.Direction == RelationshipTraversalDirection.Inverse) != (i == nodes.Length - 2))
                return null;
            var contract = plan.InputContract.Traversals.Single(t => t.Input.Traversal == traversal.Id);
            if (contract.Definition.TargetKey is not ObservationIdentityRelationshipTargetKey
                || !contract.Definition.SourceReference.TryGetDirectFieldName(out var key))
                return null;
            bindings.Add(contract.Result, bindings.Count);
            edges.Add(new(contract, key));
        }
        if (edges.Count == 0 || edges[^1].Contract.Input.Requirement != QueryInputRequirement.Optional)
            return null;

        Dictionary<FieldPath, Read> slots = [];
        foreach (var assignment in project.Assignments)
        {
            if (!assignment.Target.TryGetDirectFieldName(out _) || Field(assignment.Value) is not { } read)
                return null;
            slots.Add(assignment.Target, read);
        }
        var group = assembly.Collections[0];
        if (!slots.TryGetValue(assembly.Identity, out var identity) || identity.Binding != 0
            || !slots.TryGetValue(group.Identity, out var childIdentity) || childIdentity.Binding != edges.Count
            || !group.Target.TryGetDirectFieldName(out var collection))
            return null;

        Write[]? Writes(ImmutableArray<QueryResultFieldMapping> mappings, bool children)
        {
            List<Write> writes = [];
            foreach (var mapping in mappings)
            {
                if (!mapping.Target.TryGetDirectFieldName(out var target) || !slots.TryGetValue(mapping.Source, out var read)
                    || (read.Binding == edges.Count) != children)
                    return null;
                writes.Add(new(target, read));
            }
            return writes.ToArray();
        }
        if (Writes(assembly.Fields, false) is not { } parents || Writes(group.Fields, true) is not { } children)
            return null;

        // Only substitute a missing optional target when all of its demanded effects are nullable
        // fields projected from that target. Row membership, filters and other effects use full evaluation.
        var dependencies = RelationQueryCompiledPlanIndex.For(plan).Dependencies;
        var resolver = new RelationQueryShapeResolver([.. plan.Provenance.ShapeDocuments.Select(d => d.Graph)]);
        var nullable = new bool[edges.Count - 1];
        for (var i = 0; i < nullable.Length; i++)
        {
            var edge = edges[i].Contract;
            nullable[i] = edge.Input.Requirement == QueryInputRequirement.Optional
                && dependencies[edge.Input.Id].Impacts.All(impact =>
                    impact.Requirement == QueryInputRequirement.Optional && impact.Output.Field is { } field
                    && slots.TryGetValue(field.Path, out var slot) && slot.Binding == i + 1
                    && resolver.TryGetTargetExpectation(impact.Output.Shape, field.Path, out var expected)
                    && expected.Value?.IsSatisfiedByConstant(ObservationValue.Null) == true);
        }
        var graph = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == assembly.Shape.GraphId).Graph;
        return new([.. edges.SkipLast(1)], edges[^1], filter, identity, childIdentity, parents, children,
            collection, nullable, graph, graph.GetShape(assembly.Shape.ShapeId));
    }

    internal bool TryMap(List<(string Id, Observation Value)> roots, RelationQueryInMemorySources sources,
        int limit, CancellationToken token, out ObservationValue[] values)
    {
        values = [];
        var children = sources.Snapshot(inverse.Contract.Input.Id);
        // Bound all potentially acquired occurrences, including one positive read allowance per stage.
        if (!sources.HasScopedChildren(inverse.Contract.Input.Id)
            || (long)roots.Count * (forwards.Length + 1) + children.Length + forwards.Length + 1 > limit)
            return false;
        var indexes = forwards.Select(edge => sources.Snapshot(edge.Contract.Input.Id)
            .ToDictionary(row => row.Id, row => row.Value, StringComparer.Ordinal)).ToArray();
        var byOwner = new Dictionary<string, List<ObservationValue>>(StringComparer.Ordinal);
        foreach (var (_, value) in children)
        {
            token.ThrowIfCancellationRequested();
            if (!value.TryGetProperty(inverse.Key, out var key) || key.String is not { } owner)
                return false;
            if (!byOwner.TryGetValue(owner, out var list)) byOwner.Add(owner, list = []);
            list.Add(value);
        }

        List<ObservationValue> output = new(roots.Count);
        var row = new ObservationValue[forwards.Length + 2];
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            row[0] = root.Value.Value;
            if (Get(row, identity).String != root.Id) return false;
            for (int i = 0; i < forwards.Length; i++)
            {
                if (!root.Value.TryGetField(forwards[i].Key, out var key)) return false;
                if (key.Kind == ObservationValueKind.Null && allowNull[i]) row[i + 1] = ObservationValue.Null;
                else if (key.Kind != ObservationValueKind.String || !indexes[i].TryGetValue(key.String!, out row[i + 1]))
                    return false;
            }
            if (filter is { } f)
            {
                var requested = Get(row, f.Requested);
                var actual = Get(row, f.Actual);
                if (requested.Kind is not (ObservationValueKind.String or ObservationValueKind.Null)
                    || actual.Kind is not (ObservationValueKind.String or ObservationValueKind.Null)) return false;
                if (requested.Kind != ObservationValueKind.Null && !requested.Equals(actual)) continue;
            }

            var parent = Project(row, parentFields);
            if (parent is null) return false;
            var items = new SortedDictionary<string, ObservationValue>(StringComparer.Ordinal);
            if (byOwner.TryGetValue(root.Id, out var matches))
            {
                foreach (var match in matches)
                {
                    token.ThrowIfCancellationRequested();
                    row[^1] = match;
                    if (Get(row, childIdentity).String is not { } id || string.IsNullOrWhiteSpace(id)
                        || Project(row, childFields) is not { } fields || !items.TryAdd(id, ObservationValue.FromObject(fields)))
                        return false;
                }
            }
            parent.Add(collection, ObservationValue.FromArray([.. items.Values]));
            var nested = ObservationValue.FromObject(parent);
            if (!ObservationValidator.TryValidateAgainstShape(nested, shape, out _, graph)) return false;
            output.Add(nested);
        }
        values = output.ToArray();
        return true;
    }

    static ObservationValue Get(ObservationValue[] row, Read field) =>
        row[field.Binding].Kind == ObservationValueKind.Null ? ObservationValue.Null
        : row[field.Binding].TryGetProperty(field.Field, out var value) ? value : ObservationValue.Undefined;

    static Dictionary<string, ObservationValue>? Project(ObservationValue[] row, Write[] writes)
    {
        var fields = new Dictionary<string, ObservationValue>(writes.Length, StringComparer.Ordinal);
        foreach (var write in writes)
        {
            var value = Get(row, write.Read);
            if (value.Kind == ObservationValueKind.Undefined) return null;
            fields.Add(write.Target, value);
        }
        return fields;
    }
}
