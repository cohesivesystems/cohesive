using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Prelude;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.Runtime;
using Cohesive.Storage.Processes;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Latest admitted reaction for a subject, projected from the native checkpoint.</summary>
public sealed record ProcessReactionStatus<TInput, TResult>(EmissionId Emission, TInput Input,
    RequestContractReference? Pending, ExecutionTerminalOutcomeKind Terminal, TResult? Result)
{
    /// <summary>True while cancellation is settling a request or reversing a confirmed receipt.</summary>
    public bool Cancelling { get; init; }
}

/// <summary>Outcome of an authorized request to withdraw the current reaction.</summary>
public enum ReactionCancellation
{
    /// <summary>No admitted event for this subject.</summary>
    Missing,
    /// <summary>The event or request differs, or the cancellation window closed.</summary>
    Conflict,
    /// <summary>Cancellation is durably requested but has not settled.</summary>
    Pending,
    /// <summary>The cancelled terminal is durable.</summary>
    Cancelled,
    /// <summary>Concurrent activity prevented confirmation. Retry the same event.</summary>
    Retry
}

/// <summary>Read Process progress by subject without driving requests or moving the subscription cursor.</summary>
public sealed class PostgresProcessMonitor<TInput, TResult>
{
    readonly PostgresCommandStore source;
    internal PostgresCommandStore Source => source;
    readonly string authority;
    internal string Authority => authority;
    readonly ObservationValue? releaseOn;
    readonly PostgresProcessDurableStore store;
    readonly CompiledProcessPlan plan;
    readonly DurableProcessRequests requests;
    readonly Cohesive.Storage.KeyedAsyncLock<string> withdrawals = new();
    readonly string owner = Guid.NewGuid().ToString("N");

    internal PostgresProcessMonitor(PostgresCommandStore source, PostgresCommandStore.Subscriber binding,
        CompiledProcessPlan plan, DurableProcessRequests requests, ObservationValue? releaseOn = null)
    {
        this.source = source;
        this.releaseOn = releaseOn;
        this.plan = plan;
        this.requests = requests;
        authority = JsonSerializer.Serialize(new[] { source.CursorTable, binding.Name, source.BindingFingerprint(binding) });
        store = new(source.Database, new(authority));
    }

    internal async Task PrepareAsync(CancellationToken ct)
    {
        // Only an index. The durable checkpoint remains authoritative for input, phase and receipts.
        if (source.SchemaMode == PostgresSchemaInitialization.CreateIfMissing)
        {
            await store.EnsureCreatedAsync(OperationContext.Create(cancellationToken: ct)).ConfigureAwait(false);
            await using var create = source.Database.CreateCommand("""
                CREATE TABLE IF NOT EXISTS cohesive.subscription_process_heads (
                    authority text NOT NULL, subject text NOT NULL, sequence bigint NOT NULL,
                    ordinal integer NOT NULL, emission text NOT NULL, PRIMARY KEY(authority, subject))
                """);
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await using var check = source.Database.CreateCommand(
                "SELECT authority,subject,sequence,ordinal,emission FROM cohesive.subscription_process_heads LIMIT 0");
            await check.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await store.ListInstancesAsync(OperationContext.Create(cancellationToken: ct), null, 1).ConfigureAwait(false);
        }
        if (releaseOn.HasValue)
        {
            await using var claims = source.Database.CreateCommand(source.SchemaMode == PostgresSchemaInitialization.CreateIfMissing
                ? """
                  CREATE TABLE IF NOT EXISTS cohesive.subscription_process_claims (
                      authority text NOT NULL, subject text NOT NULL, emission text NOT NULL,
                      PRIMARY KEY(authority, subject))
                  """
                : "SELECT authority,subject,emission FROM cohesive.subscription_process_claims LIMIT 0");
            await claims.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Read the most recent admitted event. Returns null before the first admission.</summary>
    public async Task<ProcessReactionStatus<TInput, TResult>?> ReadAsync(OperationContext context, string subject)
    {
        var id = await HeadAsync(context, subject).ConfigureAwait(false);
        if (id is null) return null;
        var checkpoint = await CheckpointAsync(context, id).ConfigureAwait(false);
        var terminal = checkpoint.Continuation.Terminal;
        var pending = checkpoint.DurableOperations.LastOrDefault(o => o.Status != DurableOperationStatus.Dispositioned);
        var input = checkpoint.Start.Request.Input?.Value ?? throw new InvalidOperationException("Missing Process input.");
        return new(new(id), input.Deserialize<TInput>()!, pending?.Request.Contract, terminal.Kind,
            terminal.Detail?.Value?.Value is { } value ? value.Deserialize<TResult>() : default)
        { Cancelling = checkpoint.Control.Mode == ProcessControlMode.Cancelling };
    }

    async Task<string?> HeadAsync(OperationContext context, string subject)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        await using var query = source.Database.CreateCommand(
            "SELECT emission FROM cohesive.subscription_process_heads WHERE authority=$1 AND subject=$2");
        query.Parameters.AddWithValue(authority);
        query.Parameters.AddWithValue(subject);
        return await query.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false) as string;
    }

