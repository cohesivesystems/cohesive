using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Owned PostgreSQL session advisory lease for cooperating operator commands.</summary>
/// <remarks>This does not fence external writes after network partition or server failover.</remarks>
public sealed class PostgresSessionLease : IAsyncDisposable
{
    bool disposed;
    internal NpgsqlConnection Connection { get; }

    PostgresSessionLease(NpgsqlConnection connection) => Connection = connection;

    /// <summary>Acquires an exclusive session lock without waiting.</summary>
    /// <param name="database">Borrowed unpooled data source with the operator's authentication and initialization.</param>
    /// <param name="key">Application-owned lock identity.</param>
    /// <param name="cancellationToken">Cancels acquisition.</param>
    /// <returns>An owned lease; dispose before the data source.</returns>
    /// <exception cref="ArgumentException">The supplied data source enables pooling.</exception>
    /// <exception cref="InvalidOperationException">Another session owns the lock.</exception>
    public static async Task<PostgresSessionLease> AcquireAsync(NpgsqlDataSource database, long key,
        CancellationToken cancellationToken = default)
    {
        RequireUnpooled(database, nameof(database));
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AcquireOwnedAsync(connection, key, cancellationToken).ConfigureAwait(false);
    }

    internal static void RequireUnpooled(NpgsqlDataSource database, string parameter)
    {
        ArgumentNullException.ThrowIfNull(database, parameter);
        if (IsPooled(database))
            throw new ArgumentException("Set Pooling=false so closing the operator session releases its advisory lock.", parameter);
    }

    static bool IsPooled(NpgsqlDataSource database) =>
        new NpgsqlConnectionStringBuilder(database.ConnectionString).Pooling;

    internal static async Task<PostgresSessionLease> AcquireIsolatedAsync(NpgsqlDataSource database, long key,
        CancellationToken cancellationToken)
    {
        if (!IsPooled(database))
            return await AcquireAsync(database, key, cancellationToken).ConfigureAwait(false);

        // Use an unopened template so the lease never occupies a pooled connector.
        await using var template = database.CreateConnection();
        return await AcquireIsolatedAsync(template, key, cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
    {
        var lease = new PostgresSessionLease(connection);
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
            command.Parameters.AddWithValue(key);
            var granted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
            cancellationToken.ThrowIfCancellationRequested();
            if (!granted)
                throw new InvalidOperationException("Another PostgreSQL session owns the operator lease.");
            return lease;
        }
        catch
        {
            // Closing the physical session also covers a grant whose reply was lost.
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>End the unpooled session and release its locks even with a busy reader.</summary>
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try { await Connection.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("PostgreSQL lease cleanup failed: {0}", error.Message);
        }
    }
}
