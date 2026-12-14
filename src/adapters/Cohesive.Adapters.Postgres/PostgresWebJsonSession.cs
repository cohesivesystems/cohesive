using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Bounded keyed JSON reads on connections leased from the reader's own pool.</summary>
/// <typeparam name="TInput">The prepared query input type.</typeparam>
/// <remarks>Use within one trust boundary and dispose promptly. Each call owns one
/// command and its connection until its reader finishes. Server session state persists
/// across uses of that connection. No result or statement snapshot is shared.
/// If the provider fails, finish pending reads and dispose the session before
/// opening a replacement. Failed statements are never replayed.</remarks>
public sealed class PostgresWebJsonSession<TInput> : IAsyncDisposable
{
    readonly PostgresQuerySession<TInput, PostgresWebJson?> session;

    internal PostgresWebJsonSession(Stack<NpgsqlCommand> commands,
        Func<NpgsqlCommand, TInput, CancellationToken, Task<PostgresWebJson?>> read, int maxQueuedReads = 0) =>
        session = new(commands, (command, input, token) => new(read(command, input, token)), maxQueuedReads);

    /// <summary>Execute one bounded read. Failures and cancellation propagate without retries.</summary>
    /// <param name="input">Input for this invocation.</param>
    /// <param name="cancellationToken">Cancels waiting, command execution and reading.</param>
    /// <returns>Owned JSON or null for a missing parent.</returns>
    /// <exception cref="ObjectDisposedException">The lease has ended.</exception>
    /// <exception cref="InvalidOperationException">The session admission limit is reached.</exception>
    public Task<PostgresWebJson?> ReadAsync(TInput input, CancellationToken cancellationToken = default) =>
        session.ReadAsync(input, cancellationToken);

    /// <summary>Return all leased connections after the last read finishes.</summary>
    public ValueTask DisposeAsync() => session.DisposeAsync();
}
