using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cohesive.Host.Services;

/// <summary>Runs cursor feeds under the lifetime and failure policy of the .NET host.</summary>
public static class CursorIngestionHosting
{
    /// <summary>Register one independent poller. The factory resolves singleton-safe publishers and clients at startup.</summary>
    /// <typeparam name="TPage">Source response.</typeparam>
    /// <typeparam name="TRecord">Published item.</typeparam>
    /// <param name="services">Host registrations.</param>
    /// <param name="interval">Positive interval between ticks, starting with an immediate poll.</param>
    /// <param name="bind">Create a feed bound to this application's dependencies and checkpoint ledger.</param>
    /// <returns>The host registrations. Repeated calls register distinct workers.</returns>
    public static IServiceCollection AddCursorIngestion<TPage, TRecord>(this IServiceCollection services,
        TimeSpan interval, Func<IServiceProvider, HttpCursorIngestion<TPage, TRecord>> bind) where TPage : class
    {
        ArgumentNullException.ThrowIfNull(bind);
        if (interval.TotalMilliseconds is < 1 or > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(interval));
        services.AddLogging();
        return services.AddSingleton<IHostedService>(sp => new Worker<TPage, TRecord>(
            bind(sp), interval, sp.GetRequiredService<ILogger<Worker<TPage, TRecord>>>()));
    }

    sealed class Worker<TPage, TRecord>(HttpCursorIngestion<TPage, TRecord> feed, TimeSpan interval,
        ILogger<Worker<TPage, TRecord>> logger) : BackgroundService where TPage : class
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            feed.RunAsync(interval, error => logger.LogWarning(
                "Feed acquisition failed ({Failure}). Retrying on the next tick.", error.GetType().Name), stoppingToken);
    }
}
