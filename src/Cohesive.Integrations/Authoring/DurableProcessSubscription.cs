using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;

namespace Cohesive.Integrations.Authoring;

/// <summary>One durable request Process per selected live event, with routing pinned at publication.</summary>
public sealed class DurableProcessSubscription<TEntity, TFact, TInput, TResult>
    where TEntity : notnull where TFact : notnull
{
    internal DurableProcessSubscription(EntityEventSubscription<TEntity, TFact> source,
        ProcessModel<TInput, TResult> process, DurableProcessRequests requests, string snapshot,
        Func<string, Func<EmissionId, TFact, CancellationToken, ValueTask<TInput>>> restore)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(requests);
        if (source.StartAfter is not null)
            throw new ArgumentException("Durable Process activation starts at the live boundary.", nameof(source));
        Source = source;
        Plan = requests.Compile(process.Definition);
        Requests = requests;
        Snapshot = snapshot;
        Restore = restore;
    }

    /// <summary>The exact event and optional predicate.</summary>
    public EntityEventSubscription<TEntity, TFact> Source { get; }
    /// <summary>The validated Process to resume across worker replacement.</summary>
    public CompiledProcessPlan Plan { get; }
    internal DurableProcessRequests Requests { get; }
    internal string Snapshot { get; }
    internal Func<string, Func<EmissionId, TFact, CancellationToken, ValueTask<TInput>>> Restore { get; }
}

/// <summary>Declare a durable Process reaction without depending on its backing store.</summary>
public static class DurableProcessSubscriptions
{
    /// <summary>Start or resume one request Process per event. The input projector must be read-only.
    /// It may run concurrently until a start is committed. Only committed input reaches the provider.
    /// Supply non-secret JSON routing settings and keep key derivation stable through recovery.</summary>
    public static DurableProcessSubscription<TEntity, TFact, TInput, TResult> StartDurable<TEntity, TFact, TInput, TResult, TSettings>(
        this EntityEventSubscription<TEntity, TFact> source, ProcessModel<TInput, TResult> target,
        DurableProcessRequests requests, TSettings settings,
        Func<EmissionId, TFact, TSettings, CancellationToken, ValueTask<TInput>> input)
        where TEntity : notnull where TFact : notnull where TSettings : notnull
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(input);
        return new(source, target, requests, JsonSerializer.Serialize(settings), json =>
        {
            var pinned = JsonSerializer.Deserialize<TSettings>(json) ?? throw new JsonException("Missing Process settings.");
            return (id, fact, ct) => input(id, fact, pinned, ct);
        });
    }
}
