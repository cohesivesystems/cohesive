using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cohesive.Host.Services;

/// <summary>Runs cursor feeds under the lifetime and failure policy of the .NET host.</summary>
public static class CursorIngestionHosting
{
    /// <summary>Declare one page contract and publication binding. Register each consumer with Live or Backfill.
    /// Factories run once per consumer and must resolve singleton-safe dependencies.</summary>
    public static CursorFeedRegistration AddCursorFeed<TPage, TRecord>(this IServiceCollection services,
        IngestionLedgerAddress address, Func<IServiceProvider, HttpClient> client, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        Func<IServiceProvider, IProcessPublication<TRecord>> publish, Func<IServiceProvider, IIngestionLedger> ledger,
        string revision = "1") where TPage : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(nextCursor);
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentNullException.ThrowIfNull(ledger);

        return new(address.Flow, run =>
        {
            var key = address with { Flow = run.Flow };
            if (services.Any(d => d.ServiceType == typeof(CursorRun) && key.Equals(d.ServiceKey)))
                throw new ArgumentException("Declare a distinct cursor flow for each consumer.", nameof(run.Flow));

            services.AddKeyedSingleton<CursorRun>(key, run);
            HttpCursorIngestion<TPage, TRecord> Bind(IServiceProvider sp) =>
                run is BackfillRun backfill
                    ? new(key, client(sp), run.Path, format, records, nextCursor, publish(sp), ledger(sp),
                        backfill.Until, revision, run.MaxConcurrency)
                    : new(key, client(sp), run.Path, format, records, nextCursor, publish(sp), ledger(sp),
                        revision, run.MaxConcurrency);
            if (run is LiveRun live)
                services.AddCursorIngestion(live.Every, Bind);
            else
                services.AddSingleton<IHostedService>(sp => new BackfillWorker<TPage, TRecord>(Bind(sp)));
        });
    }

    sealed class BackfillWorker<TPage, TRecord>(HttpCursorIngestion<TPage, TRecord> feed)
        : BackgroundService where TPage : class
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => feed.RunBackfillAsync(stoppingToken);
    }

    internal static void RequireInterval(TimeSpan interval)
    {
        if (interval.TotalMilliseconds is < 1 or > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(interval));
    }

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
        RequireInterval(interval);
        services.AddLogging();
        return services.AddSingleton<IHostedService>(sp =>
        {
            var feed = bind(sp);
            if (feed.End is not null)
                throw new InvalidOperationException("A periodic cursor worker requires a live feed.");
            return new Worker<TPage, TRecord>(feed, interval, sp.GetRequiredService<ILogger<Worker<TPage, TRecord>>>());
        });
    }

    sealed class Worker<TPage, TRecord>(HttpCursorIngestion<TPage, TRecord> feed, TimeSpan interval,
        ILogger<Worker<TPage, TRecord>> logger) : BackgroundService where TPage : class
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            feed.RunAsync(interval, error => logger.LogWarning(
                "Feed acquisition failed ({Failure}). Retrying on the next tick.", error.GetType().Name), stoppingToken);
    }
}

internal abstract record CursorRun(string Flow, string Path, int MaxConcurrency);
internal sealed record LiveRun(string Flow, string Path, int MaxConcurrency, TimeSpan Every)
    : CursorRun(Flow, Path, MaxConcurrency);
internal sealed record BackfillRun(string Flow, string Path, int MaxConcurrency, CursorEnd Until)
    : CursorRun(Flow, Path, MaxConcurrency);

/// <summary>Host policies for independent consumers of the same page and command contract.</summary>
public sealed class CursorFeedRegistration
{
    readonly Action<CursorRun> register;
    readonly string flow;

    internal CursorFeedRegistration(string flow, Action<CursorRun> register)
        => (this.register, this.flow) = (register, flow);

    /// <summary>Poll immediately and on each tick. Transient reads retry at the next tick.</summary>
    public CursorFeedRegistration Live(string path, TimeSpan every, int maxConcurrency = 1)
    {
        CursorIngestionHosting.RequireInterval(every);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        register(new LiveRun(flow, path, maxConcurrency, every));
        return this;
    }

    /// <summary>Drain to confirmed exhaustion. Defaults to the independent flow named with a "-backfill" suffix.
    /// Override the flow for separate imports. Only parallelize independent records.</summary>
    public CursorFeedRegistration Backfill(string path, CursorEnd until, string? flow = null, int maxConcurrency = 1)
    {
        if (!Enum.IsDefined(until)) throw new ArgumentOutOfRangeException(nameof(until));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        flow ??= this.flow + "-backfill";
        if (flow == this.flow) throw new ArgumentException("Backfill requires an independent flow.", nameof(flow));
        ArgumentException.ThrowIfNullOrWhiteSpace(flow);
        register(new BackfillRun(flow, path, maxConcurrency, until));
        return this;
    }
}
