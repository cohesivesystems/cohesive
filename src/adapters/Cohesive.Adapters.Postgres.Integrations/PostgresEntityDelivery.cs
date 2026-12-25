using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Set RequestTimeout alone to derive the claim lease. RetryAfter must cover RequestTimeout plus 250 ms. MaximumRetryDelay must cover RetryAfter.</summary>
public sealed record PostgresDeliveryOptions
{
    /// <summary>Allow the host to start after a transient database failure. The worker retries
    /// schema validation before its first claim. Permanent schema errors still fail the worker.</summary>
    public bool RetryTransientStartup { get; init; }

    /// <summary>Physical retry timestamp, initialized by the application when admitting work.</summary>
    public string DueColumn { get; init; } = "next_attempt";
    /// <summary>Store the failure code in unmapped nullable text column delivery_park_reason for inspection after restart.</summary>
    public bool PersistParkReason { get; init; }
    /// <summary>Maximum rows claimed and delivered concurrently in one pass.</summary>
    public int Parallelism { get; init; } = 32;

    static readonly TimeSpan RecordingMargin = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan DefaultLease = TimeSpan.FromSeconds(2);
    readonly TimeSpan? explicitLease;

    // Keep the distinction through object initializers and record copies. Invalid
    // timeouts are diagnosed by Validate, even when adding the margin would overflow.
    TimeSpan MinimumLease => RequestTimeout > TimeSpan.MaxValue - RecordingMargin
        ? TimeSpan.MaxValue : RequestTimeout + RecordingMargin;

    /// <summary>Lease before another claim. Defaults to the greater of 2 s and RequestTimeout + 250 ms.
    /// An explicit value must cover RequestTimeout + 250 ms and fit within MaximumRetryDelay if set.</summary>
    public TimeSpan RetryAfter
    {
        get => explicitLease ?? (MinimumLease > DefaultLease ? MinimumLease : DefaultLease);
        init => explicitLease = value;
    }

    /// <summary>Optional cap on backoff. Must be at least RetryAfter, including its derived default.
    /// Set equal to RetryAfter for a fixed lease. Omit both to adapt to RequestTimeout.</summary>
    public TimeSpan? MaximumRetryDelay { get; init; }
    /// <summary>Combined lookup and submission timeout (default 1 s). Set this alone for automatic scheduling.
    /// If setting RetryAfter explicitly, allow at least RequestTimeout + 250 ms for recording.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Time between scans when idle or recovering from a transient database error.</summary>
    public TimeSpan IdleDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    internal void Validate(PostgresEntityRepositoryMapping mapping)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Parallelism, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Parallelism, mapping.MaximumBatchItems);
        foreach (var (name, duration) in new[] { (nameof(RequestTimeout), RequestTimeout),
            (nameof(RetryAfter), RetryAfter), (nameof(IdleDelay), IdleDelay) })
            if (duration.TotalMilliseconds is < 1 or > int.MaxValue)
                throw new ArgumentOutOfRangeException(name, "Use a positive duration in milliseconds within Int32 range.");
        if (RetryAfter < MinimumLease)
            throw new ArgumentOutOfRangeException(nameof(RetryAfter), RetryAfter,
                $"RequestTimeout {RequestTimeout} needs RetryAfter of at least {MinimumLease} (includes 250 ms for recording). " +
                "Omit RetryAfter and MaximumRetryDelay to derive the lease.");
        if (MaximumRetryDelay is { } maximum && maximum < RetryAfter)
            throw new ArgumentOutOfRangeException(nameof(MaximumRetryDelay), maximum,
                $"The cap must cover RetryAfter {RetryAfter}. Omit MaximumRetryDelay to use the default backoff.");
        var due = PostgresSqlDialect.Identifier(DueColumn);
        if (due.Value is "delivery_key" or "delivery_attempts" ||
            mapping.VersionColumn.Value is "delivery_key" or "delivery_attempts" ||
            mapping.Fields.Any(f => f.Column.Value is "delivery_key" or "delivery_attempts"))
            throw new ArgumentException("Reserve delivery_key and delivery_attempts for delivery metadata.", nameof(mapping));
        if (PersistParkReason && (due.Value == "delivery_park_reason" ||
            mapping.VersionColumn.Value == "delivery_park_reason" ||
            mapping.Fields.Any(f => f.Column.Value == "delivery_park_reason")))
            throw new ArgumentException("Reserve delivery_park_reason for delivery metadata.", nameof(mapping));
        if (mapping.VersionColumn.Value == due.Value || mapping.Fields.Any(f => f.Column.Value == due.Value))
            throw new ArgumentException("Delivery scheduling must not overwrite entity data or its version.", nameof(DueColumn));
    }
}

