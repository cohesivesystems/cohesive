using System.Collections.Immutable;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;

namespace Cohesive.Adapters.Postgres;

internal sealed record SourceQuery(string Single, string Multiple)
{
    // Derived execution hint. Keep it out of the serialized view revision.
    internal bool DirectOwner { get; init; }
}

public sealed partial class PostgresRootedTables<TRoot>
{
    bool sourceLookups;
    readonly HashSet<Type> selected = [];

    /// <summary>Find current owners via the root table and at most one bound intermediate table.
    /// Unsupported paths retain stored dependencies. Requires indexed source keys, stable mappings
    /// and reliable delivery of every owner change including both images of a move. A delayed event
    /// can leave the previous owner stale until that event arrives. Rebuild before switching writers.</summary>
    public PostgresRootedTables<TRoot> UseSourceLookups() => UseSourceLookups(false);

    bool separateDocuments;

    /// <summary>As UseSourceLookups(), optionally isolate documents when every traversal
    /// can use source lookups. Initialize and rebuild before switching writers.
    /// Mixed plans continue to use the standard document and dependency tables.</summary>
    public PostgresRootedTables<TRoot> UseSourceLookups(bool separateDocuments)
    {
        if (built) throw new InvalidOperationException("The view is already bound.");
        sourceLookups = true;
        this.separateDocuments = separateDocuments;
        return this;
    }

    /// <summary>Request current-owner routing for a particular traversal only. Repeat for each
    /// indexed input. The delivery requirements of UseSourceLookups apply to every selected input.
    /// Unsupported paths still use persisted dependencies.</summary>
    public PostgresRootedTables<TRoot> UseSourceLookup<T>() where T : class
    {
        if (built) throw new InvalidOperationException("The view is already bound.");
        if (typeof(T) == typeof(TRoot)) throw new ArgumentException("Root changes already use their identity.");
        selected.Add(typeof(T));
        return this;
    }

    sealed record TableBinding(string Table, string Lookup, Dictionary<string, string> Fields);

    static string? Column(Dictionary<string, string> fields, FieldPath path) =>
        path.TryGetDirectFieldName(out var name) && fields.TryGetValue(name, out var column) && column.Length > 0
            ? column : null;

    ImmutableSortedDictionary<string, SourceQuery> CompileSourceQueries<TDocument>(
        RootedRelation<TDocument> relation, Dictionary<string, string> rootFields) where TDocument : class
    {
        var queries = ImmutableSortedDictionary.CreateBuilder<string, SourceQuery>(StringComparer.Ordinal);
        if (composition != null)
            queries.AddRange(composition.HistoryQueries);
        if ((!sourceLookups && selected.Count == 0) || Column(rootFields, relation.ChangeRoute<TRoot>().Key) != key)
            return queries.ToImmutable();

        var contract = relation.Plan.InputContract;
        var root = contract.Sources.Single().Binding;
        var parents = contract.Traversals.ToDictionary(edge => edge.Result);
        var requested = selected.Select(t => relation.ChangeRoute(t).Input).ToHashSet();
        var bound = tables.Select(t => (Route: relation.ChangeRoute(t.Key), t.Value.Binding))
            .Where(t => Column(t.Binding.Fields, t.Route.Key) == t.Binding.Lookup)
            .ToDictionary(t => t.Route.Input, t => t.Binding);
        var id = $"r.{Quote(key)}";
        foreach (var edge in contract.Traversals)
        {
            // A single reverse SQL path cannot cover every owner of a shared input.
            if (relation.SharesLookup(edge.ResultShape) ||
                (parents.TryGetValue(edge.From, out var parentEdge) && relation.SharesLookup(parentEdge.ResultShape)))
                continue;
            if (!sourceLookups && !requested.Contains(edge.Input.Id)) continue;
            var from = $"{Quote(schema)}.{Quote(table)} r";
            var cursor = $"{id}>$1";
            var owner = id;
            var alias = "r";
            var fields = rootFields;
            if (edge.From != root)
            {
                if (!parents.TryGetValue(edge.From, out var parent) || parent.From != root ||
                    !bound.TryGetValue(parent.Input.Id, out var binding) ||
                    edge.Input.Direction == RelationshipTraversalDirection.Inverse)
                    continue;
                var join = $"p.{Quote(binding.Lookup)}";
                if (parent.Input.Direction == RelationshipTraversalDirection.Inverse)
                {
                    // Seek on both sides. Otherwise a merge join can restart one scan on every page.
                    join += " collate \"C\"";
                    cursor += $" and {join}>$1";
                }
                else
                {
                    if (Column(rootFields, parent.Definition.SourceReference) is not { } reference) continue;
                    owner = $"r.{Quote(reference)}";
                }
                from += $" join {Quote(schema)}.{Quote(binding.Table)} p on {join}={owner}";
                fields = binding.Fields;
                alias = "p";
            }

            // The final target need not exist. Its referencing field identifies even a late insert.
            var lookup = id;
            if (edge.Input.Direction != RelationshipTraversalDirection.Inverse)
            {
                if (Column(fields, edge.Definition.SourceReference) is not { } column) continue;
                lookup = $"{alias}.{Quote(column)}";
            }
            string Page(string parameter) => $"select distinct {id} from {from} " +
                $"where {lookup}={parameter} and {cursor} order by {id} limit $3";
            queries.Add(edge.Input.Id.Value, new(Page("$2"), Page("any($2)"))
                { DirectOwner = edge.From == root && edge.Input.Direction == RelationshipTraversalDirection.Inverse });
        }
        return queries.ToImmutable();
    }
}