    async Task<ProcessDurableCheckpoint> CheckpointAsync(OperationContext context, string id) =>
        (await store.LoadAsync(context, new(id)).ConfigureAwait(false))?.Checkpoint
        ?? throw new InvalidOperationException("Missing subscription Process checkpoint.");

    /// <summary>Withdraw the current event only at the specified compensable request.
    /// The host authorizes the actor first. Recovery continues in the subscription worker.</summary>
    /// <param name="context">Physical operation and cancellation context.</param>
    /// <param name="subject">Entity identity within this subscription partition.</param>
    /// <param name="eventId">Exact publication identity observed by the operator.</param>
    /// <param name="pending">The sole request at which withdrawal is allowed.</param>
    /// <param name="actor">Authenticated operator identity.</param>
    /// <param name="evidence">Reference to the authorizing policy decision.</param>
    /// <returns>Whether the requested withdrawal is confirmed, refused, missing or uncertain.</returns>
    public async Task<ReactionCancellation> CancelIfPendingAsync(OperationContext context, string subject,
        string eventId, RequestContractReference pending, string actor, string evidence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence);
        ArgumentNullException.ThrowIfNull(pending);
        // Coalesce competing control attempts locally without waiting for provider I/O.
        // The durable fence still arbitrates with the worker and any replacement host.
        using var gate = await withdrawals.AcquireAsync(eventId, context.CancellationToken).ConfigureAwait(false);
        var current = await HeadAsync(context, subject).ConfigureAwait(false);
        if (current is null) return ReactionCancellation.Missing;
        if (current != eventId) return ReactionCancellation.Conflict;
        var instance = new ProcessInstanceId(eventId);
        var checkpoint = await CheckpointAsync(context, eventId).ConfigureAwait(false);
        if (checkpoint.Control.Mode == ProcessControlMode.Cancelled) return ReactionCancellation.Cancelled;
        if (checkpoint.Control.Mode == ProcessControlMode.Cancelling) return ReactionCancellation.Pending;
        if (checkpoint.Continuation.OutstandingRequests is not [var wait] || wait.Contract != pending ||
            plan.GetNode(wait.Node) is not Cohesive.Processes.IR.RequestProcessNode request ||
            !request.Outcomes.All(o => o.OnCancellation is not null))
            return ReactionCancellation.Conflict;

