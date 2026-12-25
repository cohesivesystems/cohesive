using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    internal bool TryPatchParent(InputEdit? edit, RootedPageSources sources, ProjectionCache prior,
        out ProjectionCache next, out ObservationChange delta)
    {
        next = prior;
        delta = ObservationValue.Changes.Identity;
        if (edit is not { Before: { } before, After: { } after } || before.Id != after.Id
            || prior.Orders.Count == 0 || NeedsEvaluationTelemetry
            || independent.Value is not { } projection
            || !prior.Inputs.TryGetValue(edit.Input, out var input)
            || input.Rows is not [var row] || row.Id != before.Id
            || !ObservationChangeStructure.Same(row.Value, before.Value)
            || !projection.TryParentChange(edit.Input, before.Value, after.Value, out delta))
            return false;

        // Preserve the same binding contract even when this step needs no provider.
        if (!ValidPageReaders(sources.Readers)) return false;

        next = new(prior, edit.Input, new(input.Keys, new([(after.Id, after.Value)])));
        return true;
    }

    sealed partial class IndependentCollections
    {
        static readonly Lazy<HashSet<string>> Text = new(RootedDtoProjection<TResult>.DirectTextMembers);

        // IndependentCollections already proves that child outputs cannot depend on
        // parent lookups. Downstream targets remain valid only while their keys are stable.
        internal bool TryParentChange(RelationQueryInputId input, ObservationValue before,
            ObservationValue after, out ObservationChange delta)
        {
            delta = ObservationValue.Changes.Identity;
            var edge = parent.Lookups.FirstOrDefault(e => e.Input.Id == input);
            if (edge is null || !StableReferences(parent, edge.Result, before, after)
                || !shape.Constraints.IsEmpty || Text.Value.Count == 0)
                return false;

            var changes = new List<(string, ObservationChange)>();
            foreach (var (name, index) in parent.Outputs)
            {
                var slot = parent.Slots[index];
                // A patch cannot determine the winner without the other image.
                if (slot.Fallback is { } fallback && (slot.Binding == edge.Result || fallback.Binding == edge.Result))
                    return false;
                if (slot.Binding != edge.Result) continue;
                if (!before.TryGetField(slot.Path, out var old) || !after.TryGetField(slot.Path, out var value))
                    return false;
                if (ObservationChangeStructure.Same(old, value)) continue;
                if (!Text.Value.Contains(name) || value.Kind != ObservationValueKind.String
                    || !slot.Contract.IsSatisfiedByConstant(value)
                    || shape.Fields.FirstOrDefault(f => f.Name.Value == name) is not
                        { Cardinality: FieldCardinality.Single, Constraints.IsEmpty: true,
                          Type: ScalarTypeRef { Kind: ScalarTypeKind.String, Format: PrimitiveFormat.None } })
                    return false;
                changes.Add((name, new ObservationChange.Replace(value)));
            }
            delta = ObservationChange.Edit([.. changes]);
            return true;
        }
    }
}
