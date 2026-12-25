using System.Text.Json;
using Cohesive.Api.Execution.Services;
using Cohesive.Integrations.Authoring;
using Cohesive.Prelude;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cohesive.Adapters.Postgres.Integrations;

public static partial class PostgresEventSubscriptions
{
    /// <summary>Run an atomic Process for each selected live event in source order per subject.
    /// The target commits before acknowledgement and must handle repeated emission IDs idempotently.</summary>
    /// <typeparam name="TEntity">Publishing entity.</typeparam>
    /// <typeparam name="TFact">Event contract payload.</typeparam>
    /// <typeparam name="TInput">Process admission input.</typeparam>
    /// <param name="services">Application services.</param>
    /// <param name="reaction">Portable source, target and input projection.</param>
    /// <param name="source">Resolve the publishing store.</param>
    /// <param name="target">Resolve the exact prepared Process with its own authorization grant.</param>
    /// <param name="parallelism">Concurrent subjects per page.</param>
    /// <returns>The original service collection.</returns>
    /// <exception cref="ArgumentException">Duplicate identity, invalid arguments or incompatible target.</exception>
    public static IServiceCollection AddPostgresProcessSubscription<TEntity, TFact, TInput>(
        this IServiceCollection services, ProcessSubscription<TEntity, TFact, TInput> reaction,
        Func<IServiceProvider, PostgresCommandStore> source,
        Func<IServiceProvider, IPreparedAtomicProcess<TInput, bool>> target, int parallelism = 4)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(reaction);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        var subscription = reaction.Source;
        Register(services, subscription.Name);
        return services.AddSingleton<IHostedService>(provider =>
        {
            var store = source(provider);
            Validate(store, subscription);
            var command = target(provider);
            var definition = reaction.Target.Definition.Document.Reference;
            if (command.Scope != store.AuthorityScope || command.Document.Reference != definition)
                throw new ArgumentException("The prepared Process must match the declared definition and source scope.", nameof(target));
            var binding = Binding(subscription, "atomic-process/v1:" + JsonSerializer.Serialize(definition));
            PostgresCommandStore.DeliveryRoute[] Restore(string snapshot)
            {
                var project = reaction.Restore(snapshot);
                return [new(null, Handler(subscription, async (id, fact, ct) =>
                {
                    var result = await command.ExecuteAsync(OperationContext.Create(cancellationToken: ct),
                        project(id, fact)).ConfigureAwait(false);
                    return result.RequireResult();
                }))];
            }
            return new Worker(subscription.Name, provider.GetService<ILogger<Worker>>() ?? NullLogger<Worker>.Instance,
                (bound, ct) => store.RunPolicyAsync(binding, reaction.Snapshot, Restore, ct, parallelism, bound), "Process");
        });
    }
}