/// <summary>Bind keyed delivery to an existing application outbox represented by entity state.</summary>
public static class PostgresEntityDelivery
{
    /// <summary>Declare the delivery metadata alongside a mapped entity for schema creation and validation.</summary>
    /// <typeparam name="TEntity">Entity owning the request effects.</typeparam>
    /// <param name="schema">The schema being built.</param>
    /// <param name="entity">Mapped entity to schedule.</param>
    /// <param name="options">Use the same due column and parking settings as the worker.</param>
    /// <returns>The same schema builder.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">Duplicate declaration or incompatible mapping.</exception>
    /// <exception cref="InvalidOperationException">The schema has already been built.</exception>
    public static PostgresEntitySchemaBuilder Delivery<TEntity>(this PostgresEntitySchemaBuilder schema,
        DomainEntity<TEntity> entity, PostgresDeliveryOptions? options = null) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(entity);
        options ??= new();
        schema.Attach(entity.Definition.StateShape.QualifiedId, mapping =>
        {
            options.Validate(mapping);
            System.Collections.Immutable.ImmutableArray<PostgresCatalogSchema.Column> columns = [
                new(options.DueColumn, "timestamp with time zone", true, DefaultNow: true),
                new("delivery_key", "text", false),
                new("delivery_attempts", "integer", true, DefaultValue: 0)
            ];
            return options.PersistParkReason ? columns.Add(new("delivery_park_reason", "text", false)) : columns;
        });
        return schema;
    }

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
        var routes = new PostgresDeliveryRoutes<TEntity>(storage, entity, mapping, options,
            context ?? (ct => OperationContext.Create(cancellationToken: ct)));
        configure(routes);
        return new(storage.Runtime.DataSource, new(entity.Definition, storage.Runtime, mapping), mapping, entity.Definition,
            partition, logger, options, routes.Build());
    }
}

/// <summary>Stable categories for operator diagnostics. No request, key or exception text is persisted.</summary>
public enum DeliveryParkReason
{
    /// <summary>The row could not be decoded.</summary>
    InvalidSnapshot,
    /// <summary>The selected key changed after the first claim.</summary>
    OutstandingKeyChanged,
    /// <summary>The completion changed a retained key or did not clear a consumed key.</summary>
    CompletionKeyMismatch,
    /// <summary>The completion did not retain the confirmed reference.</summary>
    ReceiptMismatch,
    /// <summary>The transition left a decision pending or its projection did not match.</summary>
    DecisionMismatch,
    /// <summary>A non-transient database error prevented delivery.</summary>
    StorageFailure,
    /// <summary>Other failure or a code from a newer worker.</summary>
    Unknown
}

internal sealed class DeliveryFault(DeliveryParkReason reason) : InvalidOperationException(reason.ToString())
{
    internal DeliveryParkReason Reason { get; } = reason;
}

internal sealed record DeliveryRoute(string Predicate, string Key, bool Fallback,
    Func<EntitySnapshot, string, string?, CancellationToken, Task<DeliveryResult>> Deliver);

internal readonly record struct DeliveryResult(bool Recorded, string? Checkpoint = null, bool Deferred = false);

/// <summary>Physical bindings between declared keyed requests and existing receipt transitions.</summary>
public sealed class PostgresDeliveryRoutes<TEntity> where TEntity : class
{
    readonly List<DeliveryRoute> routes = [];
    readonly Dictionary<string, RequestContractReference> receipts = new(StringComparer.Ordinal);
    readonly HashSet<RequestContractReference> observations = [];
    readonly HashSet<RequestContractReference> required = [];
    readonly PostgresPersistenceRegistration storage;
    readonly DomainEntity<TEntity> entity;
    readonly PostgresEntityRepositoryMapping mapping;
    readonly string release;
    readonly string releaseFallback;
    readonly TimeSpan requestTimeout;
    readonly Func<CancellationToken, OperationContext> context;

