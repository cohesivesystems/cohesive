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
    RequestContractReference? Pending, ExecutionTerminalOutcomeKind Terminal, TResult? Result);

/// <summary>Read Process progress by subject without driving requests or moving the subscription cursor.</summary>
public sealed class PostgresProcessMonitor<TInput, TResult>
{
    readonly PostgresCommandStore source;
    internal PostgresCommandStore Source => source;
    readonly string authority;
    readonly PostgresProcessDurableStore store;
    readonly string owner = Guid.NewGuid().ToString("N");

    internal PostgresProcessMonitor(PostgresCommandStore source, PostgresCommandStore.Subscriber binding)
    {
        this.source = source;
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
    }

    /// <summary>Read the most recent admitted event. Returns null before the first admission.</summary>
    public async Task<ProcessReactionStatus<TInput, TResult>?> ReadAsync(OperationContext context, string subject)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        await using var query = source.Database.CreateCommand(
            "SELECT emission FROM cohesive.subscription_process_heads WHERE authority=$1 AND subject=$2");
        query.Parameters.AddWithValue(authority);
        query.Parameters.AddWithValue(subject);
        if (await query.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false) is not string id) return null;
        var checkpoint = (await store.LoadAsync(context, new(id)).ConfigureAwait(false))?.Checkpoint
            ?? throw new InvalidOperationException("Missing subscription Process checkpoint.");
        var terminal = checkpoint.Continuation.Terminal;
        var pending = checkpoint.DurableOperations.LastOrDefault(o => o.Status != DurableOperationStatus.Dispositioned);
        var input = checkpoint.Start.Request.Input?.Value ?? throw new InvalidOperationException("Missing Process input.");
        return new(new(id), input.Deserialize<TInput>()!, pending?.Request.Contract, terminal.Kind,
            terminal.Detail?.Value?.Value is { } value ? value.Deserialize<TResult>() : default);
    }

    internal async Task<bool> DriveAsync(CompiledProcessPlan plan, DurableProcessRequests requests,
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
        var runtime = new ProcessDurableRuntime(store, RequestOnly.Instance, new(owner, TimeSpan.FromSeconds(2)),
            requests.Bindings, operationAdapterResolver: requests.Adapters(emission));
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
        return run.Snapshot?.Checkpoint.Continuation.Terminal.Kind is
            ExecutionTerminalOutcomeKind.Completed or ExecutionTerminalOutcomeKind.Failed;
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
        var binding = Binding(subscription, "durable-process/v1:" + JsonSerializer.Serialize(reaction.Plan.DefinitionReference));
        services.AddKeyedSingleton<PostgresProcessMonitor<TInput, TResult>>(subscription.Name, (provider, _) =>
        {
            var store = source(provider);
            Validate(store, subscription);
            return new(store, binding);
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
                        if (!await monitor.DriveAsync(reaction.Plan, reaction.Requests,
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
                    await monitor.Source.RunPolicyAsync(binding, reaction.Snapshot, Restore, ct, parallelism, bound).ConfigureAwait(false);
                }, "durable Process");
        });
    }
}
