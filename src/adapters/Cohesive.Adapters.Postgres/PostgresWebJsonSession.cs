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
    readonly Stack<NpgsqlCommand> available;
    readonly long admissionLimit;
    readonly SemaphoreSlim? slots;
    long admitted;
    readonly Func<NpgsqlCommand, TInput, CancellationToken, Task<PostgresWebJson?>> read;
    Task? disposal;

    internal PostgresWebJsonSession(Stack<NpgsqlCommand> commands,
        Func<NpgsqlCommand, TInput, CancellationToken, Task<PostgresWebJson?>> read, int maxQueuedReads = 0)
    {
        available = commands;
        admissionLimit = (long)commands.Count + maxQueuedReads;
        if (maxQueuedReads > 0) slots = new(commands.Count, commands.Count);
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
        NpgsqlCommand? command = null;
        // Count waiters as owners so disposal cannot race handoff or cancellation.
        lock (available)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (admitted >= admissionLimit) throw new InvalidOperationException("The session admission limit is reached.");
            admitted++;
            if (slots is null) command = available.Pop();
        }

        try
        {
            if (command is null)
            {
                var permits = slots ?? throw new InvalidOperationException("Missing session admission counter.");
                await permits.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (available) command = available.Pop();
            }
            return await read(command, input, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The reader is closed. Drop every input before making the slot
            // visible, including after a failed or cancelled statement.
            if (command is not null)
            {
                for (var i = 0; i < command.Parameters.Count; i++)
                    command.Parameters[i].Value = null;
            }

            lock (available)
            {
                // A cancelled waiter never took a command or a permit.
                if (command is not null)
                {
                    available.Push(command);
                    slots?.Release();
                }
                admitted--;
            }
        }
    }

    /// <summary>Dispose every command and return its connection to the pool. Finish all reads before disposing.</summary>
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

    internal static Task ReleaseAsync(IEnumerable<NpgsqlCommand> commands) =>
        Task.WhenAll(commands.Select(async command =>
        {
            await using var connection = command.Connection;
            await command.DisposeAsync().ConfigureAwait(false);
        }));
}
