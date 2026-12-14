using System.Text.Json;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRootedTables<TRoot>
{
    // Keep root columns first for name-based mapping. Appended columns have fixed
    // offsets from the end, independent of physical column order and extra fields.
    internal sealed record JoinPlan(string Projection, string Tables, int Width,
        Func<int, RootedPageSources, Action<NpgsqlDataReader>>[] Collectors)
    {
        internal string Query(string roots, string order) =>
            $"select r.*{Projection} from ({roots}) r{Tables}{order} limit ($2::bigint + 1)";

        internal Action<NpgsqlDataReader> Begin(int fields, RootedPageSources page)
        {
            var read = Collectors.Select(create => create(fields - Width, page)).ToArray();
            return row =>
            {
                foreach (var collect in read) collect(row);
            };
        }
    }

    JoinPlan? CompileJoins<TDocument>(RootedRelation<TDocument> relation, string[] rootColumns) where TDocument : class
    {
        // One distinct target at most per root on each forward path. Tighter
        // budgets require the independent bounded readers and their overflow row.
        if (limits.Roots > limits.SourceRows) return null;
        var inputs = relation.Plan.InputContract;
        var byInput = tables.Select(pair => (Route: relation.ForwardLookup(pair.Key), Table: pair.Value))
            .Where(item => item.Route is { } route && route.Key.TryGetDirectFieldName(out var name)
                && JsonNamingPolicy.SnakeCaseLower.ConvertName(name) == item.Table.Key)
            .ToDictionary(item => item.Route!.Input, item => item.Table);
        var parents = new Dictionary<ValueBindingId, (string Alias, string[] Columns)>
        {
            [inputs.Sources[0].Binding] = ("r", rootColumns)
        };
        var collectors = new List<Func<int, RootedPageSources, Action<NpgsqlDataReader>>>();
        var projection = "";
        var joins = "";
        var width = 0;
        foreach (var edge in inputs.Traversals)
        {
            if (edge.Input.Direction != RelationshipTraversalDirection.Forward
                || edge.Definition.TargetKey is not ObservationIdentityRelationshipTargetKey
                || !parents.TryGetValue(edge.From, out var parent)
                || !byInput.TryGetValue(edge.Input.Id, out var target)
                || !edge.Definition.SourceReference.TryGetDirectFieldName(out var field))
                continue;
            var reference = JsonNamingPolicy.SnakeCaseLower.ConvertName(field);
            if (!parent.Columns.Contains(reference) || !target.Columns.Contains(target.Key)) continue;
            var alias = $"j{collectors.Count}";
            var foreign = $"{parent.Alias}.{Quote(reference)}";
            joins += $" left join {target.Table} {alias} on {alias}.{Quote(target.Key)}={foreign}";
            var start = width;
            projection += $", {foreign} as ref{width++}";
            foreach (var column in target.Columns)
                projection += $", {alias}.{Quote(column)} as val{width++}";
            collectors.Add((offset, page) => target.Capture(offset + start, page));
            parents.Add(edge.Result, (alias, target.Columns));
        }
        return width == 0 ? null : new(projection, joins, width, [.. collectors]);
    }

    Action<NpgsqlDataReader> Capture<T>(RecordReader<T> reader, string key, int offset, RootedPageSources page)
        where T : class
    {
        var requested = new HashSet<string>(StringComparer.Ordinal);
        var found = new Dictionary<string, T>(StringComparer.Ordinal);
        var identity = offset + 1 + Array.IndexOf(reader.Columns, key);
        // Admission still derives keys and reverse dependencies from the actual
        // objects. A transformed CLR reference must use the regular lookup instead.
        page.Readers[typeof(T)] = (limit, requests, token) =>
        {
            // CompileJoins requires Roots <= SourceRows and the outer reader
            // rejects multiplied roots. One distinct target per root fits without
            // an overflow row. Recheck the actual admission budget before reuse.
            if (requests is not [var request] || request.Type != typeof(T)
                || found.Count > limit || !requested.SetEquals(request.Keys))
                return ReadTables(limit, requests, token);
            return Task.FromResult<Action<RelationQueryInMemorySources>[]>(
                [sources => sources.Bind(found.Values)]);
        };
        return row =>
        {
            if (row.IsDBNull(offset)) return;
            var id = row.GetString(offset);
            if (!requested.Add(id) || row.IsDBNull(identity)) return;
            if (!StringComparer.Ordinal.Equals(row.GetString(identity), id))
                throw new InvalidOperationException($"Joined {typeof(T)} key differs from the requested identity.");
            found.Add(id, reader.Read(row, offset + 1));
        };
    }
}