    internal PostgresDeliveryRoutes(PostgresPersistenceRegistration storage, DomainEntity<TEntity> entity,
        PostgresEntityRepositoryMapping mapping, PostgresDeliveryOptions options,
        Func<CancellationToken, OperationContext> context)
    {
        this.storage = storage;
        this.entity = entity;
        this.mapping = mapping;
        requestTimeout = options.RequestTimeout;
        var dialect = PostgresSqlDialect.Instance;
        var due = PostgresSqlDialect.Identifier(options.DueColumn).ToSql(dialect);
        release = Release("");
        releaseFallback = Release(", delivery_fallback = NULL");
        string Release(string extra) => $"""
            UPDATE {mapping.Table.ToSql(dialect)}
            SET delivery_key = NULL, delivery_attempts = 0{extra}, {due} = statement_timestamp()
            WHERE {mapping.FieldByName[mapping.PartitionField].Column.ToSql(dialect)} = $1
              AND {mapping.FieldByName[mapping.IdentityField].Column.ToSql(dialect)} = $2
            """;
        this.context = context;
    }

    /// <summary>Require this worker to handle every request in an integration, including its exact revision and fingerprint.</summary>
    /// <remarks>Opt in for models owned by this worker. Repeated requirements combine. Bind order still controls priority.</remarks>
    /// <param name="model">The independent request inventory, frozen by this call.</param>
    /// <exception cref="ArgumentException">The integration has no requests.</exception>
    /// <exception cref="InvalidOperationException">The integration is incomplete.</exception>
    public void RequireAll<TSelection>(IntegrationModel<TSelection> model) where TSelection : class
    {
        ArgumentNullException.ThrowIfNull(model);
        var requests = model.RequestContracts;
        if (requests.IsEmpty)
            throw new ArgumentException("The integration declares no requests.", nameof(model));
        required.UnionWith(requests);
    }

    internal DeliveryRoute[] Build()
    {
        // Compare contracts after every binding, including when no routes survived configuration.
        if (required.Count > 0)
        {
            var missing = required.Except(receipts.Values).Except(observations)
                .OrderBy(request => request.Definition.DefinitionId.Value, StringComparer.Ordinal)
                .ThenBy(request => request.Definition.RevisionId.Value, StringComparer.Ordinal)
                .ToArray();
            if (missing.Length > 0)
                throw new MissingDeliveryHandlerException(missing);
        }
        return routes.Count > 0 ? [.. routes] : throw new InvalidOperationException("Declare at least one delivery request.");
    }

    /// <summary>Bind an entity request to an exact keyed provider contract.</summary>
    /// <param name="effect">Portable request and completion declaration.</param>
    /// <param name="request">Deployment binding for that protocol and revision.</param>
    /// <exception cref="ArgumentException">The entity, protocol or physical mapping is incompatible, or a receipt repeats.</exception>
    public void Bind<TInput,TReceipt,TOutcome>(EntityRequestEffect<TEntity,TInput,TReceipt,TOutcome> effect,
        IdempotentJsonRequest<TInput,TReceipt> request)
    {
        ArgumentNullException.ThrowIfNull(request);
        BindReceipt(effect, request.Definition, request.ExecuteAsync);
    }

    /// <summary>Recover the provider and connection from the entity's pinned delivery identity.</summary>
    /// <param name="effect">Effect whose key field stores the result of RequestDestination.Pin.</param>
    /// <param name="providers">Exact bindings available to both new and retained work.</param>
    /// <exception cref="ArgumentException">An entity, request contract or mapping does not match.</exception>
    public void Bind<TInput,TReceipt,TOutcome>(EntityRequestEffect<TEntity,TInput,TReceipt,TOutcome> effect,
        RequestProviders<TInput,TReceipt> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        BindReceipt(effect, providers.Definition, providers.ExecuteAsync);
    }

