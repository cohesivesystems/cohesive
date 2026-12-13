using System.Linq.Expressions;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using MongoDB.Driver;
using Npgsql;

public static class LoadSearch
{
    internal const string StorageSchema = "load_search";

    /// <summary>Bind a rooted load projection to SQL loads and stops and MongoDB facilities.</summary>
    /// <param name="sql">Open worker session used for live writes and batched stop reads.</param>
    /// <param name="facilities">Collection used for authoritative facility lookups.</param>
    /// <param name="name">Logical view partition within the example storage schema.</param>
    /// <param name="pageSize">Positive maximum number of load roots per page.</param>
    /// <param name="operatorDataSource">Optional unpooled source for backfill operations.</param>
    /// <param name="facilityName">Facility field to project as the stop name. Defaults to the facility name.</param>
    /// <returns>A view bound to the compiled projection revision.</returns>
    /// <exception cref="ArgumentException">The name is blank, the page size is invalid or the operator source is pooled.</exception>
    public static PostgresRootedView<Load, Route> Bind(NpgsqlConnection sql, IMongoCollection<Facility> facilities,
        string name = "load-search", int pageSize = 2, NpgsqlDataSource? operatorDataSource = null,
        Expression<Func<Facility, string?>>? facilityName = null)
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

        return new(sql, name, Routes(facilityName ?? (f => f.Name)), sources, "loads", "id", row => new Load(row.GetString(row.GetOrdinal("id"))),
            document => document.Id, new(Roots: pageSize, SourceRows: limit, Dependencies: 300),
            storageSchema: StorageSchema, operatorDataSource: operatorDataSource);
    }

    static RootedRelation<Route> Routes(Expression<Func<Facility, string?>> facilityName)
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
                child => child.Field(i => i.Name, facilities, facilityName))
            .BuildRelation(new("Route"));
    }
}

public sealed record Load(string Id);
public sealed record Stop(string Id, string LoadId, string FacilityId);
/// <summary>Shared facility document used by both projection revisions.</summary>
/// <param name="Id">Stable MongoDB document identity.</param>
/// <param name="Name">Original facility name.</param>
/// <param name="DisplayName">Optional public name used by the alternate projection.</param>
public sealed record Facility(string Id, string Name, string? DisplayName = null);
public sealed record Item(string Id, string? Name);
public sealed record Route(string Id, IReadOnlyList<Item> Stops);
