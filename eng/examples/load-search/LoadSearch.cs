using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using MongoDB.Driver;
using Npgsql;

public static class LoadSearch
{
    internal const string StorageSchema = "load_search";

    public static PostgresRootedView<Load, Route> Bind(NpgsqlConnection sql, IMongoCollection<Facility> facilities,
        string name = "load-search", int pageSize = 2, NpgsqlDataSource? operatorDataSource = null)
    {
        const int limit = 100;
        var sources = new RootedPageSources()
            .Bind<Stop>(async (ids, ct) =>
            {
                await using var command = new NpgsqlCommand(
                    "select id, load_id, facility_id from stops where load_id = any($1) limit $2", sql);
                command.Parameters.AddWithValue(ids.ToArray());
                command.Parameters.AddWithValue(limit + 1);
                await using var reader = await command.ExecuteReaderAsync(ct);
                List<Stop> stops = [];
                while (await reader.ReadAsync(ct))
                    stops.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                return stops.ToArray();
            })
            .Bind<Facility>(async (ids, ct) =>
            {
                var rows = await facilities.Find(f => ids.Contains(f.Id)).Limit(limit + 1).ToListAsync(ct);
                return rows.ToArray();
            });

        return new(sql, name, Routes(), sources, "loads", "id", row => new Load(row.GetString(row.GetOrdinal("id"))),
            document => document.Id, new(Roots: pageSize, SourceRows: limit, Dependencies: 300),
            storageSchema: StorageSchema, operatorDataSource: operatorDataSource);
    }

    static RootedRelation<Route> Routes()
    {
        var author = RelationQuery.Expression();
        var loads = author.Source<Load>();
        var stops = author.TraverseInverse(loads.Node, loads.Binding,
            author.Relationship<Stop, Load>(s => s.LoadId, id: new("Stop.Load")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var facilities = author.Traverse(stops, stops.Binding,
            author.Relationship<Stop, Facility>(s => s.FacilityId, id: new("Stop.Facility")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        return author.SingleOrDefault<Route>().From(facilities, loads, l => l.Id)
            .Identity(r => r.Id)
            .Collection(r => r.Stops, stops, s => s.Id, i => i.Id,
                child => child.Field(i => i.Name, facilities, f => f.Name))
            .BuildRelation(new("Route"));
    }
}

public sealed record Load(string Id);
public sealed record Stop(string Id, string LoadId, string FacilityId);
public sealed record Facility(string Id, string Name);
public sealed record Item(string Id, string? Name);
public sealed record Route(string Id, IReadOnlyList<Item> Stops);
