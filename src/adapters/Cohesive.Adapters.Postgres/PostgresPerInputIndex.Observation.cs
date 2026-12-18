using System.Text.Json;
using System.Data;
using Cohesive.Storage.Materialization;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Application context for the source snapshot. Id must identify one immutable edit per input.</summary>
public sealed record PublicationEdit<T>(string Id, DateTimeOffset StartedAt, T Context);

/// <summary>Active-generation acknowledgement. Retries counts recorded transient replacement failures for this source.</summary>
public sealed record PublicationReceipt<T>(string Input, MaterializationGenerationId Generation,
    PublicationEdit<T> Source, int Retries, DateTimeOffset AcknowledgedAt)
{
    /// <summary>Wall-clock interval from the supplied source time, including queueing and retry delays.</summary>
    public TimeSpan Lag => AcknowledgedAt - Source.StartedAt;
}

public sealed partial class PostgresPerInputIndex<TResult>
{
    sealed record ClaimState(string Key, string? FailedSource, int Failures, PublicationEdit<PublicationContext>? Captured);
    delegate Task PublishObserved(NpgsqlTransaction claim, ClaimState state, MaterializationGenerationId active,
        int? building, CancellationToken ct);
    PublishObserved? publishObserved;

    /// <summary>Observe active, incremental replacements. Read optional context in the page snapshot and
    /// enqueue a receipt in the worker's claim transaction. Neither callback owns its transaction.</summary>
    /// <remarks>Read the latest pending edit per input, returning null for unattributed work. Enqueue only
    /// local database writes, consuming that exact edit and recording an idempotent outbox item. Dispatch
    /// externally after commit. Baseline copies and shadow writes do not generate separate receipts.
    /// A callback failure rolls back the claim and may replay an acknowledged target write.</remarks>
    /// <exception cref="InvalidOperationException">Already configured or initialized, or the reader is
    /// not a PostgreSQL query bound to this data source.</exception>
    public PostgresPerInputIndex<TResult> ObservePublication<T>(
        Func<NpgsqlTransaction, string, CancellationToken, Task<PublicationEdit<T>?>> readSource,
        Func<NpgsqlTransaction, PublicationReceipt<T>, CancellationToken, Task> enqueue)
    {
        ArgumentNullException.ThrowIfNull(readSource);
        return ConfigureObservation<T>((tx, state, ct) => readSource(tx, state.Key, ct), enqueue);
    }

    PostgresPerInputIndex<TResult> ConfigureObservation<T>(
        Func<NpgsqlTransaction, ClaimState, CancellationToken, Task<PublicationEdit<T>?>> readSource,
        Func<NpgsqlTransaction, PublicationReceipt<T>, CancellationToken, Task> enqueue)
    {
        ArgumentNullException.ThrowIfNull(enqueue);
        if (configured || publishObserved is not null)
            throw new InvalidOperationException("Configure one publication observer before initialization.");
        if (binding.Reader is not PostgresQueryReader<string, TResult> reader ||
            !ReferenceEquals(reader.Registration.Runtime.DataSource, db))
            throw new InvalidOperationException("Publication observation requires a PostgreSQL reader on this data source.");
        publishObserved = Publish;
        return this;

        async Task Publish(NpgsqlTransaction claim, ClaimState state, MaterializationGenerationId active,
            int? building, CancellationToken ct)
        {
            // Acquire the snapshot after locking the dirty key. Keep it independent of the scheduler's
            // READ COMMITTED transaction, which must see new work at the final promotion fence.
            PublicationEdit<T>? source;
            TResult page;
            await using (var connection = await db.OpenConnectionAsync(ct))
            await using (var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
            {
                await using var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, snapshot);
                await readOnly.ExecuteNonQueryAsync(ct);
                source = await readSource(snapshot, state, ct);
                if (source is not null) ArgumentException.ThrowIfNullOrWhiteSpace(source.Id);
                page = await reader.ReadAsync(snapshot, state.Key, ct);
                await snapshot.CommitAsync(ct);
            }

            var failures = source?.Id == state.FailedSource ? state.Failures : 0;
            try
            {
                await binding.Target.ReplaceAsync(active, state.Key, page, ct);
            }
            catch (Exception error) when (source is not null && !ct.IsCancellationRequested && retryWhen?.Invoke(error) == true)
            {
                // Retain the claim and its original queue position. Release writer locks before hosted backoff.
                await using var retry = new NpgsqlCommand(
                    $"UPDATE {schema}.dirty SET failed_source=$2, failures=$3 WHERE key=$1", claim.Connection, claim);
                retry.Parameters.AddWithValue(state.Key);
                retry.Parameters.AddWithValue(source.Id);
                retry.Parameters.AddWithValue(checked(failures + 1));
                await retry.ExecuteNonQueryAsync(ct);
                await claim.CommitAsync(ct);
                throw;
            }
            var acknowledged = DateTimeOffset.UtcNow;
            if (building.HasValue) await binding.Target.ReplaceAsync(Generation(building.Value), state.Key, page, ct);
            await using var done = new NpgsqlCommand($"DELETE FROM {schema}.dirty WHERE key=$1", claim.Connection, claim);
            done.Parameters.AddWithValue(state.Key);
            await done.ExecuteNonQueryAsync(ct);
            if (source is not null)
                await enqueue(claim, new(state.Key, active, source, failures, acknowledged), ct);
        }
    }

    async Task<ClaimState?> LockObserved(NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand($"""
            SELECT key, failed_source, failures{ExtraColumn} FROM {schema}.dirty ORDER BY queued,key LIMIT 1 FOR UPDATE
            """, tx.Connection, tx);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)
            ? new(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.GetInt32(2),
                contextPrefix == null || row.IsDBNull(3) ? null :
                    JsonSerializer.Deserialize<PublicationEdit<PublicationContext>>(row.GetString(3)))
            : null;
    }
}
