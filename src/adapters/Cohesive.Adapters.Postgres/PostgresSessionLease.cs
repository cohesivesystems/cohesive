using System.Runtime.CompilerServices;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Owned PostgreSQL session advisory lease for cooperating operator commands.</summary>
/// <remarks>This does not fence external writes after network partition or server failover.</remarks>
public sealed class PostgresSessionLease : IAsyncDisposable
{
    // PostgreSQL permits recursive acquisition by the same session. Reject overlapping
    // operator calls even if the caller accidentally reuses a borrowed connection.
    static readonly ConditionalWeakTable<NpgsqlConnection, object> Borrowed = new();
    readonly NpgsqlConnection connection;
    readonly long key;
    readonly bool ownsConnection;
    bool disposed;
    PostgresSessionLease(NpgsqlConnection connection, long key, bool ownsConnection)
    {
        this.connection = connection;
        this.key = key;
        this.ownsConnection = ownsConnection;
    }

    /// <summary>Acquires an exclusive session lock without waiting.</summary>
    /// <param name="database">Borrowed connection pool.</param>
    /// <param name="key">Application-owned lock identity.</param>
    /// <param name="cancellationToken">Cancels acquisition.</param>
    /// <returns>An owned lease; dispose before the pool.</returns>
    /// <exception cref="InvalidOperationException">Another session owns the lock.</exception>
    public static async Task<PostgresSessionLease> AcquireAsync(NpgsqlDataSource database, long key,
        CancellationToken cancellationToken = default)
    {
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AcquireAsync(connection, key, true, cancellationToken).ConfigureAwait(false);
        }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    // A borrowed connection keeps the lease on the session that performs the protected writes.
    internal static async Task<PostgresSessionLease> AcquireAsync(NpgsqlConnection connection, long key,
        bool ownsConnection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ownsConnection && !Borrowed.TryAdd(connection, new object()))
            throw new InvalidOperationException("This connection already owns an operator lease.");
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
            command.Parameters.AddWithValue(key);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                return new(connection, key, ownsConnection);
        }
        catch
        {
            if (!ownsConnection)
                Borrowed.Remove(connection);
            // Cancellation can race a successful server-side grant.
            NpgsqlConnection.ClearPool(connection);
            await connection.CloseAsync().ConfigureAwait(false);
            throw;
        }
        if (!ownsConnection)
            Borrowed.Remove(connection);
        throw new InvalidOperationException("Another PostgreSQL session owns the operator lease.");
    }

    /// <summary>Releases the lease. Failed unlocks evict pooled connections without masking an operation failure.</summary>
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
            command.Parameters.AddWithValue(key);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException)
        {
            NpgsqlConnection.ClearPool(connection);
            await connection.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            if (ownsConnection)
                await connection.DisposeAsync().ConfigureAwait(false);
            else
                Borrowed.Remove(connection);
        }
    }
}
