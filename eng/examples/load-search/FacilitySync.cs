using System.Linq.Expressions;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Cohesive.Adapters.Postgres;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Npgsql;

// One fresh Load Search partition per example database. The worker owns the SQL
// session while enumerating. The relation remains responsible for all routing.
internal sealed class FacilitySync(NpgsqlConnection sql, IMongoCollection<Facility> facilities,
    NpgsqlDataSource? operators, Expression<Func<Facility, string?>>? selector = null)
{
    readonly Dictionary<string, PostgresRootedView<Load, Route>> bindings = [];
    internal PostgresRootedView<Load, Route> InitialView { get; } =
        LoadSearch.Bind(sql, facilities, operatorDataSource: operators, facilityName: selector);

    // Only the projected facility field varies. All bindings share the same
    // partition, MongoDB collection, session and impact routes.
    internal PostgresRootedView<Load, Route> Register(Expression<Func<Facility, string?>> facilityName)
    {
        var binding = LoadSearch.Bind(sql, facilities, operatorDataSource: operators, facilityName: facilityName);
        if (binding.DependencyFingerprint != InitialView.DependencyFingerprint)
            throw new InvalidOperationException("Facility identity or dependency routes changed. Use a fresh partition.");
        lock (bindings)
            bindings[binding.Revision] = binding;
        return binding;
    }

    const string Checkpoint = LoadSearch.StorageSchema + ".load_search_facilities";
    static readonly TimeSpan IdleCheckpointInterval = TimeSpan.FromMinutes(1);
    string Source => facilities.CollectionNamespace.FullName;

    // Provision before the first scan. Retrying must never replace a retained position.
    internal async Task ProvisionAsync(CancellationToken ct)
    {
        using var cursor = await facilities.WatchAsync(Options(), ct);
        if (!await cursor.MoveNextAsync(ct) || cursor.GetResumeToken() is not { } start)
            throw new InvalidOperationException("Cannot establish a retained facility position before backfill.");

        await using var tx = await sql.BeginTransactionAsync(ct);
        await using var create = new NpgsqlCommand($"""
            create table if not exists {Checkpoint} (
                singleton boolean primary key check(singleton),
                revision text not null, source text not null, position_token bytea not null,
                dependencies text not null)
            """, sql, tx);
        await create.ExecuteNonQueryAsync(ct);
        await using var insert = new NpgsqlCommand($"""
            insert into {Checkpoint} values (true, $1, $2, $3, $4) on conflict (singleton) do nothing
            """, sql, tx);
        insert.Parameters.AddWithValue(InitialView.Revision);
        insert.Parameters.AddWithValue(Source);
        insert.Parameters.AddWithValue(start.ToBson());
        insert.Parameters.AddWithValue(InitialView.DependencyFingerprint);
        if (await insert.ExecuteNonQueryAsync(ct) == 0)
            await ReadPositionAsync(ct);
        await tx.CommitAsync(ct);
    }

    async Task<byte[]> ReadPositionAsync(CancellationToken ct)
    {
        await using var read = new NpgsqlCommand($"""
            select source, position_token, dependencies from {Checkpoint} where singleton
            """, sql);
        await using var reader = await read.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.GetString(0) != Source
            || reader.GetString(2) != InitialView.DependencyFingerprint)
            throw new InvalidOperationException("Missing or incompatible facility checkpoint. Rebuild in a fresh partition.");
        return reader.GetFieldValue<byte[]>(1);
    }

    // Publish a receipt only after the refresh and the token commit together.
    internal async IAsyncEnumerable<long> FollowAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var affected in PollAsync(ct))
            if (affected is long count)
                yield return count;
    }

    // Null marks an empty batch. Zero is a committed event with no affected roots.
    internal async IAsyncEnumerable<long?> PollAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // Capture registrations at the first read. Only this enumerator switches
        // revisions. Callers retain stable handles for explicit SQL delivery.
        var active = InitialView;
        Dictionary<string, PostgresRootedView<Load, Route>> snapshot;
        lock (bindings)
            snapshot = new(bindings) { [active.Revision] = active };

        var position = await ReadPositionAsync(ct);
        var lastCheckpoint = Stopwatch.GetTimestamp();
        using var cursor = await facilities.WatchAsync(Options(BsonSerializer.Deserialize<BsonDocument>(position)), ct);
        while (await cursor.MoveNextAsync(ct))
        {
            var empty = true;
            foreach (var change in cursor.Current)
            {
                empty = false;
                ct.ThrowIfCancellationRequested();
                var before = change.FullDocumentBeforeChange;
                var after = change.FullDocument;
                switch (change.OperationType)
                {
                    case ChangeStreamOperationType.Insert when after is not null:
                    case ChangeStreamOperationType.Update or ChangeStreamOperationType.Replace
                        when before is not null && after is not null:
                    case ChangeStreamOperationType.Delete when before is not null:
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported or incomplete facility change {change.OperationType}. Rebuild required.");
                }
                var next = change.ResumeToken.ToBson();
                long affected;
                try
                {
                    affected = await PublishAsync(before, after, next);
                }
                catch (RootedViewRevisionChangedException changeOfPlan)
                    when (snapshot.TryGetValue(changeOfPlan.PublishedRevision, out var published))
                {
                    // The failed transaction has unwound. Retry once with the original images.
                    // An unknown revision or a second cutover leaves this delivery pending.
                    active = published;
                    affected = await PublishAsync(before, after, next);
                }
                position = next;
                lastCheckpoint = Stopwatch.GetTimestamp();
                yield return affected;
            }

            // Keep idle subscriptions inside the oplog window. Never advance
            // to the end of a batch until every event has been acknowledged.
            if (Stopwatch.GetElapsedTime(lastCheckpoint) >= IdleCheckpointInterval &&
                cursor.GetResumeToken() is { } watermark)
            {
                var next = watermark.ToBson();
                if (!position.AsSpan().SequenceEqual(next))
                    await AdvanceAsync(next, null);
                position = next;
                lastCheckpoint = Stopwatch.GetTimestamp();
            }
            if (empty)
                yield return null;
        }
        throw new InvalidOperationException("Facility change stream ended. Check source continuity before restarting.");

        async Task<long> PublishAsync(Facility? before, Facility? after, byte[] next)
        {
            await using var tx = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
            var affected = await active.ApplyInTransactionAsync(tx, before, after, ct);
            await AdvanceAsync(next, tx);
            await tx.CommitAsync(ct);
            return affected;
        }

        async Task AdvanceAsync(byte[] next, NpgsqlTransaction? transaction)
        {
            await using var update = new NpgsqlCommand($"""
                update {Checkpoint} set position_token=$1, revision=coalesce($3::text, revision)
                where singleton and position_token=$2 and source=$4 and dependencies=$5
                """, sql, transaction);
            update.Parameters.AddWithValue(next);
            update.Parameters.AddWithValue(position);
            update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, transaction is null ? DBNull.Value : active.Revision);
            update.Parameters.AddWithValue(Source);
            update.Parameters.AddWithValue(active.DependencyFingerprint);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Facility checkpoint changed. Restart from the stored position.");
        }
    }

    static ChangeStreamOptions Options(BsonDocument? resume = null) => new()
    {
        ResumeAfter = resume,
        BatchSize = 16,
        MaxAwaitTime = TimeSpan.FromSeconds(1),
        FullDocument = ChangeStreamFullDocumentOption.Required,
        FullDocumentBeforeChange = ChangeStreamFullDocumentBeforeChangeOption.Required
    };
}
