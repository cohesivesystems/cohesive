using System.Buffers.Binary;
using System.Collections.Immutable;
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
        CancellationToken cancellationToken, int parallelism = 4)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        return RunSubscriptionAsync(new(subscriber), (row, _, ct) => deliver(row, ct), cancellationToken, parallelism);
    }

    // A raw commit handler, typed event handler and hosted destination must never share progress.
    internal sealed record Subscriber(string Name, DomainEventContractReference? Contract = null, string? Delivery = null, string? Filter = null,
        EmissionId? StartAfter = null);

    internal string BindingFingerprint(Subscriber consumer)
    {
        var definition = consumer.Contract?.Definition;
        var fields = new List<string?>
        {
            "subscription/v1", scope.Authority, scope.Tenant, Repository.EntityDefinition.Shape.Id.Value,
            definition?.DefinitionId.Value, definition?.RevisionId.Value, definition?.Fingerprint.ToCanonicalString(),
            consumer.Delivery
        };
        // Append only declared options to preserve existing consumer identities.
        if (consumer.Filter is not null) fields.Add("filter/v1:" + consumer.Filter);
        if (consumer.StartAfter is { } id) fields.Add("after/v1:" + id.Value);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
    }

    void RequireScope(PostgresEntityOutboxEntry row)
    {
        if (row.Commit.Entity.PartitionKey != scope.Tenant ||
            row.Commit.Envelopes.Any(e => e.Context.AuthorityScope != scope))
            throw new InvalidOperationException("Subscription encountered a different authority or partition.");
    }

    // Checkpoints cover whole commits. If the boundary splits one, retry only its eligible suffix.
    internal readonly record struct Start(long Sequence, int Offset)
    {
        public long Cursor => Offset == 0 ? Sequence : Sequence - 1;
        public int FirstEnvelope(long sequence) => sequence == Sequence ? Offset : 0;
    }

    internal async Task<Start> ResolveStartAsync(
        EmissionId? after, DomainEventContractReference? contract, CancellationToken ct)
    {
        if (after is not { } id) return default;
        var row = await Repository.ReadEmissionCommitAsync(id, ct).ConfigureAwait(false);
        RequireScope(row);
        var envelopes = row.Commit.Envelopes;
        for (var i = 0; i < envelopes.Length; i++)
        {
            if (envelopes[i].Context.EmissionId != id) continue;
            if (envelopes[i] is not DomainEventEnvelope fact || fact.Contract != contract)
                throw new InvalidOperationException("Subscription starting emission has a different event contract.");
            return i + 1 == envelopes.Length ? new(row.Sequence, 0) : new(row.Sequence, i + 1);
        }
        throw new InvalidOperationException("Subscription starting emission is missing from its indexed commit.");
    }

    // The append gate orders commits. Fix the inclusive end once, even if a page is short
    // because of the byte limit. Release each page's database reader before yielding.
    internal async IAsyncEnumerable<ImmutableArray<PostgresEntityOutboxEntry>> ReadPassAsync(
        OperationContext context, long cursor, NpgsqlConnection? lease = null)
    {
        var end = await LatestAsync(lease, context.CancellationToken).ConfigureAwait(false);
        while (cursor < end)
        {
            var page = await Repository.ReadPageAsync(context, cursor, end).ConfigureAwait(false);
            if (page.IsEmpty) throw new InvalidOperationException("Retained command history ended before the captured position.");
            foreach (var row in page) RequireScope(row);
            yield return page;
            cursor = page[^1].Sequence;
        }
    }

    async Task<long> LatestAsync(NpgsqlConnection? lease, CancellationToken ct, NpgsqlTransaction? transaction = null)
    {
        var sql = $"SELECT max(sequence) FROM {commits} WHERE entity_type=$1";
        await using var latest = lease is null ? database.CreateCommand(sql) : new NpgsqlCommand(sql, lease, transaction);
        latest.Parameters.AddWithValue(Repository.EntityType);
        return await latest.ExecuteScalarAsync(ct).ConfigureAwait(false) as long? ?? 0L;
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
        Func<PostgresEntityOutboxEntry, int, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken, int parallelism, Action? bound = null)
    {
        var subscriber = consumer.Name;
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriber);
        ArgumentNullException.ThrowIfNull(deliver);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        // Resolve against the append-only log before reserving the name or reporting readiness.
        var start = await ResolveStartAsync(consumer.StartAfter, consumer.Contract, cancellationToken).ConfigureAwait(false);
        await using var lease = await BindAsync(consumer, cancellationToken).ConfigureAwait(false);
        DeliveryRoute[] single = [new(null, deliver)];
        await PumpAsync(subscriber, lease, start, _ => single, parallelism, bound, cancellationToken).ConfigureAwait(false);
    }

    internal sealed record DeliveryRoute(string? Recipient,
        Func<PostgresEntityOutboxEntry, int, CancellationToken, Task<bool>> Deliver);

    // Key progress by logical recipient and subject across policy revisions. A failed recipient
    // cannot block a peer or be overtaken on the same subject after a filter change.
    async Task PumpAsync(string subscriber, PostgresSessionLease lease, Start start,
        Func<long, DeliveryRoute[]> routes, int parallelism, Action? bound, CancellationToken cancellationToken,
        Func<long, Task>? retire = null)
    {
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
        var cursor = start.Cursor;
        while (true)
        {
            long? retry = null;
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var page in ReadPassAsync(context, cursor, lease.Connection).ConfigureAwait(false))
            {
                var pending = page.SelectMany(row => routes(row.Sequence), (row, route) =>
                {
                    var subject = row.Commit.Entity.Entity.EntityId.Value;
                    var key = route.Recipient is null ? subject : JsonSerializer.Serialize((string[])[route.Recipient, subject]);
                    return (key, row, route.Deliver);
                }).GroupBy(item => item.key)
                    .Where(group => !blocked.Contains(group.Key)).ToArray();
                var failed = new System.Collections.Concurrent.ConcurrentBag<(string Key, long Before)>();
                await Parallel.ForEachAsync(pending, options, async (group, ct) =>
                {
                    await using var read = database.CreateCommand(
                        $"SELECT through FROM {positions} WHERE subscriber=$1 AND subject=$2");
                    read.Parameters.AddWithValue(subscriber);
                    read.Parameters.AddWithValue(group.Key);
                    var through = (long?)await read.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0;
                    foreach (var (_, row, send) in group)
                    {
                        if (row.Sequence <= through) continue;
                        var first = start.FirstEnvelope(row.Sequence);
                        if (!await send(row, first, ct).ConfigureAwait(false))
                        {
                            // Retry a transient failure without waiting for unrelated slow subjects on this page.
                            await Task.Delay(250, ct).ConfigureAwait(false);
                            if (!await send(row, first, ct).ConfigureAwait(false))
                            {
                                failed.Add((group.Key, row.Sequence - 1));
                                break;
                            }
                        }
                        await AdvanceAsync(group.Key, row.Sequence, ct).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
                if (!failed.IsEmpty) retry ??= failed.Min(item => item.Before);
                blocked.UnionWith(failed.Select(item => item.Key));
                cursor = page[^1].Sequence;
            }
            cursor = retry ?? cursor;
            if (retire is not null) await retire(cursor).ConfigureAwait(false);
            await Task.Delay(retry.HasValue ? 250 : 50, cancellationToken).ConfigureAwait(false);
        }
    }
}
