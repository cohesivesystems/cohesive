using System.Linq.Expressions;
using System.Text.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Prelude;
using Cohesive.Relations.Acquisition;
using Cohesive.Storage.Materialization;
using Npgsql;
using Feed = Cohesive.Adapters.Postgres.PostgresLogicalReplicationMaterializationChangeSource;

// The SQL feed contracts are independent of the fields selected by a Route projection.
// Each slot carries one whole table. Only the rooted view decides which loads to refresh.
internal sealed class PostgresSync<T> where T : class
{
    const int PageSize = 32;
    static readonly TimeSpan IdleCheckpointInterval = TimeSpan.FromMinutes(1);
    const int PageBytes = 1_000_000;
    const string Checkpoints = LoadSearch.StorageSchema + ".sql_positions";
    internal Feed Source => feed;
    readonly Feed feed;
    readonly string table;
    readonly Func<RelationQuerySourceReadObservation, T> decode;

    PostgresSync(Feed feed, string table, Func<RelationQuerySourceReadObservation, T> decode)
    {
        this.feed = feed;
        this.table = table;
        this.decode = decode;
    }

    internal static async Task<PostgresSync<T>> BindAsync(NpgsqlDataSource database,
        PostgresLogicalReplicationConnectionFactory replication, ReadOnlyMemory<byte> positionKey, PostgresLogicalReplicationSourcePolicy policy,
        string table, Expression<Func<T, string>> identity, Action<PostgresRelationQueryTableBindingBuilder<T>> columns,
        Func<RelationQuerySourceReadObservation, T> decode, CancellationToken ct)
    {
        var authority = $"load-search/{table}/v1";
        var id = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new(collation: "C", equality: PostgresRelationQueryTextEqualitySemantics.Ordinal,
                ordering: PostgresRelationQueryTextOrderingSemantics.Ordinal,
                orderingDomain: new($"ck_{table}_id_ascii", authority)),
            ordering: PostgresRelationQueryOrderingCapability.Exact | PostgresRelationQueryOrderingCapability.StableUnique);
        var runtime = new PostgresNpgsqlRuntimeBinding(new("load-search/database"), database, authority, replication);
        var name = $"load_search_{table}";
        var binding = new PostgresLogicalReplicationBinding(name, name, authority,
            new(PostgresLogicalReplicationReplicaIdentityKind.Full), PostgresLogicalReplicationBeforeImageRequirement.Required);
        var feed = await Feed.CreateTableAsync(runtime, binding, "public", table, identity, mapping =>
        {
            mapping.Column(identity, "id", id).Identity(identity, "id", id);
            columns(mapping);
        }, positionKey, reads: new(maximumBatchKeys: PageSize, maximumRowsPerRead: PageSize,
            maximumPageItems: PageSize, maximumPageBytes: PageBytes), policy: policy, cancellationToken: ct);
        return new(feed, table, decode);
    }

    internal async Task ProvisionAsync(NpgsqlConnection sql, PostgresRootedView<Load, Route> view, CancellationToken ct)
    {
        if (await ReadCheckpointAsync(sql, view, ct) is not null) return;
        var context = OperationContext.Create(cancellationToken: ct);
        var start = await feed.CaptureRetainedStartPositionAsync(context, feed.Scope);
        await using var insert = new NpgsqlCommand($"""
            insert into {Checkpoints} (source, dependencies, revision, checkpoint) values ($1,$2,$3,$4)
            on conflict (source) do nothing
            """, sql);
        insert.Parameters.AddWithValue(table);
        insert.Parameters.AddWithValue(view.DependencyFingerprint);
        insert.Parameters.AddWithValue(view.Revision);
        insert.Parameters.AddWithValue(Checkpoint(start));
        if (await insert.ExecuteNonQueryAsync(ct) == 0)
            _ = await RequireCheckpointAsync(sql, view, ct);
    }

    async Task<string?> ReadCheckpointAsync(NpgsqlConnection sql, PostgresRootedView<Load, Route> view, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand($"""
            select checkpoint, dependencies from {Checkpoints} where source=$1
            """, sql);
        read.Parameters.AddWithValue(table);
        await using var row = await read.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        if (row.GetString(1) != view.DependencyFingerprint)
            throw new InvalidOperationException($"Incompatible {table} position.");
        return row.GetString(0);
    }

    async Task<string> RequireCheckpointAsync(NpgsqlConnection sql, PostgresRootedView<Load, Route> view, CancellationToken ct) =>
        await ReadCheckpointAsync(sql, view, ct) ?? throw new InvalidOperationException($"Missing {table} position.");

    static string Checkpoint(MaterializationSourcePosition position)
    {
        var id = new MaterializationCheckpointId(Guid.NewGuid().ToString("N"));
        return JsonSerializer.Serialize(new MaterializationSourceSettlementRequest(
            Feed.CreateSettlementId(id, position), id, position, DateTimeOffset.UtcNow));
    }

    // Read one bounded page. Repeating settlement first covers a crash after commit but before feedback.
    internal async Task<long> PollAsync(NpgsqlConnection sql, PostgresRootedView<Load, Route> view, CancellationToken ct)
    {
        var page = await CommitPageAsync(sql, view, ct);
        if (page.Pending is not null)
            await SettleAsync(page.Pending, OperationContext.Create(cancellationToken: ct));
        return page.Affected;
    }

    internal async Task<(long Affected, string? Pending)> CommitPageAsync(NpgsqlConnection sql, PostgresRootedView<Load, Route> view, CancellationToken ct)
    {
        var saved = await RequireCheckpointAsync(sql, view, ct);
        var context = OperationContext.Create(cancellationToken: ct);
        var prior = await SettleAsync(saved, context);
        var position = prior.Position;
        var page = await feed.ReadChangesAsync(context, new(feed.Scope, position, PageSize, PageBytes));
        // Inactivity without scan progress is a provider exception, never a Progressed page.
        if (page.ThroughPosition == position)
        {
            if (!page.Deliveries.IsEmpty || page.State != MaterializationChangePageState.CaughtUp)
                throw new InvalidOperationException("Replication page did not advance.");
            return (0, null);
        }
        // Checkpoint writes generate WAL too. Avoid two idle feeds waking each other indefinitely.
        if (page.Deliveries.IsEmpty && page.State == MaterializationChangePageState.CaughtUp &&
            context.UtcNow - prior.RequestedAtUtc < IdleCheckpointInterval)
            return (0, null);

        var next = Checkpoint(page.ThroughPosition);
        long affected = 0;
        await using (var tx = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct))
        {
            foreach (var delivery in page.Deliveries)
            {
                var change = delivery.Change;
                affected += await view.ApplyInTransactionAsync(tx, change.Before is null ? null : decode(change.Before),
                    change.After is null ? null : decode(change.After), ct);
            }
            await using var update = new NpgsqlCommand($"""
                update {Checkpoints} set checkpoint=$1, revision=coalesce($5::text, revision)
                where source=$2 and dependencies=$3 and checkpoint=$4
                """, sql, tx);
            update.Parameters.AddWithValue(next);
            update.Parameters.AddWithValue(table);
            update.Parameters.AddWithValue(view.DependencyFingerprint);
            update.Parameters.AddWithValue(saved);
            update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, page.Deliveries.IsEmpty ? DBNull.Value : view.Revision);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException($"Concurrent {table} checkpoint update.");
            await tx.CommitAsync(ct);
        }
        return (affected, next);
    }

    async Task<MaterializationSourceSettlementRequest> SettleAsync(string serialized, OperationContext context)
    {
        var request = JsonSerializer.Deserialize<MaterializationSourceSettlementRequest>(serialized)
            ?? throw new InvalidOperationException("Missing settlement request.");
        var result = await feed.SettleAsync(context, request);
        if (result.Disposition is not (MaterializationSourceSettlementDisposition.Acknowledged or MaterializationSourceSettlementDisposition.Replayed))
            throw new InvalidOperationException($"Replication settlement failed: {result.Disposition}.");
        return request;
    }
}
