using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Execution;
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
    /// <param name="subscriber">Stable identity of this raw commit handler within the store.</param>
    /// <param name="deliver">Acknowledge a complete commit or request another delivery.</param>
    /// <param name="cancellationToken">Stop reading and relinquish the session lease.</param>
    /// <param name="parallelism">Maximum number of concurrently delivered subjects.</param>
    /// <returns>Runs until cancelled or until a reader or handler fails.</returns>
    /// <exception cref="ArgumentException">The name is blank, handler missing or parallelism nonpositive.</exception>
    /// <exception cref="InvalidOperationException">The consumer is active or already bound to a different purpose.</exception>
    public Task SubscribeAsync(string subscriber,
        Func<PostgresEntityOutboxEntry, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken, int parallelism = 4) =>
        RunSubscriptionAsync(new(subscriber), deliver, cancellationToken, parallelism);

    // A raw commit handler, typed event handler and hosted destination must never share progress.
    internal sealed record Subscriber(string Name, DomainEventContractReference? Contract = null, string? Delivery = null, string? Filter = null);

    internal string BindingFingerprint(Subscriber consumer)
    {
        var definition = consumer.Contract?.Definition;
        var fields = new List<string?>
        {
            "subscription/v1", scope.Authority, scope.Tenant, Repository.EntityDefinition.Shape.Id.Value,
            definition?.DefinitionId.Value, definition?.RevisionId.Value, definition?.Fingerprint.ToCanonicalString(),
            consumer.Delivery
        };
        // An unfiltered subscription must keep its pre-filter cursor identity byte for byte.
        if (consumer.Filter is not null) fields.Add("filter/v1:" + consumer.Filter);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
    }

    async Task<PostgresSessionLease> BindAsync(Subscriber consumer, CancellationToken ct)
    {
        var binding = BindingFingerprint(consumer);
        var key = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "subscription", subscribers, consumer.Name })));
        await using var template = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var lease = await PostgresSessionLease.AcquireIsolatedAsync(template, key, ct).ConfigureAwait(false);
        try
        {
            await PostgresSessionLease.ValidateOperatorAsync(template, lease.Connection, ct).ConfigureAwait(false);
            // Preserve pre-registration cursors on upgrade. The first upgraded reader pins the binding.
            await using var pin = new NpgsqlCommand($"""
                INSERT INTO {subscribers} (subscriber, binding) VALUES ($1, $2)
                ON CONFLICT (subscriber) DO NOTHING
                """, lease.Connection);
            pin.Parameters.AddWithValue(consumer.Name);
            pin.Parameters.AddWithValue(binding);
            await pin.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await using var check = new NpgsqlCommand(
                $"SELECT binding FROM {subscribers} WHERE subscriber=$1", lease.Connection);
            check.Parameters.AddWithValue(consumer.Name);
            if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) as string != binding)
                throw new InvalidOperationException($"Subscription '{consumer.Name}' is bound to another consumer.");
            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task RunSubscriptionAsync(Subscriber consumer,
        Func<PostgresEntityOutboxEntry, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken, int parallelism, Action? bound = null)
    {
        var subscriber = consumer.Name;
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriber);
        ArgumentNullException.ThrowIfNull(deliver);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        await using var lease = await BindAsync(consumer, cancellationToken).ConfigureAwait(false);
        using var checkpoint = new SemaphoreSlim(1);
        async Task AdvanceAsync(string subject, long sequence, CancellationToken ct)
        {
            // Delivery remains parallel. Only the lock-owning session may advance progress.
            await checkpoint.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var ack = new NpgsqlCommand($"""
                    INSERT INTO {positions} AS p (subscriber,subject,through) VALUES ($1,$2,$3)
                    ON CONFLICT (subscriber,subject) DO UPDATE SET through=GREATEST(p.through,excluded.through)
                    """, lease.Connection);
                ack.Parameters.AddWithValue(subscriber);
                ack.Parameters.AddWithValue(subject);
                ack.Parameters.AddWithValue(sequence);
                await ack.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                checkpoint.Release();
            }
        }

        bound?.Invoke();
        var context = OperationContext.Create(cancellationToken: cancellationToken);
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken };
        long cursor = 0;
        while (true)
        {
            long? retry = null;
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            // Bound this pass so continuous appends cannot starve retries on earlier subjects.
            await using var latest = new NpgsqlCommand($"SELECT max(sequence) FROM {commits}", lease.Connection);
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
                        await AdvanceAsync(group.Key, row.Sequence, ct).ConfigureAwait(false);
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
