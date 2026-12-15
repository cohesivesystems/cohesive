using System.Buffers.Binary;
using System.Security.Cryptography;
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
    /// <exception cref="ArgumentException">The supplied data source enables pooling or ambient enlistment.</exception>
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
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        if (settings.Pooling || settings.Enlist)
            throw new ArgumentException("Configure the lease source with Pooling=false and Enlist=false so the operator owns its session.", parameter);
    }

    internal static async Task ValidateOperatorAsync(NpgsqlConnection sql, NpgsqlConnection session, CancellationToken ct)
    {
        // A random transaction lock proves both sessions share a lock namespace even
        // when SET ROLE hides the other login's statistics. Only the operator takes
        // a lock. The caller may already be in a long-running transaction.
        long probe = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(long)));
        await using var transaction = await session.BeginTransactionAsync(ct);
        await using var take = new NpgsqlCommand("""
            select current_database(), current_user, pg_try_advisory_xact_lock($1), pg_backend_pid()
            """, session, transaction);
        take.Parameters.AddWithValue(probe);
        await using var reader = await take.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !reader.GetBoolean(2))
            throw new RootedViewOperatorMismatchException();
        await using var check = new NpgsqlCommand("""
            select current_database() = $1 and current_user = $2 and exists (
                select from pg_catalog.pg_locks
                where locktype = 'advisory' and granted and pid = $3
                  and database = (select oid from pg_catalog.pg_database where datname = current_database())
                  -- A bigint advisory key occupies the high and low 32-bit OIDs.
                  and objsubid = 1 and (classid::bigint << 32 | objid::bigint) = $4)
            """, sql);
        check.Parameters.AddWithValue(reader.GetString(0));
        check.Parameters.AddWithValue(reader.GetString(1));
        check.Parameters.AddWithValue(reader.GetInt32(3));
        check.Parameters.AddWithValue(probe);
        if (await check.ExecuteScalarAsync(ct) is not true)
            throw new RootedViewOperatorMismatchException();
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
