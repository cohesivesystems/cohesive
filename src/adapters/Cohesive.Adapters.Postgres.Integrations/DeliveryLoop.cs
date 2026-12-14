using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

// Manual intent delivery still propagates exceptions to its caller. Hosted delivery keeps polling.
internal static class DeliveryLoop
{
    internal static bool Retryable(Exception error) => error is HttpRequestException or IOException
        or JsonException or OperationCanceledException or TimeoutException or NpgsqlException { IsTransient: true };

    // Only isolate faults inside a claimed row or the hosted poll loop. Configuration and
    // schema admission still run before the host starts, outside these exception boundaries.
    internal static bool CanIsolate(Exception error, CancellationToken stop) =>
        !stop.IsCancellationRequested && error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    internal static string FailureCode(Exception error) =>
        error is PostgresException pg ? pg.SqlState : error.GetType().Name;

    // A failed parking write cannot prove ownership or durability. Leave the existing
    // lease and key in place and distinguish uncertainty from a superseded claim.
    internal static async Task<int?> TryParkAsync(NpgsqlCommand command, ILogger logger, string scope,
        Exception original, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error) when (CanIsolate(error, ct))
        {
            logger.LogError("Delivery in {Scope} failed with {Failure}. Parking failed with {ParkingFailure}. Check the pending claim.",
                scope, FailureCode(original), FailureCode(error));
            return null;
        }
    }

    internal static async Task RunAsync(Func<CancellationToken, Task<bool>> scan, TimeSpan idleDelay,
        ILogger logger, string scope, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (await scan(stop).ConfigureAwait(false)) continue;
            }
            catch (Exception error) when (CanIsolate(error, stop))
            {
                logger.Log(Retryable(error) ? LogLevel.Warning : LogLevel.Error,
                    "Delivery scan in {Scope} deferred after {Failure}.", scope, FailureCode(error));
            }
            await Task.Delay(idleDelay, stop).ConfigureAwait(false);
        }
    }
}
