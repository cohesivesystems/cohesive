using System.Text.Json;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRootedTables<TRoot>
{
    public sealed partial class PagePlan
    {
        internal readonly Dictionary<string, SourceQuery> HistoryQueries = [];

        internal ReadHistory<TRoot, T> HistoryReader<C, T>(History<C, T> history,
            RootedInputs<TRoot>.Source<C, string> children, string childTable, string versionTable)
            where C : class where T : class
        {
            static string Field(string member) => Quote(JsonNamingPolicy.SnakeCaseLower.ConvertName(member));
            string Table(string name) => $"{Quote(tables.schema)}.{Quote(name)}";
            var join = history.Join;
            var reader = RecordReader<T>.Create();
            var columns = join.Columns.Select(Field).ToArray();
            var keys = join.Keys.Select(Field).ToArray();
            var start = Field(join.Start);
            var instant = Field(join.Instant);
            var versions = Table(versionTable);
            var owner = Quote(Column(children.First));
            var (positive, flag) = Exclusion(children.Exclude);
            var visible = flag == null ? "" : positive ? $" and c.{Quote(flag)}" : $" and not c.{Quote(flag)}";
            var partition = $"v.{columns[0]}=q.k1";
            var sameKey = $"c.{keys[0]}=q.k1";
            if (keys.Length == 2)
            {
                partition += $" and v.{columns[1]}=q.k2";
                sameKey += $" and c.{keys[1]}=q.k2";
            }

            // The ordinality relates each winner to a request, even when several instants
            // select the same version. Ties violate the unique (partition, start) contract.
            var active = join.End == null ? "" :
                $" where w.{Field(join.End)} is null or q.at_time<w.{Field(join.End)}";
            var cutoff = join.End == null ? "" : $", (x->>'End')::bigint as end_time";
            var within = join.End == null ? "" : $" and (q.end_time is null or c.{instant}<q.end_time)";
            var forward = $"""
                select w.*,q.ord from unnest($1::text[], $2::text[], $3::bigint[])
                with ordinality as q(k1,k2,at_time,ord)
                cross join lateral (
                    select {string.Join(",", reader.Columns.Select(Quote))} from {versions} v
                    where {partition} and v.{start}<=q.at_time
                    order by v.{start} desc fetch first 1 row with ties
                ) w{active} limit $4
                """;

            // Check the successor against current history, including when the image was
            // deleted or moved. Deduplicate owners before applying the keyset page limit.
            string Reverse(string images) => $"""
                select distinct r.{Quote(tables.key)} collate "C" as root
                from {Table(childTable)} c join {Table(tables.table)} r on r.{Quote(tables.key)}=c.{owner}
                join (select x->>'First' as k1,x->>'Second' as k2,(x->>'At')::bigint as at_time{cutoff}
                      from ({images}) images) q on {sameKey} and c.{instant}>=q.at_time
                where r.{Quote(tables.key)} collate "C">$1{visible}{within} and not exists (
                    select 1 from {versions} v where {partition}
                    and v.{start}>q.at_time and v.{start}<=c.{instant})
                order by root limit $3
                """;
            var id = "page/" + JsonSerializer.Serialize((string[])["as-of/v1", versionTable, join.Start, ..join.Columns]);
            var route = new PageRoute(id, image => JsonSerializer.Serialize(history.Version((T)image)))
            {
                History = join.End == null ? null : image => history.Version((T)image)
            };
            HistoryQueries.Add(id, new(Reverse("select $2::jsonb as x"),
                Reverse("select unnest($2::text[])::jsonb as x")));
            routes.Add(typeof(T), route);
            return (page, requests) => ((PostgresRootPage<TRoot>)page).ReadHistory(
                route, requests, forward, reader.Map);
        }
    }
}

public sealed partial class PostgresRootPage<TRoot>
{
    internal async Task<Dictionary<HistoryKey, T>> ReadHistory<T>(PageRoute route,
        HashSet<(TRoot Root, HistoryKey Key)> requests, string statement, Func<NpgsqlDataReader, T> map)
        where T : class
    {
        if (!pending.Remove(route)) throw new InvalidOperationException("Repeated history input.");
        if (requests.Count > limits.Dependencies - DependencyCount)
            throw new InvalidOperationException("Page dependency limit exceeded.");
        historyRequests += requests.Count;
        if (requests.Count == 0) return [];
        var keys = requests.Select(r => r.Key).Distinct().ToArray();
        await using var command = new NpgsqlCommand(statement, sql);
        command.Parameters.AddWithValue(keys.Select(k => k.First).ToArray());
        command.Parameters.AddWithValue(keys.Select(k => k.Second).ToArray());
        command.Parameters.AddWithValue(keys.Select(k => k.At).ToArray());
        command.Parameters.AddWithValue(checked(limits.SourceRows + 1));
        await using var rows = await command.ExecuteReaderAsync(token);
        Dictionary<HistoryKey, T> result = [];
        while (await rows.ReadAsync(token))
        {
            var key = keys[checked((int)rows.GetInt64(rows.FieldCount - 1)) - 1];
            if (!result.TryAdd(key, map(rows)))
                throw new InvalidOperationException($"Duplicate effective start for {typeof(T)}.");
            if (result.Count > limits.SourceRows)
                throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
        }
        return result;
    }
}
