using System.Linq.Expressions;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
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
        => PostgresRootedView.For<Load>(sql, "loads", l => l.Id,
                new(Roots: pageSize, SourceRows: 100, Dependencies: 300))
            .Table<Stop>("stops", s => s.LoadId)
            .Bind<Facility>(async (ids, take, ct) =>
                (await facilities.Find(f => ids.Contains(f.Id)).Limit(take).ToListAsync(ct)).ToArray())
            .Open(name, Routes(facilityName ?? (f => f.Name)), r => r.Id, operatorDataSource, storageSchema: StorageSchema);

    static RootedRelation<Route> Routes(Expression<Func<Facility, string?>> facilityName)
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var stops = branch.Children<Stop>(s => s.LoadId);
        var facilities = branch.Optional<Stop, Facility>(stops, s => s.FacilityId);
        return branch.Project<Route>()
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
