using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Execute bounded reads on commands leased from the prepared query's own pool.</summary>
/// <typeparam name="TInput">The prepared query input type.</typeparam>
/// <typeparam name="TResult">The declared query result type.</typeparam>
/// <remarks>Each statement has its own snapshot. Session state persists until disposal.
/// Scope the lease to one trust boundary and dispose it before the data source.
/// No failed statement is replayed. Replace the session after a provider failure.</remarks>
public sealed class PostgresQuerySession<TInput, TResult> : IAsyncDisposable
{
    readonly Stack<NpgsqlCommand> available;
    readonly long admissionLimit;
    readonly SemaphoreSlim? slots;
    long admitted;
    readonly Func<NpgsqlCommand, TInput, CancellationToken, ValueTask<TResult>> read;
    Task? disposal;

    internal PostgresQuerySession(Stack<NpgsqlCommand> commands,
        Func<NpgsqlCommand, TInput, CancellationToken, ValueTask<TResult>> read, int maxQueuedReads = 0)
    {
        available = commands;
        admissionLimit = (long)commands.Count + maxQueuedReads;
        if (maxQueuedReads > 0) slots = new(commands.Count, commands.Count);
        this.read = read;
    }

    /// <summary>Execute one bounded read. Failures and cancellation propagate without retries.</summary>
    /// <param name="input">Input for this invocation.</param>
    /// <param name="cancellationToken">Cancels waiting, command execution and reading.</param>
    /// <returns>The declared result, including the query’s empty-result policy.</returns>
    /// <exception cref="ObjectDisposedException">The lease has ended.</exception>
    /// <exception cref="InvalidOperationException">The session admission limit is reached.</exception>
    public async Task<TResult> ReadAsync(TInput input, CancellationToken cancellationToken = default)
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
