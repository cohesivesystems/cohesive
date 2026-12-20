using System.Collections.Immutable;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    // Keys include misses and empty inverse groups. Only the currently reachable inputs
    // survive into the next snapshot, since detached rows no longer receive changes.
    internal sealed record AcquiredInput(HashSet<string> Keys,
        ChildSequence<(string Id, ObservationValue Value)> Items)
    {
        internal ImmutableArray<(string Id, ObservationValue Value)> Rows => Items.Array;
    }

    internal sealed record Image(string Key, string Id, ObservationValue Value);
    internal sealed record InputEdit(RelationQueryInputId Input, Image? Before, Image? After);

    internal InputEdit? AdmitEdit<T>(RootedChangeRoute route, T? before, T? after) where T : class
    {
        if (route.Direction is null) return null;
        Image Admit(T row)
        {
            var (key, id, value) = changeAdmission.Value.AdmitTraversal(route, row);
            return new(key, id, value);
        }

        return new(route.Input, before is null ? null : Admit(before),
            after is null ? null : Admit(after));
    }

    static ImmutableArray<(string Id, ObservationValue Value)> RefreshInput(
        RelationQueryTraversalInputContract edge, AcquiredInput prior, InputEdit? edit,
        Dictionary<string, PageOwners> requests, ImmutableArray<(string Id, ObservationValue Value)> fetched,
        RootedPageLimits limits, CancellationToken token)
    {
        var inverse = edge.Input.Direction == RelationshipTraversalDirection.Inverse;
        string? Key((string Id, ObservationValue Value) row) => inverse ? Reference(row.Value, edge) : row.Id;

        if (edit?.Input != edge.Input.Id) edit = null;
        if (edit is null && prior.Keys.SetEquals(requests.Keys) && fetched.IsEmpty)
            return prior.Rows;

        var rows = ImmutableArray.CreateBuilder<(string Id, ObservationValue Value)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add((string Id, ObservationValue Value) row)
        {
            if (!ids.Add(row.Id))
                throw new ArgumentException($"Duplicate identity '{row.Id}' for input '{edge.Input.Id.Value}'.");
            if (rows.Count >= limits.SourceRows || rows.Count >= limits.ExecutionRows)
                throw new InvalidOperationException($"Input '{edge.Input.Id.Value}' exceeded the source row limit.");
            rows.Add(row);
        }

        // A change can affect only one side of an owner move on this page.
        var remove = edit?.Before;
        if (remove is not null && !prior.Keys.Contains(remove.Key)) remove = null;
        foreach (var row in prior.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (remove is not null && row.Id == remove.Id)
            {
                if (!ObservationChangeStructure.Same(row.Value, remove.Value))
                    throw new ArgumentException("Traversal before image does not match this snapshot.", nameof(edit));
                remove = null;
                continue;
            }
            if (Key(row) is { } key && requests.ContainsKey(key)) Add(row);
        }
        if (remove is not null)
            throw new ArgumentException("Traversal before image is missing from this snapshot.", nameof(edit));

        if (edit?.After is { } added && requests.ContainsKey(added.Key) && prior.Keys.Contains(added.Key))
            Add((added.Id, added.Value));
        foreach (var row in fetched)
        {
            token.ThrowIfCancellationRequested();
            if (Key(row) is not { } key || prior.Keys.Contains(key) || !requests.ContainsKey(key))
                throw new InvalidOperationException($"Reader for {edge.Input.Id.Value} returned an unrequested key.");
            Add(row);
        }
        return rows.DrainToImmutable();
    }
}
