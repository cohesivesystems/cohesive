using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    readonly Lazy<IndependentCollections?> independent;

    // A left traversal can multiply the flat relation without changing any sibling's values.
    // Prove that each projected field belongs to exactly one branch before removing that product.
    sealed class IndependentCollections(NestedQueryResultAssembly assembly, Branch parent, Branch[] children,
        ShapeGraph graph, Shape shape)
    {
        internal static IndependentCollections? Compile(CompiledRelationQueryPlan plan)
        {
            if (plan.Definition is not RelationDefinition { Assembly: { Collections.Length: >= 2 } result }
                || plan.ExecutionSlice.RelationOutput is not { KeySite: null, Invariants.IsEmpty: true } output
                || output.Definition.Mode != RelationOutputMode.ManyPerRoot
                || plan.InputContract.Sources.Length != 1 || !plan.InputContract.Parameters.IsEmpty
                || !plan.InputContract.Expansions.IsEmpty)
                return null;

            var nodes = plan.ExecutionSlice.Nodes.Select(n => n.CanonicalNode).ToArray();
            if (nodes[0] is not SourceQueryNode root || root.Binding != output.RootBinding
                || nodes[^1] is not ProjectQueryNode project
                || nodes.Skip(1).Where((node, i) => node.Inputs.Length != 1 || node.Inputs[0] != nodes[i].Id).Any())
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
                    if (traversal.From != root.Binding) return null;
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
                if (assignment.Value is not FieldExpr { Binding: { } binding } field
                    || !branches.TryGetValue(binding, out var branch) || !field.Path.TryGetDirectFieldName(out _)
                    || !assignment.Target.TryGetDirectFieldName(out _)
                    || !resolver.TryGetFieldContract(project.ResultShape, assignment.Target, out var contract))
                    return null;
                fields.Add(assignment.Target, (binding, branch.Slots.Count));
                branch.Slots.Add(new(binding, field.Path, contract));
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
            return new(result, parent, [.. children], graph, graph.GetShape(result.Shape.ShapeId));
        }

        // Count traversal occurrences, including repeated uses of shared targets. Tight bounds
        // and missing forward targets go through canonical acquisition and gap analysis.
        internal ObservationValue[]? TryProject(Dictionary<ValueBindingId, PageInput> inputs,
            int limit, CancellationToken token)
        {
            var roots = inputs[parent.Start].Rows;
            long occurrences = (long)roots.Length * (1 + parent.Lookups.Count);
            foreach (var child in children)
                occurrences += (long)inputs[child.Start].Rows.Length * (1 + child.Lookups.Count);
            if (occurrences > limit) return null;

            var targets = new Dictionary<ValueBindingId, (PageInput Input, Dictionary<string, int> Index)>();
            foreach (var branch in children.Prepend(parent))
                foreach (var edge in branch.Lookups)
                {
                    var input = inputs[edge.Result];
                    var rows = input.Rows;
                    var index = new Dictionary<string, int>(rows.Length, StringComparer.Ordinal);
                    for (var i = 0; i < rows.Length; i++) index.Add(rows[i].Id, i);
                    targets.Add(edge.Result, (input, index));
                }
            // Group positions, keeping each admitted value in its original snapshot.
            var byOwner = children.Select(c =>
            {
                var input = inputs[c.Start];
                var positions = Enumerable.Range(0, input.Rows.Length)
                    .ToLookup(i => input.Owners(i).Single(), StringComparer.Ordinal);
                return (Input: input, Positions: positions);
            }).ToArray();
            token.ThrowIfCancellationRequested();
            var bound = new Dictionary<ValueBindingId, ObservationValue>();
            // All slots of the current branch are overwritten before use. Only the final
            // dictionaries escape the page, so concurrent readers never share scratch state.
            var slots = new ObservationValue[Math.Max(parent.Slots.Count, children.Max(c => c.Slots.Count))];
            var documents = new ObservationValue[roots.Length];
            var items = children.Select(_ => new NestedQueryResultAssembler.ChildCollection()).ToArray();
            var position = 0;
            foreach (var root in roots.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                if (!Read(parent, root.Value) || slots[parent.Identity].String != root.Id) return null;
                var fields = Project(parent, children.Length);
                for (var i = 0; i < children.Length; i++)
                {
                    var branch = children[i];
                    var (input, positions) = byOwner[i];
                    foreach (var child in positions[root.Id])
                    {
                        if (!Read(branch, input.Rows[child].Value)) return null;
                        var key = NestedQueryResultAssembler.IdentityKey(slots[branch.Identity]);
                        if (key is not null)
                            items[i].Add(key, ProjectChild(branch));
                    }
                }
                var document = NestedQueryResultAssembler.Finish(assembly, fields, items);
                if (!ObservationValidator.TryValidateAgainstShape(document, shape, out _, graph)) return null;
                documents[position++] = document;
            }
            return documents;

            bool Read(Branch branch, ObservationValue source)
            {
                token.ThrowIfCancellationRequested();
                bound[branch.Start] = source;
                foreach (var edge in branch.Lookups)
                {
                    var key = Reference(bound[edge.From], edge);
                    var (input, index) = targets[edge.Result];
                    if (key is null || !index.TryGetValue(key, out var target)) return false;
                    bound[edge.Result] = input.Rows[target].Value;
                }
                for (var i = 0; i < branch.Slots.Count; i++)
                {
                    var slot = branch.Slots[i];
                    if (!bound[slot.Binding].TryGetField(slot.Path, out var value)
                        || !slot.Contract.IsSatisfiedByConstant(value)) return false;
                    slots[i] = value;
                }
                return true;
            }

            ObservationValue ProjectChild(Branch branch)
            {
                if (branch.Outputs.Count > SmallObservationFields.JsonFieldLimit)
                    return ObservationValue.FromOwnedObject(Project(branch, 0));

                var fields = new KeyValuePair<string, ObservationValue>[branch.Outputs.Count];
                for (var i = 0; i < fields.Length; i++)
                {
                    var (name, index) = branch.Outputs[i];
                    fields[i] = new(name, NestedQueryResultAssembler.RequireField(slots[index]));
                }
                return ObservationValue.FromObject(SmallObservationFields.FromOwnedProperties(fields, fields.Length));
            }

            Dictionary<string, ObservationValue> Project(Branch branch, int collections)
            {
                var values = new Dictionary<string, ObservationValue>(branch.Outputs.Count + collections, StringComparer.Ordinal);
                foreach (var (name, index) in branch.Outputs)
                    NestedQueryResultAssembler.AddField(values, name, slots[index]);
                return values;
            }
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

    sealed record Slot(ValueBindingId Binding, FieldPath Path, ValueContract Contract);
}
