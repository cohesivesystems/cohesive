using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.Logging;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Scheduling policy for one mapped entity partition. The due column is unmapped timestamptz metadata.</summary>
public sealed record PostgresDeliveryOptions
{
    /// <summary>Physical retry timestamp, initialized by the application when admitting work.</summary>
    public string DueColumn { get; init; } = "next_attempt";
    /// <summary>Maximum rows claimed and delivered concurrently in one pass.</summary>
    public int Parallelism { get; init; } = 32;
    /// <summary>Time from claim until the same row can be claimed again.</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Combined timeout for provider lookup and submission.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Time between scans when idle or recovering from a transient database error.</summary>
    public TimeSpan IdleDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    internal void Validate(PostgresEntityRepositoryMapping mapping)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Parallelism, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Parallelism, mapping.MaximumBatchItems);
        foreach (var (name, duration) in new[] { (nameof(RetryAfter), RetryAfter),
            (nameof(RequestTimeout), RequestTimeout), (nameof(IdleDelay), IdleDelay) })
            if (duration.TotalMilliseconds is < 1 or > int.MaxValue)
                throw new ArgumentOutOfRangeException(name, "Use a positive duration in milliseconds within Int32 range.");
        var due = PostgresSqlDialect.Identifier(DueColumn);
        if (mapping.VersionColumn.Value == due.Value || mapping.Fields.Any(f => f.Column.Value == due.Value))
            throw new ArgumentException("Delivery scheduling must not overwrite entity data or its version.", nameof(DueColumn));
    }
}

/// <summary>Bind keyed delivery to an existing application outbox represented by entity state.</summary>
public static class PostgresEntityDelivery
{
    /// <summary>Prepare one hosted worker. Requests are considered in declaration order, at most one per row per pass.</summary>
    /// <remarks>The host authorizes this partition and owns immutable provider keys, inputs and retention.
    /// The provider must deduplicate concurrent attempts. No request is made inside a database transaction.</remarks>
    public static PostgresDeliveryWorker DeliverFrom<TEntity>(this PostgresPersistenceRegistration storage,
        DomainEntity<TEntity> entity, string partition, ILogger logger, Action<PostgresDeliveryRoutes<TEntity>> configure,
        PostgresDeliveryOptions? options = null, Func<CancellationToken, OperationContext>? context = null)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configure);
        var mapping = storage.Bindings.Mapping(entity);
        options ??= new();
        options.Validate(mapping);
        var routes = new PostgresDeliveryRoutes<TEntity>(storage, entity, mapping, logger, options.RequestTimeout,
            context ?? (ct => OperationContext.Create(cancellationToken: ct)));
        configure(routes);
        return new(storage.Runtime.DataSource, new(entity.Definition, storage.Runtime, mapping), mapping,
            partition, logger, options, routes.Build());
    }
}

internal sealed record DeliveryRoute(string Predicate, Func<EntitySnapshot, CancellationToken, Task> Deliver);

/// <summary>Physical bindings between declared keyed requests and existing receipt transitions.</summary>
public sealed class PostgresDeliveryRoutes<TEntity> where TEntity : class
{
    readonly List<DeliveryRoute> routes = [];
    readonly HashSet<string> receipts = new(StringComparer.Ordinal);
    readonly PostgresPersistenceRegistration storage;
    readonly DomainEntity<TEntity> entity;
    readonly PostgresEntityRepositoryMapping mapping;
    readonly ILogger logger;
    readonly TimeSpan requestTimeout;
    readonly Func<CancellationToken, OperationContext> context;

    internal PostgresDeliveryRoutes(PostgresPersistenceRegistration storage, DomainEntity<TEntity> entity,
        PostgresEntityRepositoryMapping mapping, ILogger logger, TimeSpan requestTimeout,
        Func<CancellationToken, OperationContext> context)
    {
        this.storage = storage;
        this.entity = entity;
        this.mapping = mapping;
        this.logger = logger;
        this.requestTimeout = requestTimeout;
        this.context = context;
    }

