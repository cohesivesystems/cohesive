using System.Collections.Immutable;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Retained subscription interval, expressed in committed outbox positions.</summary>
/// <param name="Revision">Increasing activation number scoped to the policy name.</param>
/// <param name="After">Exclusive lower bound.</param>
/// <param name="Through">Inclusive upper bound while draining, or null for the active version.</param>
public sealed record PostgresSubscriptionVersion(long Revision, long After, long? Through);

public sealed partial class PostgresCommandStore
{
    /// <summary>Inspect a prepared policy without binding, advancing or exposing recipient configuration.</summary>
    /// <param name="name">Stable policy name within this prepared store.</param>
    /// <param name="ct">Cancel the read.</param>
    /// <returns>Draining versions followed by the active version, or empty for an unknown policy.</returns>
    /// <exception cref="ArgumentException">The name is blank.</exception>
    public async Task<ImmutableArray<PostgresSubscriptionVersion>> ReadPolicyVersionsAsync(
        string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var read = database.CreateCommand($"""
            SELECT revision, start_after, lead(start_after) OVER (ORDER BY revision)
            FROM {policies} WHERE subscriber=$1 ORDER BY revision
            """);
        read.Parameters.AddWithValue(name);
        var result = ImmutableArray.CreateBuilder<PostgresSubscriptionVersion>();
        await using var rows = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await rows.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(rows.GetInt64(0), rows.GetInt64(1), rows.IsDBNull(2) ? null : rows.GetInt64(2)));
        return result.ToImmutable();
    }

    sealed record Edition(long Revision, long After, string Snapshot, DeliveryRoute[] Routes);

    // Versions cover (After, next.After]. One lease fences installation, per-recipient
    // checkpoints and retirement. No database transaction remains open during delivery.
    internal async Task RunPolicyAsync(Subscriber consumer, string snapshot, Func<string, DeliveryRoute[]> restore,
        CancellationToken ct, int parallelism, Action bound)
    {
        await using var lease = await BindAsync(consumer, ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await EnsurePoliciesAsync(ct).ConfigureAwait(false);
        var versions = new List<Edition>();
        await using (var read = new NpgsqlCommand($"""
            SELECT revision, start_after, snapshot FROM {policies} WHERE subscriber=$1 ORDER BY revision
            """, connection))
        {
            read.Parameters.AddWithValue(consumer.Name);
            await using var rows = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
            {
                var retained = rows.GetString(2);
                versions.Add(new(rows.GetInt64(0), rows.GetInt64(1), retained, restore(retained)));
            }
        }

        if (versions.Count == 0 || versions[^1].Snapshot != snapshot)
        {
            var routes = restore(snapshot);
            var revision = checked((versions.LastOrDefault()?.Revision ?? 0) + 1);
            // Read the boundary in a fresh statement after any racing append has committed.
            await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
                .ConfigureAwait(false);
            await PostgresEntityRepository.LockOutbox(ct, outbox.Options, connection, tx).ConfigureAwait(false);
            var after = await LatestAsync(connection, ct, tx).ConfigureAwait(false);
            await using var install = new NpgsqlCommand($"""
                INSERT INTO {policies} (subscriber,revision,start_after,snapshot) VALUES ($1,$2,$3,$4)
                """, connection, tx);
            install.Parameters.AddWithValue(consumer.Name);
            install.Parameters.AddWithValue(revision);
            install.Parameters.AddWithValue(after);
            install.Parameters.AddWithValue(snapshot);
            await install.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            versions.Add(new(revision, after, snapshot, routes));
        }

        async Task Retire(long through)
        {
            // Only discard a contiguous prefix after its last possible commit was acknowledged.
            // Equal cutovers are empty versions, including changes with no intervening events.
            var keep = versions.FindLastIndex(v => v.After <= through);
            if (keep <= 0) return;
            await using var remove = new NpgsqlCommand(
                $"DELETE FROM {policies} WHERE subscriber=$1 AND revision<$2", connection);
            remove.Parameters.AddWithValue(consumer.Name);
            remove.Parameters.AddWithValue(versions[keep].Revision);
            await remove.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            versions.RemoveRange(0, keep);
        }

        await PumpAsync(consumer.Name, lease, new(versions[0].After, 0),
            sequence => versions.Last(v => v.After < sequence).Routes, parallelism, bound, ct, Retire)
            .ConfigureAwait(false);
    }

    async Task EnsurePoliciesAsync(CancellationToken ct)
    {
        if (initialization == PostgresSchemaInitialization.CreateIfMissing)
        {
            await using var create = database.CreateCommand($"""
                CREATE TABLE IF NOT EXISTS {policies} (
                    subscriber text NOT NULL, revision bigint NOT NULL, start_after bigint NOT NULL,
                    snapshot text NOT NULL, PRIMARY KEY (subscriber, revision))
                """);
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var catalog = new PostgresCatalogSchema([
            new(policies, [new("subscriber", "text", true), new("revision", "bigint", true),
                new("start_after", "bigint", true), new("snapshot", "text", true)],
                [new(["subscriber", "revision"], PostgresCatalogSchema.PrimaryKey)], RequireDeterministicText: true)]);
        await catalog.ValidateAsync(database, PostgresSchemaInitialization.ValidateOnly, ct).ConfigureAwait(false);
    }
}
