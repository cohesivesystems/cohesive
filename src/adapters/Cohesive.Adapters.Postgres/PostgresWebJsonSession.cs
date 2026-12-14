using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Bounded keyed JSON reads on connections leased from the reader's own pool.</summary>
/// <typeparam name="TInput">The prepared query input type.</typeparam>
/// <remarks>Use within one trust boundary and dispose promptly. Each call owns one
/// connection until its command and reader finish. Server session state persists
/// across uses of that connection. No result or statement snapshot is shared.
/// If the transport fails, finish pending reads and dispose the session before
/// opening a replacement. Failed statements are never replayed.</remarks>
public sealed class PostgresWebJsonSession<TInput> : IAsyncDisposable
{
    readonly Stack<NpgsqlConnection> available;
    readonly long admissionLimit;
    readonly SemaphoreSlim? slots;
    long admitted;
    readonly Func<NpgsqlConnection, TInput, CancellationToken, Task<PostgresWebJson?>> read;
    Task? disposal;

    internal PostgresWebJsonSession(Stack<NpgsqlConnection> connections,
        Func<NpgsqlConnection, TInput, CancellationToken, Task<PostgresWebJson?>> read, int maxQueuedReads = 0)
    {
        available = connections;
        admissionLimit = (long)connections.Count + maxQueuedReads;
        if (maxQueuedReads > 0) slots = new(connections.Count, connections.Count);
        this.read = read;
    }

    /// <summary>Execute one bounded read. Failures and cancellation propagate without retries.</summary>
    /// <param name="input">Input for this invocation.</param>
    /// <param name="cancellationToken">Cancels waiting, command execution and reading.</param>
    /// <returns>Owned JSON or null for a missing parent.</returns>
    /// <exception cref="ObjectDisposedException">The lease has ended.</exception>
    /// <exception cref="InvalidOperationException">The session admission limit is reached.</exception>
    public async Task<PostgresWebJson?> ReadAsync(TInput input, CancellationToken cancellationToken = default)
    {
        NpgsqlConnection? connection = null;
        // Count waiters as owners so disposal cannot race handoff or cancellation.
        lock (available)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (admitted >= admissionLimit) throw new InvalidOperationException("The session admission limit is reached.");
            admitted++;
            if (slots is null) connection = available.Pop();
        }

        try
        {
            if (connection is null)
            {
                var permits = slots ?? throw new InvalidOperationException("Missing session admission counter.");
                await permits.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (available) connection = available.Pop();
            }
            return await read(connection, input, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (available)
            {
                // A cancelled waiter never took a connection or a permit.
                if (connection is not null)
                {
                    available.Push(connection);
                    slots?.Release();
                }
                admitted--;
            }
        }
    }

    /// <summary>Return every connection to the pool. Finish all reads before disposing.</summary>
    /// <exception cref="InvalidOperationException">A read is still in flight.</exception>
    public ValueTask DisposeAsync()
    {
        lock (available)
        {
            if (admitted != 0)
                throw new InvalidOperationException("Finish all session reads before disposal.");
            if (disposal is null) slots?.Dispose();
            return new(disposal ??= ReleaseAsync(available));
        }
    }

    internal static Task ReleaseAsync(IEnumerable<NpgsqlConnection> connections) =>
        Task.WhenAll(connections.Select(async connection => await connection.DisposeAsync().ConfigureAwait(false)));
}