        var key = "cancel/" + eventId;
        var provenance = plan.Document.Metadata.Provenance;
        var command = new CancelProcessCommand(ProcessControlCommand.CurrentSchemaVersion,
            new(new(key), new(key), instance, new(actor, source.AuthorityScope, evidence), context.UtcNow, provenance),
            new(checkpoint.ContinuationIdentity, checkpoint.Control.Revision), new("subscription.cancel"));
        var activation = new ProcessActivationContext(source.AuthorityScope, new(eventId),
            new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit), provenance);
        var runtime = Runtime(new(eventId));
        // A physical revision may change while the same request is awaiting a reply.
        // Never rebase cancellation onto another continuation, wait or control revision.
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var decision = await runtime.CancelIfPendingAsync(context, plan, command, activation, wait)
                .ConfigureAwait(false);
            if (decision.Disposition is ProcessDurableRuntimeDisposition.Applied or ProcessDurableRuntimeDisposition.Replayed)
                return Status(decision.Snapshot?.Checkpoint.Control.Mode);

            var observed = await CheckpointAsync(context, eventId).ConfigureAwait(false);
            var status = Status(observed.Control.Mode);
            if (status != ReactionCancellation.Retry) return status;
            if (!observed.Continuation.OutstandingRequests.Contains(wait)) return ReactionCancellation.Conflict;
            if (attempt >= maxAttempts ||
                decision.Disposition is not (ProcessDurableRuntimeDisposition.RevisionConflict or
                    ProcessDurableRuntimeDisposition.StaleFence or ProcessDurableRuntimeDisposition.LeaseExpired) ||
                observed.ContinuationIdentity != checkpoint.ContinuationIdentity ||
                observed.Control.Revision != checkpoint.Control.Revision)
                return ReactionCancellation.Retry;
        }

        static ReactionCancellation Status(ProcessControlMode? mode) => mode switch
        {
            ProcessControlMode.Cancelling => ReactionCancellation.Pending,
            ProcessControlMode.Cancelled => ReactionCancellation.Cancelled,
            _ => ReactionCancellation.Retry
        };
    }

    ProcessDurableRuntime Runtime(EmissionId emission) =>
        new(store, RequestOnly.Instance, new(owner, TimeSpan.FromSeconds(2)),
            requests.Bindings, operationAdapterResolver: requests.Adapters(emission));

    internal async Task<bool> DriveAsync(
        string subject, long sequence, int ordinal, EmissionId emission, Func<ValueTask<(bool Ready, TInput Input)>> project, CancellationToken ct)
    {
        var context = OperationContext.Create(cancellationToken: ct);
        var instance = new ProcessInstanceId(emission.Value);
        var start = (await store.LoadAsync(context, instance).ConfigureAwait(false))?.Checkpoint.Start;
        if (start is null)
        {
            var (ready, input) = await project().ConfigureAwait(false);
            if (!ready) return false;
            var now = DateTimeOffset.UtcNow;
            var control = new ProcessControlCommandContext(new(emission.Value), new(emission.Value), instance,
                new("subscription", source.AuthorityScope, "subscription/" + authority), now, plan.Document.Metadata.Provenance);
            start = new(new(ProcessStartRequest.CurrentSchemaVersion, plan.DefinitionReference, control,
                new(instance, new("attempt/1")), PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(input!))), now);
        }
        var runtime = Runtime(emission);
        var initialized = await runtime.InitializeAsync(context, plan, start).ConfigureAwait(false);
        if (initialized.Disposition is not (ProcessDurableRuntimeDisposition.Applied or ProcessDurableRuntimeDisposition.Replayed))
            return false; // A competing admission may have won. Reload its exact start on redelivery.

        // Retry repairs a crash between initialization and indexing. Old replays cannot regress a head.
        await using var head = source.Database.CreateCommand("""
            INSERT INTO cohesive.subscription_process_heads AS h (authority,subject,sequence,ordinal,emission) VALUES ($1,$2,$3,$4,$5)
            ON CONFLICT (authority,subject) DO UPDATE SET sequence=$3,ordinal=$4,emission=$5
            WHERE (h.sequence,h.ordinal) < ($3,$4)
            """);
        head.Parameters.AddWithValue(authority);
        head.Parameters.AddWithValue(subject);
        head.Parameters.AddWithValue(sequence);
        head.Parameters.AddWithValue(ordinal);
        head.Parameters.AddWithValue(emission.Value);
        await head.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var run = await runtime.RunRequestsAsync(context, plan, start).ConfigureAwait(false);
        var terminal = run.Snapshot?.Checkpoint.Continuation.Terminal;
        if (releaseOn is { } expected && terminal?.Kind == ExecutionTerminalOutcomeKind.Completed &&
            terminal.Detail?.Value?.Value is { } result && result.Equals(expected))
        {
            // Retry this exact cleanup before acknowledging. Late recovery cannot unlock a successor.
            await using var release = source.Database.CreateCommand("""
                DELETE FROM cohesive.subscription_process_claims WHERE authority=$1 AND subject=$2 AND emission=$3
                """);
            release.Parameters.AddWithValue(authority);
            release.Parameters.AddWithValue(subject);
            release.Parameters.AddWithValue(emission.Value);
            await release.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return terminal?.Kind is
            ExecutionTerminalOutcomeKind.Completed or ExecutionTerminalOutcomeKind.Failed or ExecutionTerminalOutcomeKind.Cancelled;
    }

    sealed class RequestOnly : IProcessReferenceHost
    {
        internal static RequestOnly Instance { get; } = new();
        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) => throw new NotSupportedException();
        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) => throw new NotSupportedException();
        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) => throw new NotSupportedException();
    }
}

