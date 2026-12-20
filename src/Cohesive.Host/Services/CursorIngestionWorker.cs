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
        string revision = "1", Func<IServiceProvider, IngestionRecordIsolation<TRecord>>? isolation = null) where TPage : class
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
            HttpCursorIngestion<TPage, TRecord> Bind(IServiceProvider sp)
            {
                var http = client(sp);
                var sink = publish(sp);
                var progress = ledger(sp);
                var policy = isolation is null ? null : isolation(sp)
                    ?? throw new InvalidOperationException("Missing record isolation policy.");
                if (run.Post is { } post)
                    return new(key, http, post, format, records, nextCursor, sink, progress,
                        (run as BackfillRun)?.Until, revision, run.MaxConcurrency) { Isolation = policy };
                return run is BackfillRun backfill
                    ? new(key, http, run.Path, format, records, nextCursor, sink, progress,
                        backfill.Until, revision, run.MaxConcurrency) { Isolation = policy }
                    : new(key, http, run.Path, format, records, nextCursor, sink, progress,
                        revision, run.MaxConcurrency) { Isolation = policy };
            }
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

internal abstract record CursorRun(string Flow, string Path, int MaxConcurrency)
{
    internal CursorPost? Post { get; init; }
}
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
        => Live(path, every, maxConcurrency, null);

    /// <summary>Poll a read-only JSON POST. Retries can repeat the same request body.</summary>
    public CursorFeedRegistration Live(CursorPost post, TimeSpan every, int maxConcurrency = 1)
        => Live(post?.Path ?? throw new ArgumentNullException(nameof(post)), every, maxConcurrency, post);

    CursorFeedRegistration Live(string path, TimeSpan every, int maxConcurrency, CursorPost? post)
    {
        CursorIngestionHosting.RequireInterval(every);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        register(new LiveRun(flow, path, maxConcurrency, every) { Post = post });
        return this;
    }

    /// <summary>Drain to confirmed exhaustion. Defaults to the independent flow named with a "-backfill" suffix.
    /// Override the flow for separate imports. Only parallelize independent records.</summary>
    public CursorFeedRegistration Backfill(string path, CursorEnd until, string? flow = null, int maxConcurrency = 1)
        => Backfill(path, until, flow, maxConcurrency, null);

    /// <summary>Drain a read-only JSON POST to confirmed exhaustion.</summary>
    public CursorFeedRegistration Backfill(CursorPost post, CursorEnd until, string? flow = null, int maxConcurrency = 1)
        => Backfill(post?.Path ?? throw new ArgumentNullException(nameof(post)), until, flow, maxConcurrency, post);

    CursorFeedRegistration Backfill(string path, CursorEnd until, string? flow, int maxConcurrency, CursorPost? post)
    {
        if (!Enum.IsDefined(until)) throw new ArgumentOutOfRangeException(nameof(until));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        flow ??= this.flow + "-backfill";
        if (flow == this.flow) throw new ArgumentException("Backfill requires an independent flow.", nameof(flow));
        ArgumentException.ThrowIfNullOrWhiteSpace(flow);
        register(new BackfillRun(flow, path, maxConcurrency, until) { Post = post });
        return this;
    }
}
