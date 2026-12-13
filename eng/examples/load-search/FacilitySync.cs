using System.Runtime.CompilerServices;
using Cohesive.Adapters.Postgres;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Npgsql;

// One fresh Load Search partition per example database. The worker owns the SQL
// session while enumerating. The relation remains responsible for all routing.
internal sealed class FacilitySync(NpgsqlConnection sql, IMongoCollection<Facility> facilities,
    NpgsqlDataSource operators)
{
    internal PostgresRootedView<Load, Route> View { get; } =
        LoadSearch.Bind(sql, facilities, operatorDataSource: operators);

    // Provision once BEFORE the first scan. A restart must read the stored token.
    internal async Task ProvisionAsync(CancellationToken ct)
    {
        using var cursor = await facilities.WatchAsync(Options(), ct);
        if (!await cursor.MoveNextAsync(ct) || cursor.GetResumeToken() is not { } start)
            throw new InvalidOperationException("Cannot establish a retained facility position before backfill.");

        await using var tx = await sql.BeginTransactionAsync(ct);
        await using var create = new NpgsqlCommand("""
            create table public.load_search_facilities (
                singleton boolean primary key check(singleton),
                revision text not null, source text not null, position_token bytea not null)
            """, sql, tx);
        await create.ExecuteNonQueryAsync(ct);
        await using var insert = new NpgsqlCommand("""
            insert into public.load_search_facilities values (true, $1, $2, $3)
            """, sql, tx);
        insert.Parameters.AddWithValue(View.Revision);
        insert.Parameters.AddWithValue(facilities.CollectionNamespace.FullName);
        insert.Parameters.AddWithValue(start.ToBson());
        await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    // Each receipt follows durable publication and checkpointing. A failure
    // between them repeats the authoritative reread on the next subscription.
    internal async IAsyncEnumerable<long> FollowAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await using var read = new NpgsqlCommand("""
            select position_token from public.load_search_facilities where revision=$1 and source=$2
            """, sql);
        read.Parameters.AddWithValue(View.Revision);
        read.Parameters.AddWithValue(facilities.CollectionNamespace.FullName);
        var position = await read.ExecuteScalarAsync(ct) as byte[]
            ?? throw new InvalidOperationException("Missing or incompatible facility checkpoint. Rebuild in a fresh partition.");
        using var cursor = await facilities.WatchAsync(Options(BsonSerializer.Deserialize<BsonDocument>(position)), ct);
        while (await cursor.MoveNextAsync(ct))
        {
            foreach (var change in cursor.Current)
            {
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
                var affected = await View.ApplyAsync(before, after, ct);
                await AdvanceAsync(change.ResumeToken);
                yield return affected;
            }

            // Keep idle subscriptions inside the oplog window. Never advance
            // to the end of a batch until every event has been acknowledged.
            if (cursor.GetResumeToken() is { } watermark)
                await AdvanceAsync(watermark);
        }
        throw new InvalidOperationException("Facility change stream ended. Check source continuity before restarting.");

        async Task AdvanceAsync(BsonDocument token)
        {
            var next = token.ToBson();
            if (position.AsSpan().SequenceEqual(next)) return;
            await using var update = new NpgsqlCommand("""
                update public.load_search_facilities set position_token=$1
                where position_token=$2 and revision=$3 and source=$4
                """, sql);
            update.Parameters.AddWithValue(next);
            update.Parameters.AddWithValue(position);
            update.Parameters.AddWithValue(View.Revision);
            update.Parameters.AddWithValue(facilities.CollectionNamespace.FullName);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Facility checkpoint changed. Restart from the stored position.");
            position = next;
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
