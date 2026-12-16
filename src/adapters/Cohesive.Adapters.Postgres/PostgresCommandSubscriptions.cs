using Cohesive.Prelude;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresCommandStore
{
    /// <summary>Tail committed direct emissions from the beginning with durable subscriber/subject cursors.
    /// Return true only after acknowledging every envelope in the commit. Return false to retry.
    /// Handler exceptions stop the subscription. Callers must bound I/O and deduplicate by emission ID.</summary>
    /// <remarks>One active runner per named subscription. Orders by commit within each subject.
    /// Independent keys share bounded parallelism and a page barrier. A stalled handler can delay later pages.
    /// A crash after delivery and before checkpointing replays the commit. No automatic retention.</remarks>
    public async Task SubscribeAsync(string subscriber,
        Func<PostgresEntityOutboxEntry, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken, int parallelism = 4)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriber);
        ArgumentNullException.ThrowIfNull(deliver);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        var context = OperationContext.Create(cancellationToken: cancellationToken);
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken };
        long cursor = 0;
        while (true)
        {
            long? retry = null;
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            // Bound this pass so continuous appends cannot starve retries on earlier subjects.
            await using var latest = database.CreateCommand($"SELECT max(sequence) FROM {commits}");
            var end = await latest.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long? ?? 0L;
            while (cursor < end)
            {
                var page = await Repository.ReadOutbox(context, cursor).ConfigureAwait(false);
                if (page.IsEmpty) break;
                foreach (var row in page)
                    if (row.Commit.Entity.PartitionKey != scope.Tenant ||
                        row.Commit.Envelopes.Any(e => e.Context.AuthorityScope != scope))
                        throw new InvalidOperationException("Subscription encountered a different authority or partition.");
                var pending = page.GroupBy(row => row.Commit.Entity.Entity.EntityId.Value)
                    .Where(group => !blocked.Contains(group.Key)).ToArray();
                var failed = new System.Collections.Concurrent.ConcurrentBag<string>();
                await Parallel.ForEachAsync(pending, options, async (group, ct) =>
                {
                    await using var read = database.CreateCommand(
                        $"SELECT through FROM {positions} WHERE subscriber=$1 AND subject=$2");
                    read.Parameters.AddWithValue(subscriber);
                    read.Parameters.AddWithValue(group.Key);
                    var through = (long?)await read.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0;
                    foreach (var row in group)
                    {
                        if (row.Sequence <= through) continue;
                        if (!await deliver(row, ct).ConfigureAwait(false))
                        {
                            // Retry a transient failure without waiting for unrelated slow subjects on this page.
                            await Task.Delay(250, ct).ConfigureAwait(false);
                            if (!await deliver(row, ct).ConfigureAwait(false))
                            {
                                failed.Add(group.Key);
                                break;
                            }
                        }
                        await using var ack = database.CreateCommand($"""
                            INSERT INTO {positions} AS p (subscriber,subject,through) VALUES ($1,$2,$3)
                            ON CONFLICT (subscriber,subject) DO UPDATE SET through=GREATEST(p.through,excluded.through)
                            """);
                        ack.Parameters.AddWithValue(subscriber);
                        ack.Parameters.AddWithValue(group.Key);
                        ack.Parameters.AddWithValue(row.Sequence);
                        await ack.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
                if (!failed.IsEmpty) retry ??= cursor;
                blocked.UnionWith(failed);
                cursor = page[^1].Sequence;
            }
            cursor = retry ?? cursor;
            await Task.Delay(retry.HasValue ? 250 : 50, cancellationToken).ConfigureAwait(false);
        }
    }
}
