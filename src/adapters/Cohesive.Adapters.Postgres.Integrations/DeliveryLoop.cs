using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

// Manual intent delivery still propagates exceptions to its caller. Hosted delivery keeps polling.
internal static class DeliveryLoop
{
    internal static bool Retryable(Exception error) => error is HttpRequestException or IOException
        or JsonException or OperationCanceledException or TimeoutException or NpgsqlException { IsTransient: true };

    internal static bool RowFailure(Exception error) => error is InvalidOperationException or ArgumentException
        or InvalidCastException or FormatException or OverflowException or NpgsqlException;

    internal static async Task RunAsync(Func<CancellationToken, Task<bool>> scan, TimeSpan idleDelay,
        ILogger logger, string scope, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (await scan(stop).ConfigureAwait(false)) continue;
            }
            catch (Exception error) when (!stop.IsCancellationRequested && Retryable(error))
            {
                logger.LogWarning("Delivery in {Scope} deferred after {Failure}.", scope, error.GetType().Name);
            }
            await Task.Delay(idleDelay, stop).ConfigureAwait(false);
        }
    }
}