public static partial class PostgresEventSubscriptions
{
    sealed class AdmissionReader(PostgresCommandStore store) : IProcessInputReader
    {
        public Func<string, CancellationToken, Task<T?>> Required<T>(DomainEntity<T> entity) where T : class
        {
            var storage = store.PublicationOwner ?? throw new InvalidOperationException(
                "Entity input requires a publication bound through the same persistence registration.");
            var partition = store.AuthorityScope.Tenant ?? throw new InvalidOperationException(
                "Entity input requires a partition-scoped publication.");
            var repository = storage.Repository(entity);
            return (id, ct) => repository.TryGetEntity(OperationContext.Create(cancellationToken: ct), id,
                new(partitionKey: partition));
        }
    }

    /// <summary>Run a durable request Process per matching event, in order per subject.
    /// Resolve the keyed PostgresProcessMonitor by subscription name for retained progress.</summary>
    public static IServiceCollection AddPostgresDurableProcessSubscription<TEntity, TFact, TInput, TResult>(
        this IServiceCollection services, DurableProcessSubscription<TEntity, TFact, TInput, TResult> reaction,
        Func<IServiceProvider, PostgresCommandStore> source, int parallelism = 4)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(reaction);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        var subscription = reaction.Source;
        Register(services, subscription.Name);
        var delivery = "durable-process/v1:" + JsonSerializer.Serialize(reaction.Plan.DefinitionReference);
        if (reaction.ExclusiveReleaseResult is { } expected)
            delivery += "/exclusive-per-subject/v1:" + JsonSerializer.Serialize(expected.Deserialize<TResult>());
        if (reaction.RouteFingerprint is { } join)
            delivery += "/required-route/v1:" + join;
        var binding = Binding(subscription, delivery);
        services.AddKeyedSingleton<PostgresProcessMonitor<TInput, TResult>>(subscription.Name, (provider, _) =>
        {
            var store = source(provider);
            Validate(store, subscription);
            if (reaction.ExclusiveReleaseResult.HasValue &&
                !ReferenceEquals((store.RequiredPublication as ExclusiveAdmission)?.Declaration, reaction))
                throw new InvalidOperationException("Exclusive admission requires the same reaction on the publishing transition.");
            return new(store, binding, reaction.Plan, reaction.Requests, reaction.ExclusiveReleaseResult);
        });
        return services.AddSingleton<IHostedService>(provider =>
        {
            var monitor = provider.GetRequiredKeyedService<PostgresProcessMonitor<TInput, TResult>>(subscription.Name);
            var restore = reaction.Bind(new AdmissionReader(monitor.Source));
            PostgresCommandStore.DeliveryRoute[] Restore(string snapshot)
            {
                var project = restore(snapshot);
                return [new(null, async (entry, first, ct) =>
                {
                    for (var i = first; i < entry.Commit.Envelopes.Length; i++)
                    {
                        var envelope = entry.Commit.Envelopes[i];
                        if (!subscription.TryRead(envelope, out var fact)) continue;
                        var id = envelope.Context.EmissionId;
                        if (!await monitor.DriveAsync(
                            entry.Commit.Entity.Entity.EntityId.Value, entry.Sequence, i, id,
                            () => project(id, fact, ct), ct).ConfigureAwait(false)) return false;
                    }
                    return true;
                })];
            }
            return new Worker(subscription.Name, provider.GetService<ILogger<Worker>>() ?? NullLogger<Worker>.Instance,
                async (bound, ct) =>
                {
                    await monitor.PrepareAsync(ct).ConfigureAwait(false);
                    await monitor.Source.RunPolicyAsync(binding, reaction.Snapshot, Restore, ct, parallelism, () =>
                    {
                        if (reaction.ExclusiveReleaseResult.HasValue &&
                            monitor.Source.RequiredPublication is ExclusiveAdmission admission)
                            admission.Enable(monitor.Authority);
                        bound();
                    }).ConfigureAwait(false);
                }, "durable Process");
        });
    }
}
