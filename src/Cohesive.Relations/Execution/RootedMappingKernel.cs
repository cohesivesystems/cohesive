using System.Collections.Immutable;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Execution;

// A physical projection compiled from direct root-owned lookups and one terminal child collection.
// Inputs have already passed canonical shape admission. No mutable CLR object is captured for replay.
sealed class RootedMappingKernel<TResult> where TResult : class
{
    sealed record Edge(RelationQueryTraversalInputContract Contract, Read Key);

    readonly record struct Read(int Binding, string Field, ObservationLayout Layout, int Ordinal)
    {
        internal ObservationValue Fetch(ObservationValue value)
        {
            if (value.Kind == ObservationValueKind.Null) return ObservationValue.Null;
            // Ordinals are local to the layout instance. Other snapshots still resolve by wire name.
            if (value.Fields is OrdinalObservationFields fields && ReferenceEquals(fields.Layout, Layout))
                return fields.TryGetField(Ordinal, out var item) ? item : ObservationValue.Undefined;
            return value.TryGetProperty(Field, out var other) ? other : ObservationValue.Undefined;
        }
    }

    readonly record struct Write(string Target, Read Read);
    sealed record Filter(Read Requested, Read Actual);
    static readonly WeakPreparationCache<CompiledRelationQueryPlan, RootedMappingKernel<TResult>?> cache = new();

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
    readonly RootedDtoProjection<TResult>? typed;
    internal bool UsesTypedConstruction => typed is not null;
    readonly record struct StagedRow(ObservationValue[] Fields, ObservationValue[][] Items);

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
        typed = RootedDtoProjection<TResult>.Prepare(graph, shape, collection,
            [.. parentFields.Select(f => f.Target)], [.. childFields.Select(f => f.Target)]);
    }

    internal static RootedMappingKernel<TResult>? For(CompiledRelationQueryPlan plan) => cache.Get(plan, Compile);

    static RootedMappingKernel<TResult>? Compile(CompiledRelationQueryPlan plan)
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

        ObservationLayout LayoutFor(QualifiedShapeId shape)
        {
            var graph = plan.Provenance.ShapeDocuments.Single(document => document.Graph.Id == shape.GraphId).Graph;
            return ObservationLayout.Create(new GraphShapeId(graph, shape.ShapeId));
        }

        var bindings = new Dictionary<ValueBindingId, int> { [root.Binding] = 0 };
        List<ObservationLayout> layouts = [LayoutFor(plan.InputContract.Sources[0].Shape)];
        List<Edge> edges = [];
        Filter? filter = null;

        Read? BindRead(int binding, string name) => layouts[binding].TryGetOrdinal(name, out var ordinal)
            ? new(binding, name, layouts[binding], ordinal) : null;
        Read? Field(Expr expr) => expr is FieldExpr { Binding: { } id } f && bindings.TryGetValue(id, out var slot)
            && f.Path.TryGetDirectFieldName(out var name) ? BindRead(slot, name) : null;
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
            var target = layouts.Count;
            bindings.Add(contract.Result, target);
            layouts.Add(LayoutFor(contract.ResultShape));
            var keyBinding = traversal.Direction == RelationshipTraversalDirection.Inverse ? target : 0;
            if (BindRead(keyBinding, key) is not { } keyRead) return null;
            edges.Add(new(contract, keyRead));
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
        int limit, CancellationToken token, Func<ObservationValue, TResult> materialize, string? childOrderField, out TResult[] values)
    {
        values = [];
        var orderSlot = -1;
        if (childOrderField is not null)
            orderSlot = Array.FindIndex(childFields, field => field.Target == childOrderField);
        if (childOrderField is not null && (orderSlot < 0 || typed is null)) return false;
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
            if (inverse.Key.Fetch(value).String is not { } owner)
                return false;
            if (!byOwner.TryGetValue(owner, out var list)) byOwner.Add(owner, list = []);
            list.Add(value);
        }

        // No DTO constructor or setter runs until every root has passed admission.
        List<StagedRow>? staged = typed is null ? null : new(roots.Count);
        List<ObservationValue>? portable = typed is null ? new(roots.Count) : null;
        var row = new ObservationValue[forwards.Length + 2];
        var childOrder = orderSlot < 0 ? null : new ChildOrderBuffer();
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            row[0] = root.Value.Value;
            if (Get(row, identity).String != root.Id) return false;
            for (int i = 0; i < forwards.Length; i++)
            {
                var key = forwards[i].Key.Fetch(row[0]);
                if (key.Kind == ObservationValueKind.Undefined) return false;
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

            var fields = ReadFields(row, parentFields);
            if (typed is null ? HasUndefined(fields) : !typed.AcceptParent(fields)) return false;
            var items = Array.Empty<ObservationValue[]>();
            if (byOwner.TryGetValue(root.Id, out var matches))
            {
                var keys = childOrder is null ? new string[matches.Count] : null;
                childOrder?.Begin(matches.Count);
                items = new ObservationValue[matches.Count][];
                for (var i = 0; i < matches.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    row[^1] = matches[i];
                    if (Get(row, childIdentity).String is not { } id || string.IsNullOrWhiteSpace(id)) return false;
                    if (keys is not null) keys[i] = id;
                    items[i] = ReadFields(row, childFields);
                    if (typed is null ? HasUndefined(items[i]) : !typed.AcceptChild(items[i])) return false;
                    if (childOrder is not null && !childOrder.TrySet(i, id, items[i][orderSlot])) return false;
                }
                if (keys is not null)
                {
                    Array.Sort(keys, items, StringComparer.Ordinal);
                    for (var i = 1; i < keys.Length; i++)
                        if (keys[i] == keys[i - 1]) return false;
                }
                else childOrder!.Sort(items);
            }

            if (staged is not null) staged.Add(new(fields, items));
            else
            {
                var nested = BuildObservation(fields, items);
                if (!ObservationValidator.TryValidateAgainstShape(nested, shape, out _, graph)) return false;
                portable!.Add(nested);
            }
        }

        values = new TResult[staged?.Count ?? portable!.Count];
        for (var i = 0; i < values.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            values[i] = staged is null ? materialize(portable![i]) : typed!.Construct(staged[i].Fields, staged[i].Items);
        }
        return true;
    }

    // Scratch is owned by one call and reused across parents. Duplicate identity checks span
    // the entire group, since equal identities may have different numeric sort keys.
    sealed class ChildOrderBuffer
    {
        const int SmallGroup = 16;
        (long Number, string Id)[] keys = [];
        HashSet<string>? identities;
        bool large;

        internal void Begin(int count)
        {
            if (keys.Length < count) keys = new (long, string)[count];
            large = count > SmallGroup;
            if (large)
            {
                identities ??= new(StringComparer.Ordinal);
                identities.Clear();
            }
        }

        internal bool TrySet(int i, string id, ObservationValue value)
        {
            if (!value.TryGetInt64(out var number)) return false;
            if (large)
            {
                if (!identities!.Add(id)) return false;
            }
            else
            {
                for (var j = 0; j < i; j++)
                    if (keys[j].Id == id) return false;
            }
            keys[i] = (number, id);
            return true;
        }

        internal void Sort(ObservationValue[][] items)
        {
            if (large)
            {
                Array.Sort(keys, items, 0, items.Length, Comparer);
                return;
            }
            for (var i = 1; i < items.Length; i++)
            {
                var key = keys[i];
                var item = items[i];
                var j = i;
                while (j > 0 && Compare(keys[j - 1], key) > 0)
                {
                    keys[j] = keys[j - 1];
                    items[j] = items[j - 1];
                    j--;
                }
                keys[j] = key;
                items[j] = item;
            }
        }

        static int Compare((long Number, string Id) left, (long Number, string Id) right)
        {
            var numeric = left.Number.CompareTo(right.Number);
            return numeric != 0 ? numeric : string.CompareOrdinal(left.Id, right.Id);
        }

        static readonly IComparer<(long Number, string Id)> Comparer =
            Comparer<(long Number, string Id)>.Create(Compare);
    }

    ObservationValue BuildObservation(ObservationValue[] fields, ObservationValue[][] items)
    {
        var parent = NamedFields(parentFields, fields);
        var children = new ObservationValue[items.Length];
        for (var i = 0; i < items.Length; i++)
            children[i] = ObservationValue.FromObject(NamedFields(childFields, items[i]));
        parent.Add(collection, ObservationValue.FromArray([.. children]));
        return ObservationValue.FromObject(parent);
    }

    static Dictionary<string, ObservationValue> NamedFields(Write[] writes, ObservationValue[] values)
    {
        var fields = new Dictionary<string, ObservationValue>(writes.Length, StringComparer.Ordinal);
        for (var i = 0; i < writes.Length; i++) fields.Add(writes[i].Target, values[i]);
        return fields;
    }

    static bool HasUndefined(ObservationValue[] values) => Array.Exists(values, static v => v.Kind == ObservationValueKind.Undefined);

    static ObservationValue[] ReadFields(ObservationValue[] row, Write[] writes)
    {
        var values = new ObservationValue[writes.Length];
        for (var i = 0; i < writes.Length; i++) values[i] = Get(row, writes[i].Read);
        return values;
    }

    static ObservationValue Get(ObservationValue[] row, Read field) =>
        field.Fetch(row[field.Binding]);
}
