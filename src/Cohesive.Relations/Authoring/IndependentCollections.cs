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
            var fields = new Dictionary<FieldPath, ValueBindingId>();
            foreach (var assignment in project.Assignments)
            {
                if (assignment.Value is not FieldExpr { Binding: { } binding } field
                    || !branches.TryGetValue(binding, out var branch) || !field.Path.TryGetDirectFieldName(out _)
                    || !assignment.Target.TryGetDirectFieldName(out var name)
                    || !resolver.TryGetFieldContract(project.ResultShape, assignment.Target, out var contract))
                    return null;
                branch.Slots.Add(new(name, binding, field.Path, contract));
                fields.Add(assignment.Target, binding);
            }

            bool Local(Branch branch, QueryResultFieldMapping field) =>
                fields.TryGetValue(field.Source, out var binding) && branches[binding] == branch;

            if (fields[result.Identity] != root.Binding || !result.Fields.All(f => Local(parent, f)))
                return null;
            var children = new List<Branch>();
            foreach (var collection in result.Collections)
            {
                var binding = fields[collection.Identity];
                var branch = branches[binding];
                if (branch == parent || branch.Start != binding || children.Contains(branch)
                    || !collection.Fields.All(f => Local(branch, f)))
                    return null;
                children.Add(branch);
            }
            if (branches.Values.Distinct().Count() != children.Count + 1) return null;
            var graph = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == result.Shape.GraphId).Graph;
            return new(result, parent, [.. children], graph, graph.GetShape(result.Shape.ShapeId));
        }

        // Count traversal occurrences, including repeated uses of shared targets. Tight bounds
        // and missing forward targets go through canonical acquisition and gap analysis.
        internal ObservationValue[]? TryProject(Dictionary<ValueBindingId, List<PageRow>> inputs,
            int limit, CancellationToken token)
        {
            var roots = inputs[parent.Start];
            long occurrences = (long)roots.Count * (1 + parent.Lookups.Count);
            foreach (var child in children)
                occurrences += (long)inputs[child.Start].Count * (1 + child.Lookups.Count);
            if (occurrences > limit) return null;

            var targets = new Dictionary<ValueBindingId, Dictionary<string, PageRow>>();
            foreach (var branch in children.Prepend(parent))
                foreach (var edge in branch.Lookups)
                    targets.Add(edge.Result, inputs[edge.Result].ToDictionary(r => r.Id, StringComparer.Ordinal));
            // Attach records exactly one owner for each direct inverse row. Forward rows may be shared.
            var byOwner = children.Select(c => inputs[c.Start].ToLookup(r => r.Roots.Single(), StringComparer.Ordinal)).ToArray();
            token.ThrowIfCancellationRequested();
            var bound = new Dictionary<ValueBindingId, ObservationValue>();
            var documents = new ObservationValue[roots.Count];
            var position = 0;
            foreach (var root in roots.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                if (!Project(parent, root, out var row) || !row.TryGetField(assembly.Identity, out var id)
                    || id.String != root.Id) return null;
                var fields = NestedQueryResultAssembler.Project(row, assembly.Fields, assembly.Collections.Length);
                var items = new SortedDictionary<string, ObservationValue>[children.Length];
                for (var i = 0; i < children.Length; i++)
                {
                    items[i] = new(StringComparer.Ordinal);
                    foreach (var child in byOwner[i][root.Id])
                    {
                        if (!Project(children[i], child, out var slots)) return null;
                        NestedQueryResultAssembler.AddChild(assembly.Collections[i], slots, items[i]);
                    }
                }
                var document = NestedQueryResultAssembler.Finish(assembly, fields, items);
                if (!ObservationValidator.TryValidateAgainstShape(document, shape, out _, graph)) return null;
                documents[position++] = document;
            }
            return documents;

            bool Project(Branch branch, PageRow source, out ObservationValue row)
            {
                token.ThrowIfCancellationRequested();
                row = default;
                bound[branch.Start] = source.Value;
                foreach (var edge in branch.Lookups)
                {
                    // Compilation admits only optional left edges. Overwrite every binding,
                    // including missing intermediates, so a prior sibling cannot supply a value.
                    var from = bound[edge.From];
                    var key = from.Kind == ObservationValueKind.Null ? null : Reference(from, edge);
                    bound[edge.Result] = key is not null && targets[edge.Result].TryGetValue(key, out var target)
                        ? target.Value
                        : ObservationValue.Null;
                }
                var values = new Dictionary<string, ObservationValue>(branch.Slots.Count, StringComparer.Ordinal);
                foreach (var slot in branch.Slots)
                {
                    var input = bound[slot.Binding];
                    var value = ObservationValue.Null;
                    if (input.Kind != ObservationValueKind.Null && !input.TryGetField(slot.Path, out value))
                        return false;
                    if (!slot.Contract.IsSatisfiedByConstant(value)) return false;
                    values.Add(slot.Name, value);
                }
                row = ObservationValue.FromOwnedObject(values);
                return true;
            }
        }
    }

    sealed class Branch(ValueBindingId start)
    {
        internal ValueBindingId Start => start;
        internal List<RelationQueryTraversalInputContract> Lookups { get; } = [];
        internal List<Slot> Slots { get; } = [];
    }

    sealed record Slot(string Name, ValueBindingId Binding, FieldPath Path, ValueContract Contract);
}
