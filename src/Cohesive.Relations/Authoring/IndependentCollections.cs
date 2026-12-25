using System.Collections.Immutable;
using Cohesive.Relations.Compilation;
using Property = System.Collections.Generic.KeyValuePair<string, Cohesive.Model.ObservationValue>;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    readonly Lazy<IndependentCollections?> independent;

    // One chain per owner, one link per input row. Prepend in reverse so each
    // chain retains provider order without allocating groups or enumerators.
    sealed class ChildPositions
    {
        readonly Dictionary<string, int> first;
        readonly int[] next;

        public ChildPositions(PageInput input, int roots)
        {
            next = new int[input.Rows.Length];
            first = new(Math.Min(roots, next.Length), StringComparer.Ordinal);
            for (var i = next.Length - 1; i >= 0; i--)
            {
                var owner = input.Owners(i).Single();
                next[i] = first.GetValueOrDefault(owner, -1);
                first[owner] = i;
            }
        }

        public int First(string owner) => first.GetValueOrDefault(owner, -1);
        public int Next(int index) => next[index];
    }

    internal readonly record struct CachedChild(int Position, ObservationValue Input, string Key, ObservationValue Row);

    // Each differential page has exactly one root. Keep only the last successful page,
    // and never mutate the previous snapshot during an attempted refresh.
    internal sealed class ProjectionCache
    {
        internal ImmutableDictionary<(int Collection, string Source), CachedChild> Rows;
        internal List<ChildSequence<(string Key, long Rank)>> Orders;
        internal readonly Dictionary<RelationQueryInputId, AcquiredInput> Inputs;

        internal ProjectionCache()
        {
            Rows = ImmutableDictionary<(int, string), CachedChild>.Empty;
            Orders = [];
            Inputs = [];
        }

        // Only published caches may be shared. A normal page projection always
        // builds fresh containers, including when it follows a parent patch.
        internal ProjectionCache(ProjectionCache prior, RelationQueryInputId input, AcquiredInput replacement)
        {
            Rows = prior.Rows;
            Orders = prior.Orders;
            Inputs = new(prior.Inputs) { [input] = replacement };
            Occurrences = prior.Occurrences;
            Reused = Rows.Count;
        }

        internal long Occurrences;
        internal int Reused;
    }

    // A left traversal can multiply the flat relation without changing any sibling's values.
    // Prove that each projected field belongs to exactly one branch before removing that product.
    sealed partial class IndependentCollections(NestedQueryResultAssembly assembly, Branch parent, Branch[] children,
        ShapeGraph graph, Shape shape, CompiledRelationQueryPlan plan)
    {
        internal static IndependentCollections? Compile(CompiledRelationQueryPlan plan)
        {
            if (plan.Definition is not RelationDefinition { Assembly: { Collections.Length: >= 1 } result }
                || plan.ExecutionSlice.RelationOutput is not { KeySite: null, Invariants.IsEmpty: true } output
                || output.Definition.Mode != RelationOutputMode.ManyPerRoot
                || plan.InputContract.Sources.Length != 1 || !plan.InputContract.Parameters.IsEmpty
                || !plan.InputContract.Expansions.IsEmpty)
                return null;

            var nodes = plan.ExecutionSlice.Nodes.Select(n => n.CanonicalNode).ToArray();
            if (nodes[0] is not SourceQueryNode root || root.Binding != output.RootBinding
                || nodes[^1] is not ProjectQueryNode project
                || plan.ExecutionSlice.Nodes.Skip(1).Where((node, i) =>
                    node.LogicalPlan.EffectiveInputs.Length != 1 || node.LogicalPlan.EffectiveInputs[0] != nodes[i].Id).Any())
                return null;

            var parent = new Branch(root.Binding);
            var branches = new Dictionary<ValueBindingId, Branch> { [root.Binding] = parent };
            for (var i = 1; i < nodes.Length - 1; i++)
            {
                if (nodes[i] is not TraverseRelationshipQueryNode { JoinKind: JoinKind.Left } traversal
                    || !branches.TryGetValue(traversal.From, out var branch))
                    return null;
                var edge = plan.InputContract.Traversals.Single(t => t.Input.Traversal == traversal.Id);
                if (edge.Input.Requirement != QueryInputRequirement.Optional
                    || edge.Definition.TargetKey is not ObservationIdentityRelationshipTargetKey
                    || !edge.Definition.SourceReference.TryGetDirectFieldName(out _))
                    return null;
                if (traversal.Direction == RelationshipTraversalDirection.Inverse)
                {
                    // An inverse chain retains exactly one root per child. A forward
                    // hop can share a parent across roots and needs general evaluation.
                    if (traversal.From != branch.Start) return null;
                    branch = new Branch(edge.Result);
                }
                else
                    branch.Lookups.Add(edge);
                branches.Add(edge.Result, branch);
            }

            var resolver = new RelationQueryShapeResolver([.. plan.Provenance.ShapeDocuments.Select(d => d.Graph)]);
            var fields = new Dictionary<FieldPath, (ValueBindingId Binding, int Index)>();
            foreach (var assignment in project.Assignments)
            {
                var source = assignment.Value;
                FieldExpr? fallback = null;
                if (source is CallExpr { Function: ExprFunctionNames.Coalesce, Arguments.Length: 2 } call)
                {
                    if (call.Arguments[1] is not FieldExpr { Binding: { } other } alternative ||
                        !alternative.Path.TryGetDirectFieldName(out _) || !branches.ContainsKey(other)) return null;
                    source = call.Arguments[0];
                    fallback = alternative;
                }
                if (source is not FieldExpr { Binding: { } binding } field
                    || !branches.TryGetValue(binding, out var branch) || !field.Path.TryGetDirectFieldName(out _)
                    || !assignment.Target.TryGetDirectFieldName(out _)
                    || !resolver.TryGetFieldContract(project.ResultShape, assignment.Target, out var contract))
                    return null;
                if (fallback?.Binding is { } right && branches[right] != branch) return null;
                fields.Add(assignment.Target, (binding, branch.Slots.Count));
                branch.Slots.Add(new(binding, field.Path, contract, fallback));
            }

            // Resolve output fields once. The grouping key can be omitted from the DTO.
            bool Map(Branch branch, FieldPath identity, IEnumerable<QueryResultFieldMapping> mappings)
            {
                if (!fields.TryGetValue(identity, out var key) || key.Binding != branch.Start) return false;
                branch.Identity = key.Index;
                foreach (var mapping in mappings)
                {
                    if (!fields.TryGetValue(mapping.Source, out var slot) || branches[slot.Binding] != branch
                        || !mapping.Target.TryGetDirectFieldName(out var name)) return false;
                    branch.Outputs.Add((name, slot.Index));
                }
                return true;
            }

            if (!Map(parent, result.Identity, result.Fields)) return null;
            var children = new List<Branch>();
            foreach (var collection in result.Collections)
            {
                if (!fields.TryGetValue(collection.Identity, out var key)) return null;
                var branch = branches[key.Binding];
                if (branch == parent || children.Contains(branch)
                    || !Map(branch, collection.Identity, collection.Fields))
                    return null;
                children.Add(branch);
            }
            if (branches.Values.Distinct().Count() != children.Count + 1) return null;
            var graph = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == result.Shape.GraphId).Graph;
            return new(result, parent, [.. children], graph, graph.GetShape(result.Shape.ShapeId), plan);
        }

        // In an optional lookup chain, only edges leaving the changed binding
        // can redirect a descendant. Equal keys preserve hits and misses alike.
        static bool StableReferences(Branch branch, ValueBindingId binding,
            ObservationValue before, ObservationValue after)
        {
            foreach (var edge in branch.Lookups)
                if (edge.From == binding && Reference(before, edge) != Reference(after, edge))
                    return false;
            return true;
        }

        // Count traversal occurrences, including repeated uses of shared targets. Tight bounds
        // still go through canonical acquisition and gap analysis.
        internal TResult[]? TryProject(Dictionary<ValueBindingId, PageInput> inputs,
            int limit, CancellationToken token, TypedPlan? typed, RootedRelation<TResult> relation,
            ProjectionCache? prior, ProjectionCache? next, Action<ObservationValue>? captureSingle)
        {
            if (next is null && children.Length == 1) return null;
            var roots = inputs[parent.Start].Rows.Materialize();
            long occurrences = (long)roots.Length * (1 + parent.Lookups.Count);
            foreach (var child in children)
                occurrences += (long)inputs[child.Start].Rows.Length * (1 + child.Lookups.Count);
            if (occurrences > limit) return null;
            var retained = next?.Rows.ToBuilder();

            token.ThrowIfCancellationRequested();
            var slots = new ObservationValue[Math.Max(parent.Slots.Count, children.Max(c => c.Slots.Count))];
            if (typed is not null)
            {
                var groups = new (AdmittedRows, ChildPositions)[children.Length];
                for (var i = 0; i < children.Length; i++)
                {
                    var input = inputs[children[i].Start];
                    groups[i] = (input.Rows, new ChildPositions(input, roots.Length));
                }
                return typed.Project(roots, groups, slots, inputs, token);
            }

            // Only the observation assembler needs per-collection field storage.
            var byOwner = children.Select(c =>
            {
                var input = inputs[c.Start];
                var positions = new ChildPositions(input, roots.Length);
                return (Input: input, Positions: positions, Fields: new PageFieldRows<Property>(c.Outputs.Count, input.Rows.Length));
            }).ToArray();
            var bound = new Dictionary<ValueBindingId, ObservationValue>();
            var targets = new Dictionary<ValueBindingId, ForwardIndex>();
            foreach (var branch in children.Prepend(parent))
                foreach (var edge in branch.Lookups)
                    targets.Add(edge.Result, new(inputs[edge.Result]));
            var parents = new PageFieldRows<Property>(parent.Outputs.Count + children.Length, roots.Length);
            var documents = new ObservationValue[roots.Length];
            var items = children.Select(_ => new NestedQueryResultAssembler.ChildCollection()).ToArray();
            var position = 0;
            foreach (var root in roots.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                if (!Read(parent, root.Value) || slots[parent.Identity].String != root.Id) return null;
                var fields = Project(parent, ref parents, children.Length);
                for (var i = 0; i < children.Length; i++)
                {
                    var branch = children[i];
                    ref var group = ref byOwner[i];
                    for (var child = group.Positions.First(root.Id); child >= 0; child = group.Positions.Next(child))
                    {
                        var source = group.Input.Rows[child];
                        // During general refresh a target may have changed independently.
                        // Only direct branches can reuse an item from its source alone.
                        if (next is not null && branch.Lookups.Count == 0 && prior is not null
                            && prior.Rows.TryGetValue((i, source.Id), out var old)
                            && ObservationChangeStructure.Same(old.Input, source.Value))
                        {
                            token.ThrowIfCancellationRequested();
                            items[i].Add(old.Key, old.Row);
                            retained!.Add((i, source.Id), new(child, source.Value, old.Key, old.Row));
                            next.Reused++;
                            continue;
                        }
                        if (!Read(branch, source.Value)) return null;
                        var key = NestedQueryResultAssembler.IdentityKey(slots[branch.Identity]);
                        if (key is null) continue;
                        var row = Project(branch, ref group.Fields, 0).Finish();
                        if (next is not null)
                        {
                            // A retained child must not pin the projection buffer of its former siblings.
                            row = ObservationValue.FromOwnedObject(new(row.Fields!, StringComparer.Ordinal));
                            retained!.Add((i, source.Id), new(child, source.Value, key, row));
                        }
                        items[i].Add(key, row);
                    }
                    var collection = assembly.Collections[i];
                    var order = prior is not null && i < prior.Orders.Count ? prior.Orders[i] : default;
                    fields.Add(collection.Target.Segments[0].Segment!, items[i].Finish(collection, order, next?.Orders));
                }
                var document = fields.Finish();
                if (!ObservationValidator.TryValidateAgainstShape(document, shape, out _, graph)) return null;
                documents[position++] = document;
            }
            if (next is not null)
            {
                next.Rows = retained!.ToImmutable();
                next.Occurrences = occurrences;
            }
            if (documents is [var single]) captureSingle?.Invoke(single);
            var results = new TResult[documents.Length];
            for (var i = 0; i < results.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                results[i] = relation.ToDto(documents[i]);
            }
            return results;

            bool Read(Branch branch, ObservationValue source)
            {
                token.ThrowIfCancellationRequested();
                bound[branch.Start] = source;
                foreach (var edge in branch.Lookups)
                {
                    var from = bound[edge.From];
                    var key = from.Kind == ObservationValueKind.Null ? null : Reference(from, edge);
                    bound[edge.Result] = targets[edge.Result].ResolveOptional(key);
                }
                for (var i = 0; i < branch.Slots.Count; i++)
                {
                    var slot = branch.Slots[i];
                    var input = bound[slot.Binding];
                    var value = ObservationValue.Null;
                    if (input.Kind != ObservationValueKind.Null && !input.TryGetField(slot.Path, out value))
                        return false;
                    if (value.Kind is ObservationValueKind.Null or ObservationValueKind.Undefined &&
                        slot.Fallback is { Binding: { } other } alternative)
                    {
                        value = ObservationValue.Null;
                        var right = bound[other];
                        if (right.Kind != ObservationValueKind.Null && !right.TryGetField(alternative.Path, out value))
                            return false;
                    }
                    if (!slot.Contract.IsSatisfiedByConstant(value)) return false;
                    slots[i] = value;
                }
                return true;
            }

            ProjectedRow Project(Branch branch, ref PageFieldRows<Property> rows, int collections)
            {
                var row = new ProjectedRow(ref rows, branch.Outputs.Count + collections);
                foreach (var (name, index) in branch.Outputs)
                    row.Add(name, NestedQueryResultAssembler.RequireField(slots[index]));
                return row;
            }
        }

        // Reserve the final row before reading children, which overwrite the projection slots.
        // Wide objects keep dictionary lookup instead of an unbounded linear search.
        struct ProjectedRow
        {
            readonly Dictionary<string, ObservationValue>? wide;
            readonly Property[] buffer;
            readonly int offset;
            int count;

            internal ProjectedRow(ref PageFieldRows<Property> rows, int width)
            {
                if (width <= SmallObservationFields.ProjectionLimit)
                    (buffer, offset) = rows.Take();
                else
                {
                    buffer = [];
                    wide = new(width, StringComparer.Ordinal);
                }
            }

            internal void Add(string name, ObservationValue value)
            {
                if (wide is not null) wide.Add(name, value);
                else buffer[offset + count++] = new(name, value);
            }

            internal readonly ObservationValue Finish() => wide is not null
                ? ObservationValue.FromOwnedObject(wide)
                : ObservationValue.FromObject(SmallObservationFields.FromOwnedProperties(buffer, count, offset));
        }
    }

    sealed class Branch(ValueBindingId start)
    {
        internal int Identity { get; set; }
        internal List<(string Name, int Index)> Outputs { get; } = [];
        internal ValueBindingId Start => start;
        internal List<RelationQueryTraversalInputContract> Lookups { get; } = [];
        internal List<Slot> Slots { get; } = [];
    }

    sealed record Slot(ValueBindingId Binding, FieldPath Path, ValueContract Contract, FieldExpr? Fallback);
}
