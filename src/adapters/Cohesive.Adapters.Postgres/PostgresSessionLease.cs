using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Owned PostgreSQL session advisory lease for cooperating operator commands.</summary>
/// <remarks>This does not fence external writes after network partition or server failover.</remarks>
public sealed class PostgresSessionLease : IAsyncDisposable
{
    readonly long key;
    readonly NpgsqlDataSource? pool;
    bool disposed;
    internal NpgsqlConnection Connection { get; }

    PostgresSessionLease(NpgsqlConnection connection, long key, NpgsqlDataSource? pool)
    {
        Connection = connection;
        this.key = key;
        this.pool = pool;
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
        return await AcquireOwnedAsync(connection, key, cancellationToken, database).ConfigureAwait(false);
    }

    // The caller's session may be busy when the operator unwinds. Take the lock and perform
    // all protected writes on a separate physical session whose lifetime we control.
    internal static async Task<PostgresSessionLease> AcquireIsolatedAsync(NpgsqlConnection template, long key,
        CancellationToken cancellationToken)
    {
        var connection = await OpenIsolatedAsync(template, cancellationToken).ConfigureAwait(false);
        return await AcquireOwnedAsync(connection, key, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<NpgsqlConnection> OpenIsolatedAsync(NpgsqlConnection template,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new NpgsqlConnectionStringBuilder(template.ConnectionString)
            { Pooling = false, Multiplexing = false, Enlist = false };
        var connection = await template.CloneWithAsync(options.ConnectionString, cancellationToken).ConfigureAwait(false);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return connection;
    }

    internal static async Task<PostgresSessionLease> AcquireOwnedAsync(NpgsqlConnection connection, long key,
        CancellationToken cancellationToken, NpgsqlDataSource? pool = null)
    {
        var lease = new PostgresSessionLease(connection, key, pool);
        bool mayHoldLock = false;
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
            command.Parameters.AddWithValue(key);
            cancellationToken.ThrowIfCancellationRequested();
            // If the response is lost after dispatch, still attempt release on this session.
            mayHoldLock = true;
            mayHoldLock = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is true;
            cancellationToken.ThrowIfCancellationRequested();
            if (!mayHoldLock)
                throw new InvalidOperationException("Another PostgreSQL session owns the operator lease.");
            return lease;
        }
        catch
        {
            if (mayHoldLock)
                await lease.DisposeAsync().ConfigureAwait(false);
            else
                await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Releases the owned session. A failed unlock cannot mask an operation failure.</summary>
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            // Closing an unpooled backend releases every session lock, even with an active reader.
            if (pool is not null)
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", Connection);
                command.Parameters.AddWithValue(key);
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            // Clear the owning data source. A separately built pool need not be
            // registered with the connection-string based ClearPool API.
            try { pool!.Clear(); }
            catch (Exception clearError)
            {
                // Also evict through Npgsql's connection-based API if the source failed to clear.
                try { NpgsqlConnection.ClearPool(Connection); }
                catch (Exception fallbackError)
                {
                    System.Diagnostics.Trace.TraceError("PostgreSQL lease eviction failed: {0}", fallbackError.Message);
                }
                System.Diagnostics.Trace.TraceWarning("PostgreSQL pool clear failed: {0}", clearError.Message);
            }
            System.Diagnostics.Trace.TraceWarning("PostgreSQL lease unlock failed: {0}", error.Message);
        }
        finally
        {
            try { await Connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("PostgreSQL lease cleanup failed: {0}", error.Message);
            }
        }
    }
}