    void BindReceipt<TInput,TReceipt,TOutcome>(EntityRequestEffect<TEntity,TInput,TReceipt,TOutcome> effect,
        RequestContractReference contract, Func<string,TInput,CancellationToken,Task<TReceipt>> execute)
    {
        ArgumentNullException.ThrowIfNull(effect);
        var plan = effect.Definition;
        if (entity != effect.Entity || plan.Request != contract)
            throw new ArgumentException("Delivery requires the declared entity and exact request contract.", nameof(contract));
        var target = Column(plan.Receipt, PostgresRelationQueryScalarType.Text);
        BindCore(target, plan.Key, plan.Input, plan.Conditions, effect.Record, effect.Prepare, contract, Single(execute), (_, _, receipt) =>
        {
            var expected = effect.Reference(receipt);
            if (string.IsNullOrWhiteSpace(expected))
                throw new JsonException("Missing provider receipt reference.");
            return (receipt, expected);
        }, (state, key, _, expected) => effect.RetentionFailure(state, key, expected));
    }

    /// <summary>Bind a typed terminal success or refusal to one fenced completion transition.</summary>
    /// <remarks>Project only recognized dispositions. Throw JsonException on an unknown response to defer it.</remarks>
    public void Bind<TInput,TResult,TFailure,TDisposition,TOutcome>(
        EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> effect,
        IdempotentJsonRequest<TInput,ProviderDecision<TResult,TFailure>> request,
        Func<ProviderDecision<TResult,TFailure>,TDisposition> project)
    {
        ArgumentNullException.ThrowIfNull(project);
        Bind(effect, request, (_, _, decision) => project(decision));
    }

    /// <summary>Project a decision with the same pinned key and typed input used for the provider call.</summary>
    public void Bind<TInput,TResult,TFailure,TDisposition,TOutcome>(
        EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> effect,
        IdempotentJsonRequest<TInput,ProviderDecision<TResult,TFailure>> request,
        Func<string,TInput,ProviderDecision<TResult,TFailure>,TDisposition> project)
    {
        ArgumentNullException.ThrowIfNull(request);
        BindDecision(effect, request.Definition,
            Single<TInput,ProviderDecision<TResult,TFailure>>(request.ExecuteAsync), project);
    }

