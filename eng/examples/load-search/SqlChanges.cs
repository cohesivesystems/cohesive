using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cohesive.Adapters.Postgres;
using Cohesive.Model;
using Cohesive.Relations.Acquisition;
using MongoDB.Driver;
using Npgsql;

// One binding pair per worker. The connection and its view live only for an enumeration.
internal sealed class SqlChanges
{
    internal const int TransactionLimit = 64;
    readonly NpgsqlDataSource database;
    readonly IMongoCollection<Facility> facilities;
    readonly PostgresSync<Load> loads;
    internal PostgresSync<Stop> Stops { get; }
    int following;

    SqlChanges(NpgsqlDataSource database, IMongoCollection<Facility> facilities,
        PostgresSync<Load> loads, PostgresSync<Stop> stops)
    {
        this.database = database;
        this.facilities = facilities;
        this.loads = loads;
        Stops = stops;
    }

    internal static async Task<SqlChanges> BindAsync(NpgsqlDataSource database, IMongoCollection<Facility> facilities,
        PostgresLogicalReplicationConnectionFactory replication, ReadOnlyMemory<byte> positionKey,
        int transactionLimit = TransactionLimit, CancellationToken ct = default)
    {
        var policy = new PostgresLogicalReplicationSourcePolicy(maximumTransactionChanges: transactionLimit,
            maximumTransactionBytes: 4_000_000, maximumTransactionsPerRead: 1,
            readInactivityTimeout: TimeSpan.FromSeconds(2), maximumCachedSettlements: 1);
        var loads = await PostgresSync<Load>.BindAsync(database, replication, positionKey, policy,
            "loads", row => row.Id, _ => { }, image => new Load(image.Identity), ct);
        var stops = await PostgresSync<Stop>.BindAsync(database, replication, positionKey, policy,
            "stops", row => row.Id, mapping => mapping.Column(row => row.LoadId, "load_id").Column(row => row.FacilityId, "facility_id"),
            image => new Stop(image.Identity, Text(image, nameof(Stop.LoadId)), Text(image, nameof(Stop.FacilityId))), ct);
        return new(database, facilities, loads, stops);
    }

    internal async Task ProvisionAsync(PostgresRootedView<Load, Route> view, CancellationToken ct)
    {
        await using var sql = await database.OpenConnectionAsync(ct);
        await loads.ProvisionAsync(sql, view, ct);
        await Stops.ProvisionAsync(sql, view, ct);
    }

    // Each pass takes one page from each slot so a busy source cannot starve its sibling.
    internal async IAsyncEnumerable<(long Loads, long Stops)> FollowAsync(
        Expression<Func<Facility, string?>>? facilityName = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref following, 1) != 0)
            throw new InvalidOperationException("This SQL subscription already has a consumer.");
        try
        {
            await using var sql = await database.OpenConnectionAsync(ct);
            var view = LoadSearch.Bind(sql, facilities, facilityName: facilityName);
            while (true)
            {
                var roots = await loads.PollAsync(sql, view, ct);
                var owners = await Stops.PollAsync(sql, view, ct);
                if (roots != 0 || owners != 0)
                    yield return (roots, owners);
                else
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        finally
        {
            Volatile.Write(ref following, 0);
        }
    }

    static string Text(RelationQuerySourceReadObservation image, string field) =>
        image.Fields.Single(value => value.Field.SemanticPath == FieldPath.FromField(field)).Value?.String
        ?? throw new InvalidOperationException($"Missing stop field {field}.");
}
