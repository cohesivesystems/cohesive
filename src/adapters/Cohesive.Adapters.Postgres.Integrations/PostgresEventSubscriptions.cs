using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Bind typed subscriptions to the durable direct-command outbox and its per-subject progress.</summary>
public static class PostgresEventSubscriptions
{
    /// <summary>Read matching events in commit order per subject. A false result retries the entire commit.</summary>
    /// <typeparam name="TEntity">Entity stored in the outbox.</typeparam>
    /// <typeparam name="TFact">Typed event payload.</typeparam>
    /// <param name="store">Single-authority direct command store.</param>
    /// <param name="subscription">Stable, exclusive consumer name and exact contract.</param>
    /// <param name="deliver">Acknowledge one event, deduplicating by stable emission ID.</param>
    /// <param name="cancellationToken">Stop the reader without advancing an unfinished commit.</param>
    /// <param name="parallelism">Maximum concurrent subjects.</param>
    /// <returns>The running subscription until cancellation or a non-retryable error.</returns>
    /// <exception cref="ArgumentException">A required argument is absent or the entity does not match.</exception>
    public static Task SubscribeAsync<TEntity, TFact>(this PostgresCommandStore store,
        EntityEventSubscription<TEntity, TFact> subscription,
        Func<EmissionId, TFact, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken, int parallelism = 4)
        where TEntity : notnull where TFact : notnull
    {
        Validate(store, subscription);
        ArgumentNullException.ThrowIfNull(deliver);
        return store.SubscribeAsync(subscription.Name, async (entry, ct) =>
        {
            foreach (var envelope in entry.Commit.Envelopes)
                if (subscription.TryRead(envelope, out var fact) &&
                    !await deliver(envelope.Context.EmissionId, fact, ct).ConfigureAwait(false))
                    return false;
            return true;
        }, cancellationToken, parallelism);
    }

    static void Validate<TEntity, TFact>(PostgresCommandStore store, EntityEventSubscription<TEntity, TFact> subscription)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(subscription);
        if (store.Repository.EntityDefinition.Shape.Id != subscription.EntityId)
            throw new ArgumentException($"Subscription '{subscription.Name}' belongs to another entity.", nameof(subscription));
    }

    /// <summary>Register one hosted sender. Resolve the prepared store before starting the host.</summary>
    /// <typeparam name="TEntity">Source entity.</typeparam>
    /// <typeparam name="TFact">Committed payload.</typeparam>
    /// <param name="services">Host registrations.</param>
    /// <param name="webhook">Typed consumer, transport and acknowledgement policy.</param>
    /// <param name="source">Resolve the store used for committing the producer commands.</param>
    /// <param name="parallelism">Maximum number of concurrent subjects.</param>
    /// <returns>The same collection.</returns>
    /// <exception cref="ArgumentException">A required argument is missing, parallelism is invalid or the name is reused.</exception>
    public static IServiceCollection AddPostgresWebhook<TEntity, TFact>(this IServiceCollection services,
        WebhookDelivery<TEntity, TFact> webhook, Func<IServiceProvider, PostgresCommandStore> source,
        int parallelism = 4) where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(webhook);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        var name = webhook.Subscription.Name;
        if (services.Any(d => d.ServiceType == typeof(Subscriber) && Equals(d.ServiceKey, name)))
            throw new ArgumentException($"Webhook subscriber '{name}' is already registered.", nameof(webhook));
        services.AddKeyedSingleton(name, new Subscriber());
        return services.AddSingleton<IHostedService>(provider =>
        {
            var store = source(provider);
            Validate(store, webhook.Subscription);
            return new Worker(ct => store.SubscribeAsync(webhook.Subscription, webhook.DeliverAsync, ct, parallelism));
        });
    }

    sealed class Subscriber;

    sealed class Worker(Func<CancellationToken, Task> run) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => run(stoppingToken);
    }
}
