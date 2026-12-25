using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    internal bool TryPatchChild(InputEdit edit, RootedPageSources sources, ProjectionCache prior,
        RootedPageLimits limits, out ProjectionCache next, out ObservationChange delta)
    {
        next = prior;
        delta = ObservationValue.Changes.Identity;
        return prior.Orders.Count != 0 && !NeedsEvaluationTelemetry && ValidPageReaders(sources.Readers)
            && independent.Value is { } projection
            && projection.TryChildChange(edit, prior, limits, out next, out delta);
    }

    sealed partial class IndependentCollections
    {
        sealed record DirectChild(int Index, string Field, string Identity, TypeRef Type, string? Rank);
        readonly Lazy<Dictionary<RelationQueryInputId, DirectChild>> directChildren =
            new(() => PrepareChildren(plan, children, assembly, shape, graph));

        // Only the child itself may supply the visible collection key.
        static Dictionary<RelationQueryInputId, DirectChild> PrepareChildren(CompiledRelationQueryPlan plan,
            Branch[] children, NestedQueryResultAssembly assembly, Shape shape, ShapeGraph graph)
        {
            var result = new Dictionary<RelationQueryInputId, DirectChild>();
            if (!shape.Constraints.IsEmpty) return result;
            for (int i = 0; i < children.Length; i++)
            {
                var branch = children[i];
                var edge = plan.InputContract.Traversals.Single(t => t.Result == branch.Start);
                // A local edit cannot refresh downstream memberships or resolve a second operand.
                if (branch.Slots.Any(slot => slot.Fallback is not null)
                    || plan.InputContract.Traversals.Any(t => t.From == branch.Start
                        && t.Input.Direction == RelationshipTraversalDirection.Inverse))
                    continue;
                var source = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == edge.ResultShape.GraphId)
                    .Graph.GetShape(edge.ResultShape.ShapeId);
                var collection = assembly.Collections[i];
                var identity = branch.Outputs.FirstOrDefault(o => o.Index == branch.Identity).Name;
                if (identity is null || branch.Slots[branch.Identity].Binding != branch.Start
                    || !collection.Target.TryGetDirectFieldName(out var field)
                    || !branch.Slots[branch.Identity].Path.TryGetDirectFieldName(out var id)
                    || RelationQueryInMemorySources.DefaultStringIdentity(source) != id
                    || shape.Fields.FirstOrDefault(f => f.Name.Value == field) is not
                        { Cardinality: FieldCardinality.Many, Constraints.IsEmpty: true, Type: NamedTypeRef element }
                    || !graph.TryGetType(element.TypeId, out var definition)
                    || definition is not TypeDefinition.Structural child || !child.Constraints.IsEmpty)
                    continue;

                if (!RootedDtoProjection<TResult>.DirectChildren(field, child)) continue;
                result.Add(edge.Input.Id, new(i, field, identity, element, collection.OrderBy?.Segments[0].Segment));
            }
            return result;
        }

        internal bool TryChildChange(InputEdit edit, ProjectionCache prior, RootedPageLimits limits,
            out ProjectionCache next, out ObservationChange delta)
        {
            next = prior;
            delta = ObservationValue.Changes.Identity;
            if (!directChildren.Value.TryGetValue(edit.Input, out var child)) return false;
            var input = prior.Inputs[edit.Input];
            var rows = input.Items;
            var order = prior.Orders[child.Index];
            var before = edit.Before is { } b && input.Keys.Contains(b.Key) ? b : null;
            var after = edit.After is { } a && input.Keys.Contains(a.Key) ? a : null;
            if (order.Length != rows.Length || (before is null && after is null)
                || (before is not null && after is not null && before.Id != after.Id)) return false;

            var branch = children[child.Index];
            // Acquiring or detaching a target also changes reverse dependencies.
            // Re-enter ordinary evaluation for inserts, removals and key changes.
            if (branch.Lookups.Count != 0 && (before is null || after is null
                || !StableReferences(branch, branch.Start, before.Value, after.Value)))
                return false;

            var key = (before ?? after!).Id;
            var index = prior.Rows;
            var found = index.TryGetValue((child.Index, key), out var old);
            if (found != (before is not null) || (found && !ObservationChangeStructure.Same(old.Input, before!.Value)))
                return false; // Ordinary admission diagnoses stale images and duplicate inserts.

            var size = rows.Length + (found ? -1 : 0) + (after is null ? 0 : 1);
            var occurrences = prior.Occurrences + size - rows.Length;
            if (size > limits.SourceRows || occurrences > limits.ExecutionRows) return false;
            long Rank(ObservationValue row) => child.Rank is null ? 0 : row.GetProperty(child.Rank).GetInt64();

            int? from = null, to = null;
            if (found)
            {
                from = Search(order, (key, Rank(old.Row)));
                if (from < 0) return false;
            }

            ObservationChange change;
            (string Key, long Rank) sortKey = default;
            if (after is null)
            {
                // Admission order is private. Fill the hole with the last source row
                // so only its position needs updating in the persistent index.
                index = index.Remove((child.Index, key));
                var last = rows[^1];
                if (last.Id != key)
                {
                    var moved = (child.Index, last.Id);
                    index = index.SetItem(moved, index[moved] with { Position = old.Position });
                }
                if (old.Position != rows.Length - 1)
                    rows = rows.Splice(old.Position, old.Position, last);
                rows = rows.Splice(rows.Length - 1, null, default);
                change = new ObservationChange.Remove();
            }
            else
            {
                var fields = new Dictionary<string, ObservationValue>(StringComparer.Ordinal);
                foreach (var (name, slotIndex) in branch.Outputs)
                {
                    var slot = branch.Slots[slotIndex];
                    if (slot.Binding != branch.Start)
                    {
                        fields.Add(name, old.Row.GetProperty(name));
                        continue;
                    }
                    if (!after.Value.TryGetField(slot.Path, out var value)
                        || !slot.Contract.IsSatisfiedByConstant(value)) return false;
                    fields.Add(name, NestedQueryResultAssembler.RequireField(value));
                }
                var row = ObservationValue.FromOwnedObject(fields);
                if (!ObservationValidator.TryValidateAgainstType(row, child.Type, out _, graph)) return false;
                sortKey = (key, Rank(row));
                var position = Search(order, sortKey);
                if (position < 0)
                {
                    position = ~position;
                    if (from < position) position--;
                }
                to = position;
                var source = found ? old.Position : rows.Length;
                rows = rows.Splice(found ? source : null, source, (key, after.Value));
                index = index.SetItem((child.Index, key), new(source, after.Value, key, row));
                change = found ? ObservationValue.Changes.Diff(old.Row, row) : new ObservationChange.Replace(row);
            }

            var updated = from is int current && from == to && order[current] == sortKey
                ? order : order.Splice(from, to, sortKey);
            next = new(prior, edit.Input, new(input.Keys, rows))
            {
                Rows = index, Occurrences = occurrences, Reused = prior.Rows.Count - (found ? 1 : 0),
                Orders = [.. prior.Orders]
            };
            next.Orders[child.Index] = updated;
            if (change is not ObservationChange.Unchanged)
                delta = ObservationChange.Edit((child.Field, new ObservationChange.Collection(child.Identity,
                    order.Length, [new(key, from, to, change)])));
            return true;
        }

        static readonly IComparer<(string Key, long Rank)> OrderComparer =
            Comparer<(string Key, long Rank)>.Create(NestedQueryResultAssembler.ChildCollection.Compare);

        static int Search(ChildSequence<(string Key, long Rank)> order, (string Key, long Rank) item) =>
            order.Search(item, OrderComparer);
    }
}
