using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Sequential JSON reads on one connection leased from the reader's own pool.</summary>
/// <typeparam name="TInput">The prepared query input type.</typeparam>
/// <remarks>Dispose promptly. Overlapping operations are rejected, never queued.
/// Each invocation creates and disposes its own command and returns owned bytes.</remarks>
public sealed class PostgresWebJsonSession<TInput> : IAsyncDisposable
{
    const int Idle = 0, Reading = 1, Disposed = 2;
    readonly NpgsqlConnection connection;
    readonly Func<TInput, CancellationToken, Task<PostgresWebJson?>> read;
    int state;

    internal PostgresWebJsonSession(NpgsqlConnection connection, Func<TInput, CancellationToken, Task<PostgresWebJson?>> read)
    {
        this.connection = connection;
        this.read = read;
    }

    /// <summary>Execute one bounded read. Failures and cancellation propagate without retries.</summary>
    /// <param name="input">Input for this invocation.</param>
    /// <param name="cancellationToken">Cancels command execution and reading.</param>
    /// <returns>Owned JSON or null for a missing parent.</returns>
    /// <exception cref="ObjectDisposedException">The lease has ended.</exception>
    /// <exception cref="InvalidOperationException">A read is already in flight.</exception>
    public async Task<PostgresWebJson?> ReadAsync(TInput input, CancellationToken cancellationToken = default)
    {
        var previous = Interlocked.CompareExchange(ref state, Reading, Idle);
        ObjectDisposedException.ThrowIf(previous == Disposed, this);
        if (previous != Idle) throw new InvalidOperationException("A session read is already in progress.");
        try { return await read(input, cancellationToken).ConfigureAwait(false); }
        finally { Volatile.Write(ref state, Idle); }
    }

    /// <summary>Return the connection to the pool. Finish the current read before disposing.</summary>
    public ValueTask DisposeAsync() => Interlocked.CompareExchange(ref state, Disposed, Idle) switch
    {
        Idle => connection.DisposeAsync(),
        Disposed => ValueTask.CompletedTask,
        _ => throw new InvalidOperationException("Finish the current session read before disposal.")
    };
}
