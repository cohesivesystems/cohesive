using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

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
    /// <exception cref="InvalidOperationException">Another reader owns the name, its persisted binding differs,
    /// or the starting emission cannot be resolved within the declared scope and contract.</exception>
    public static Task SubscribeAsync<TEntity, TFact>(this PostgresCommandStore store,
        EntityEventSubscription<TEntity, TFact> subscription,
        Func<EmissionId, TFact, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken, int parallelism = 4)
        where TEntity : notnull where TFact : notnull
    {
        Validate(store, subscription);
        ArgumentNullException.ThrowIfNull(deliver);
        return store.RunSubscriptionAsync(Binding(subscription),
            Handler(subscription, deliver), cancellationToken, parallelism);
    }

    static PostgresCommandStore.Subscriber Binding<TEntity, TFact>(
        EntityEventSubscription<TEntity, TFact> subscription, string? delivery = null)
        where TEntity : notnull where TFact : notnull =>
        new(subscription.Name, subscription.Contract, delivery, subscription.FilterFingerprint, subscription.StartAfter);

    static Func<PostgresEntityOutboxEntry, int, CancellationToken, Task<bool>> Handler<TEntity, TFact>(
        EntityEventSubscription<TEntity, TFact> subscription,
        Func<EmissionId, TFact, CancellationToken, Task<bool>> deliver)
        where TEntity : notnull where TFact : notnull =>
        async (entry, first, ct) =>
        {
            var envelopes = entry.Commit.Envelopes;
            for (var i = first; i < envelopes.Length; i++)
            {
                var envelope = envelopes[i];
                if (subscription.TryRead(envelope, out var fact) &&
                    !await deliver(envelope.Context.EmissionId, fact, ct).ConfigureAwait(false))
                    return false;
            }
            return true;
        };

    static void Validate<TEntity, TFact>(PostgresCommandStore store, EntityEventSubscription<TEntity, TFact> subscription)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(subscription);
        if (store.Repository.EntityDefinition.Shape.Id != subscription.EntityId)
            throw new ArgumentException($"Subscription '{subscription.Name}' belongs to another entity.", nameof(subscription));
    }

    /// <summary>Register one hosted sender. Resolve the prepared store before starting the host.</summary>
    /// <remarks>Startup checks the starting emission and exclusive ownership, then pins the consumer binding.
    /// After startup a permanent reader error stops this subscription and leaves unacknowledged work pending.</remarks>
    /// <typeparam name="TEntity">Source entity.</typeparam>
    /// <typeparam name="TFact">Committed payload.</typeparam>
    /// <param name="services">Host registrations.</param>
    /// <param name="webhook">Typed consumer, transport and acknowledgement policy.</param>
    /// <param name="source">Resolve the store used for committing the producer commands.</param>
    /// <param name="parallelism">Maximum number of concurrent subjects.</param>
    /// <param name="historyRecipient">Opt into durable history under this recipient. Register a singleton
    /// PostgresWebhookHistory and initialize it before starting the host.</param>
    /// <returns>The same collection.</returns>
    /// <exception cref="ArgumentException">A required argument is missing, parallelism is invalid or the name is reused.</exception>
    public static IServiceCollection AddPostgresWebhook<TEntity, TFact>(this IServiceCollection services,
        WebhookDelivery<TEntity, TFact> webhook, Func<IServiceProvider, PostgresCommandStore> source,
        int parallelism = 4, string? historyRecipient = null) where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(webhook);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        if (historyRecipient is not null) ArgumentException.ThrowIfNullOrWhiteSpace(historyRecipient);
        var name = webhook.Subscription.Name;
        if (services.Any(d => d.ServiceType == typeof(Registration) && Equals(d.ServiceKey, name)))
            throw new ArgumentException($"Webhook subscriber '{name}' is already registered.", nameof(webhook));
        services.AddKeyedSingleton(name, new Registration());
        return services.AddSingleton<IHostedService>(provider =>
        {
            var store = source(provider);
            Validate(store, webhook.Subscription);
            var binding = Binding(webhook.Subscription,
                FormattableString.Invariant($"webhook/v1:{(int)webhook.Acknowledgement}:{webhook.Destination.AbsoluteUri}"));
            Func<EmissionId, TFact, CancellationToken, Task<bool>> deliver = webhook.DeliverAsync;
            if (historyRecipient is not null)
                deliver = provider.GetRequiredService<PostgresWebhookHistory>().Bind(
                    historyRecipient, store.BindingFingerprint(binding), webhook);
            var handler = Handler(webhook.Subscription, deliver);
            return new Worker(name, provider.GetService<ILogger<Worker>>() ?? NullLogger<Worker>.Instance,
                (bound, ct) => store.RunSubscriptionAsync(binding, handler, ct, parallelism, bound));
        });
    }

    sealed class Registration;

    sealed class Worker(string name, ILogger logger, Func<Action, CancellationToken, Task> run) : BackgroundService
    {
        readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await run(() => ready.TrySetResult(), stoppingToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error) when (DeliveryLoop.CanIsolate(error, stoppingToken))
                {
                    // Startup must report conflicting ownership. Once bound, a failed reader
                    // cannot take down unrelated API commands or other subscriptions.
                    if (error is not (NpgsqlException { IsTransient: true } or TimeoutException))
                    {
                        if (!ready.TrySetException(error))
                            logger.LogError("Webhook reader {Subscriber} stopped after {Failure}. Progress remains pending.",
                                name, DeliveryLoop.FailureCode(error));
                        return;
                    }
                    logger.LogWarning("Webhook reader {Subscriber} reconnecting after {Failure}.",
                        name, DeliveryLoop.FailureCode(error));
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                }
            }
        }
    }
}