    /// <summary>Record the winning account with its receipt, or a terminal refusal after all offers decline.</summary>
    /// <remarks>Requires a nullable, unmapped delivery_fallback text column. Each validated intermediate
    /// refusal commits under the claim fence. The next claim resumes without contacting earlier accounts.</remarks>
    /// <param name="effect">Entity decision with a fenced completion transition.</param>
    /// <param name="request">Recovery protocol for the pinned plan.</param>
    /// <param name="accepted">Project the winning identity and receipt into retained state.</param>
    /// <param name="exhausted">Project the last refusal when no account accepted.</param>
    /// <exception cref="ArgumentException">Missing argument, mismatched request or invalid mapping.</exception>
    public void Bind<TInput,TResult,TFailure,TDisposition,TOutcome>(
        EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> effect,
        RequestProviderFallback<TInput,TResult,TFailure> request,
        Func<RoutedReceipt<TResult>,TDisposition> accepted, Func<TFailure,TDisposition> exhausted)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(exhausted);
        BindDecision<TInput,TResult,ProviderDecision<RoutedReceipt<TResult>,TFailure>,TDisposition,TOutcome>(
            effect, request.Definition, request.AdvanceAsync, (_, _, decision) => decision switch
            {
                ProviderDecision<RoutedReceipt<TResult>,TFailure>.Accepted ok => accepted(ok.Receipt),
                ProviderDecision<RoutedReceipt<TResult>,TFailure>.Rejected no => exhausted(no.Reason),
                _ => throw new JsonException("Unknown provider disposition.")
            }, fallback: true);
    }

    /// <summary>Commit the quote round before contacting the winning account. Legacy keys bypass quoting.</summary>
    /// <param name="effect">Original entity decision and completion transition.</param>
    /// <param name="request">Keyed reservation fallback protocol.</param>
    /// <param name="quotes">Side-effect-free quote bindings and shared response window.</param>
    /// <param name="accepted">Retain the winning identity and receipt.</param>
    /// <param name="exhausted">Retain a permanent refusal.</param>
    /// <param name="noOffer">Settle an empty quote round.</param>
    /// <exception cref="ArgumentException">Invalid binding, projection, mapping or insufficient request timeout.</exception>
    public void Bind<TInput,TResult,TFailure,TQuote,TDisposition,TOutcome>(
        EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> effect,
        RequestProviderFallback<TInput,TResult,TFailure> request, ProviderQuoteRound<TInput,TQuote> quotes,
        Func<RoutedReceipt<TResult>,TDisposition> accepted, Func<TFailure,TDisposition> exhausted, Func<TDisposition> noOffer)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(quotes);
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(exhausted);
        ArgumentNullException.ThrowIfNull(noOffer);
        if (quotes.Window >= requestTimeout)
            throw new ArgumentException("The delivery timeout must exceed the quote window.", nameof(quotes));
        BindDecision<TInput,TResult,TDisposition,TDisposition,TOutcome>(effect, request.Definition,
            (key, payload, progress, ct) => quotes.AdvanceAsync(request, key, payload, progress,
                accepted, exhausted, noOffer, ct), (_, _, value) => value, fallback: true);
        observations.Add(quotes.Definition);
    }

    delegate Task<ProviderFallbackStep<TResponse>> Execute<TInput,TResponse>(
        string identity, TInput input, string? checkpoint, CancellationToken ct);

    static Execute<TInput,TResponse> Single<TInput,TResponse>(
        Func<string,TInput,CancellationToken,Task<TResponse>> execute) =>
        async (identity, input, _, ct) => new ProviderFallbackStep<TResponse>.Complete(
            await execute(identity, input, ct).ConfigureAwait(false));

    void BindDecision<TInput,TResult,TResponse,TDisposition,TOutcome>(
        EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> effect,
        RequestContractReference contract, Execute<TInput,TResponse> execute,
        Func<string,TInput,TResponse,TDisposition> project, bool fallback = false)
    {
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(project);
        if (entity != effect.Entity || effect.Request != contract)
            throw new ArgumentException("Delivery requires the declared entity and exact request contract.", nameof(contract));
        var key = Column(effect.Key, PostgresRelationQueryScalarType.Text);
        BindCore("decision:" + key, effect.Key, effect.Input, effect.Conditions, effect.Record, effect.Prepare,
            contract, execute, (providerKey, input, decision) =>
            {
                var value = project(providerKey, input, decision) ?? throw new JsonException("Missing provider disposition.");
                return (value, value);
            }, effect.RetentionFailure, fallback);
    }

    void BindCore<TInput,TResponse,TCompletion,TExpected,TOutcome>(string target, FieldPath identity,
        IEnumerable<EffectInputField> fields, IEnumerable<EffectCondition> conditions,
        Transition<TEntity,TCompletion,TOutcome> record,
        Func<ObservationValue,(string Key, TInput Input)> prepare, RequestContractReference contract,
        Execute<TInput,TResponse> execute,
        Func<string,TInput,TResponse,(TCompletion Input, TExpected Expected)> project,
        Func<TEntity,string,TInput,TExpected,EffectRetentionFailure?> failure, bool fallback = false)
    {
        var key = Column(identity, PostgresRelationQueryScalarType.Text);
        foreach (var field in fields)
            if (!field.Source.TryGetDirectFieldName(out var name) || !mapping.FieldByName.ContainsKey(name))
                throw new ArgumentException($"Unmapped provider input '{field.Source}'.", nameof(fields));
        var predicate = string.Join(" AND ", conditions.Select(Predicate));
        var transition = storage.PrepareTransition(entity, record);
        if (!receipts.TryAdd(target, contract))
            throw new DuplicateDeliveryTargetException(receipts[target].Definition.DefinitionId.Value,
                contract.Definition.DefinitionId.Value, target);
        routes.Add(new(predicate, key, fallback, Deliver));

        async Task<DeliveryResult> Deliver(EntitySnapshot claim, string pinnedKey, string? checkpoint, CancellationToken ct)
        {
            var (providerKey, payload) = prepare(claim.Entity.Observation.Value);
            if (!string.Equals(providerKey, pinnedKey, StringComparison.Ordinal))
                throw new DeliveryFault(DeliveryParkReason.OutstandingKeyChanged);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(requestTimeout);
            if (!fallback && checkpoint != null)
                throw new DeliveryFault(DeliveryParkReason.OutstandingKeyChanged);
            var step = await execute(providerKey, payload, checkpoint, timeout.Token).ConfigureAwait(false);
            if (step is ProviderFallbackStep<TResponse>.Deferred)
                return new(false, Deferred: true);
            if (step is ProviderFallbackStep<TResponse>.Continue progress)
                return new(false, progress.Checkpoint);
            var response = ((ProviderFallbackStep<TResponse>.Complete)step).Decision;
            var (result, expected) = project(providerKey, payload, response);

            var recorded = await storage.InTransactionAsync(async tx =>
            {
                var applied = await transition.ApplyIfCurrentAsync(tx, context(ct), claim.PartitionKey,
                    claim.Entity.EntityId.Value, result, new(providerKey), claim.ConcurrencyToken).ConfigureAwait(false);
                if (applied == null) return false;
                if (failure(applied.State, providerKey, payload, expected) is { } mismatch)
                    throw new DeliveryFault(mismatch switch
                    {
                        EffectRetentionFailure.KeyMismatch => DeliveryParkReason.CompletionKeyMismatch,
                        EffectRetentionFailure.ReceiptMismatch => DeliveryParkReason.ReceiptMismatch,
                        EffectRetentionFailure.DecisionMismatch => DeliveryParkReason.DecisionMismatch,
                        _ => DeliveryParkReason.Unknown
                    });
                // We still hold the row lock. Make a dependent effect immediately eligible on commit.
                var transaction = tx.Borrow(storage);
                await using var clear = new NpgsqlCommand(fallback ? releaseFallback : release, transaction.Connection, transaction);
                clear.Parameters.AddWithValue(claim.PartitionKey);
                clear.Parameters.AddWithValue(claim.Entity.EntityId.Value);
                if (await clear.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                    throw new InvalidOperationException("Lost the entity row while releasing the delivery claim.");
                return true;
            }, ct).ConfigureAwait(false);
            return new(recorded);
        }
    }

    string Predicate(EffectCondition condition) => condition.Test switch
    {
        EffectFieldTest.True => $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Boolean)}",
        EffectFieldTest.False => $"NOT e.{Column(condition.Field, PostgresRelationQueryScalarType.Boolean)}",
        EffectFieldTest.Empty => $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Text)} = ''",
        EffectFieldTest.Nonempty => $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Text)} <> ''",
        EffectFieldTest.EqualsText when condition.ExpectedText is { Length: > 0 } label &&
            label.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') =>
            $"e.{Column(condition.Field, PostgresRelationQueryScalarType.Text)} COLLATE \"C\" = '{label}'",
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

/// <summary>Two registered requests use the same terminal receipt or decision key.</summary>
public sealed class DuplicateDeliveryTargetException : ArgumentException
{
    internal DuplicateDeliveryTargetException(string first, string second, string target)
        : base($"Requests '{first}' and '{second}' both use {target}. " +
            "Give each decision a distinct key column and each receipt a distinct target.") { }
}

/// <summary>One or more required integration contracts have no matching route on this worker.</summary>
public sealed class MissingDeliveryHandlerException : Cohesive.Prelude.PreparationException
{
    internal MissingDeliveryHandlerException(RequestContractReference[] missing)
        : base("delivery", "delivery.missingHandler", "Missing delivery handlers for " +
            string.Join(", ", missing.Select(r => $"{r.Definition.DefinitionId.Value}@{r.Definition.RevisionId.Value}")) +
            ". Bind each required request to its matching provider.") => Missing = Array.AsReadOnly(missing);

    /// <summary>Exact missing contracts, ordered by operation and revision.</summary>
    public IReadOnlyList<RequestContractReference> Missing { get; }
}
