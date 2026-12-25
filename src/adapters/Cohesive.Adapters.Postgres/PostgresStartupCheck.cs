using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Run a required idempotent database step before dependent work. Only a transient
/// database failure may move that step past host startup, and only on explicit opt-in.</summary>
internal sealed class PostgresStartupCheck(string operation, ILogger logger)
{
    volatile bool ready;
    internal bool IsReady => ready;

    internal async Task RunAsync(Func<CancellationToken, Task> prepare, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await prepare(token).ConfigureAwait(false);
        ready = true;
    }

    internal async Task StartAsync(Func<CancellationToken, Task> prepare, bool retry, CancellationToken token)
    {
        try
        {
            await RunAsync(prepare, token).ConfigureAwait(false);
        }
        catch (NpgsqlException error) when (retry && error.IsTransient && !token.IsCancellationRequested)
        {
            logger.LogWarning("PostgreSQL {Operation} pending after transient failure ({Code}). Dependent work is not ready.",
                operation, error.SqlState ?? error.GetType().Name);
        }
    }

    // Run outside any per-batch exception handler. A schema failure on reconnect must surface.
    internal async Task CompleteAsync(Func<CancellationToken, Task> prepare, CancellationToken stop)
    {
        var seconds = 1;
        while (!ready)
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stop).ConfigureAwait(false);
            await StartAsync(prepare, true, stop).ConfigureAwait(false);
            seconds = Math.Min(30, seconds * 2);
        }
    }
}
