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
    readonly int capacity;
    readonly Func<NpgsqlConnection, TInput, CancellationToken, Task<PostgresWebJson?>> read;
    Task? disposal;

    internal PostgresWebJsonSession(Stack<NpgsqlConnection> connections,
        Func<NpgsqlConnection, TInput, CancellationToken, Task<PostgresWebJson?>> read)
    {
        available = connections;
        capacity = connections.Count;
        this.read = read;
    }

    /// <summary>Execute one bounded read. Failures and cancellation propagate without retries.</summary>
    /// <param name="input">Input for this invocation.</param>
    /// <param name="cancellationToken">Cancels command execution and reading.</param>
    /// <returns>Owned JSON or null for a missing parent.</returns>
    /// <exception cref="ObjectDisposedException">The lease has ended.</exception>
    /// <exception cref="InvalidOperationException">All session connections are in use.</exception>
    public async Task<PostgresWebJson?> ReadAsync(TInput input, CancellationToken cancellationToken = default)
    {
        NpgsqlConnection connection;
        // Only the ownership transfer is serialized. Never hold the lock across I/O.
        lock (available)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (available.Count == 0) throw new InvalidOperationException("All session connections are in use.");
            connection = available.Pop();
        }
        try { return await read(connection, input, cancellationToken).ConfigureAwait(false); }
        finally { lock (available) available.Push(connection); }
    }

    /// <summary>Return every connection to the pool. Finish all reads before disposing.</summary>
    /// <exception cref="InvalidOperationException">A read is still in flight.</exception>
    public ValueTask DisposeAsync()
    {
        lock (available)
        {
            if (available.Count != capacity)
                throw new InvalidOperationException("Finish all session reads before disposal.");
            return new(disposal ??= ReleaseAsync(available));
        }
    }

    internal static Task ReleaseAsync(IEnumerable<NpgsqlConnection> connections) =>
        Task.WhenAll(connections.Select(async connection => await connection.DisposeAsync().ConfigureAwait(false)));
}
