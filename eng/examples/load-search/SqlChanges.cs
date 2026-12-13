using System.Runtime.CompilerServices;
using Cohesive.Adapters.Postgres;
using Cohesive.Model;
using Cohesive.Relations.Acquisition;
using Npgsql;

internal sealed class SqlChanges(NpgsqlConnection sql, NpgsqlDataSource database,
    PostgresLogicalReplicationConnectionFactory replication, ReadOnlyMemory<byte> positionKey)
{
    internal async Task ProvisionAsync(PostgresRootedView<Load, Route> view, CancellationToken ct)
    {
        var loads = await LoadsAsync(ct);
        var stops = await StopsAsync(ct);
        await loads.ProvisionAsync(view, ct);
        await stops.ProvisionAsync(view, ct);
    }

    // Each pass takes one page from each slot so a busy source cannot starve its sibling.
    // Refresh bindings periodically to bound the provider's in-memory settlement history.
    internal async IAsyncEnumerable<(long Loads, long Stops)> FollowAsync(PostgresRootedView<Load, Route> view,
        [EnumeratorCancellation] CancellationToken ct)
    {
        const int passesPerBinding = 128;
        while (true)
        {
            var loads = await LoadsAsync(ct);
            var stops = await StopsAsync(ct);
            for (var pass = 0; pass < passesPerBinding; pass++)
            {
                var roots = await loads.PollAsync(view, ct);
                var owners = await stops.PollAsync(view, ct);
                if (roots != 0 || owners != 0)
                    yield return (roots, owners);
                else
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    Task<PostgresSync<Load>> LoadsAsync(CancellationToken ct) => PostgresSync<Load>.BindAsync(sql, database, replication, positionKey,
        "loads", row => row.Id, _ => { }, image => new Load(image.Identity), ct);

    internal Task<PostgresSync<Stop>> StopsAsync(CancellationToken ct) => PostgresSync<Stop>.BindAsync(sql, database, replication, positionKey,
        "stops", row => row.Id, mapping => mapping.Column(row => row.LoadId, "load_id").Column(row => row.FacilityId, "facility_id"),
        image => new Stop(image.Identity, Text(image, nameof(Stop.LoadId)), Text(image, nameof(Stop.FacilityId))), ct);

    static string Text(RelationQuerySourceReadObservation image, string field) =>
        image.Fields.Single(value => value.Field.SemanticPath == FieldPath.FromField(field)).Value?.String
        ?? throw new InvalidOperationException($"Missing stop field {field}.");
}