    internal DeliveryRoute[] Build() => routes.Count > 0
        ? [.. routes] : throw new InvalidOperationException("Declare at least one delivery request.");

    /// <summary>Bind an entity request to an exact keyed provider contract.</summary>
    /// <param name="effect">Portable request and completion declaration.</param>
    /// <param name="request">Deployment binding for that protocol and revision.</param>
    /// <exception cref="ArgumentException">The entity, protocol or physical mapping is incompatible, or a receipt repeats.</exception>
    public void Bind<TInput,TReceipt,TOutcome>(EntityRequestEffect<TEntity,TInput,TReceipt,TOutcome> effect,
        IdempotentJsonRequest<TInput,TReceipt> request)
    {
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(request);
        var plan = effect.Definition;
        if (entity != effect.Entity || plan.Request != request.Definition)
            throw new ArgumentException("Delivery requires the declared entity and exact request contract.", nameof(request));
        var target = Column(plan.Receipt, PostgresRelationQueryScalarType.Text);
        Column(plan.Key, PostgresRelationQueryScalarType.Text);
        foreach (var field in plan.Input)
            if (!field.Source.TryGetDirectFieldName(out var name) || !mapping.FieldByName.ContainsKey(name))
                throw new ArgumentException($"Unmapped provider input '{field.Source}'.", nameof(effect));
        var predicate = string.Join(" AND ", plan.Conditions.Select(Predicate));
        var transition = storage.PrepareTransition(entity, effect.Record);
        if (!receipts.Add(target))
            throw new ArgumentException($"Duplicate delivery receipt {target}.", nameof(effect));
        routes.Add(new(predicate, Deliver));

        async Task Deliver(EntitySnapshot claim, CancellationToken ct)
        {
            var (providerKey, payload) = effect.Prepare(claim.Entity.Observation.Value);
            TReceipt result;
            string? expected;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(requestTimeout);
                result = await request.ExecuteAsync(providerKey, payload, timeout.Token).ConfigureAwait(false);
                expected = effect.Reference(result);
                if (string.IsNullOrWhiteSpace(expected))
                    throw new JsonException("Missing provider receipt reference.");
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                logger.LogWarning(error, "Unresolved entity delivery for {Request}. Retrying with the existing key.",
                    request.Definition.Definition.DefinitionId.Value);
                return;
            }

            await storage.InTransactionAsync(async tx =>
            {
                var applied = await transition.ApplyIfCurrentAsync(tx, context(ct), claim.PartitionKey,
                    claim.Entity.EntityId.Value, result, new(providerKey), claim.ConcurrencyToken).ConfigureAwait(false);
                if (applied == null) return false;
                if (!effect.Retains(applied.State, providerKey, expected))
                    throw new InvalidOperationException($"Transition did not retain the exact receipt and key for {target}.");
                return true;
            }, ct).ConfigureAwait(false);
        }
    }

    string Predicate(EffectCondition condition) => condition.Test switch
    {
        EffectFieldTest.True => $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Boolean)}",
        EffectFieldTest.False => $"NOT e.{Column(condition.Field, PostgresRelationQueryScalarType.Boolean)}",
        EffectFieldTest.Empty => $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Text)} = ''",
        EffectFieldTest.Nonempty => $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Text)} <> ''",
        _ => throw new NotSupportedException($"Unsupported eligibility condition at '{condition.Node}'.")
    };

    string Column(FieldPath path, PostgresRelationQueryScalarType type)
    {
        if (!path.TryGetDirectFieldName(out var name) || !mapping.FieldByName.TryGetValue(name, out var field)
            || field.ScalarType != type)
            throw new ArgumentException($"Expected a directly mapped {type} field at '{path}'.", nameof(path));
        return field.Column.ToSql(PostgresSqlDialect.Instance);
    }
}
