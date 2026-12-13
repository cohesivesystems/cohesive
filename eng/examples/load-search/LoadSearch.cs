using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using MongoDB.Driver;
using Npgsql;

public static class LoadSearch
{
    public static PostgresRootedView<Load, Route> Bind(NpgsqlConnection sql, IMongoCollection<Facility> facilities,
        string name = "load-search", int pageSize = 2, NpgsqlDataSource? operatorDataSource = null)
        => PostgresRootedView.For<Load>(sql, "loads", l => l.Id,
                new(Roots: pageSize, SourceRows: 100, Dependencies: 300))
            .Table<Stop>("stops", s => s.LoadId)
            .Bind<Facility>(async (ids, take, ct) =>
                (await facilities.Find(f => ids.Contains(f.Id)).Limit(take).ToListAsync(ct)).ToArray())
            .Open(name, Routes(), r => r.Id, operatorDataSource);

    static RootedRelation<Route> Routes()
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var stops = branch.Children<Stop>(s => s.LoadId);
        var facilities = branch.Optional<Stop, Facility>(stops, s => s.FacilityId);
        return branch.Project<Route>()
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
