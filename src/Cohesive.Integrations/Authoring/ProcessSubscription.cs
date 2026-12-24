using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Processes.Authoring;

namespace Cohesive.Integrations.Authoring;

/// <summary>Start an idempotent atomic admission from a committed event. The source cursor
/// may advance only when the target returns true. A false result leaves the event pending.</summary>
/// <typeparam name="TEntity">Entity owning the event.</typeparam>
/// <typeparam name="TFact">Committed event payload.</typeparam>
/// <typeparam name="TInput">Input of the target Process.</typeparam>
public sealed class ProcessSubscription<TEntity, TFact, TInput> where TEntity : notnull where TFact : notnull
{
    internal ProcessSubscription(EntityEventSubscription<TEntity, TFact> source, ProcessModel<TInput, bool> target,
        string snapshot, Func<string, Func<EmissionId, TFact, TInput>> restore)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (source.StartAfter is not null)
            throw new ArgumentException("Process activation starts at the live boundary.", nameof(source));
        Source = source;
        Target = target;
        Snapshot = snapshot;
        Restore = restore;
    }

    /// <summary>Exact event and optional fact predicate.</summary>
    public EntityEventSubscription<TEntity, TFact> Source { get; }
    /// <summary>Process whose definition is pinned to the subscriber name.</summary>
    public ProcessModel<TInput, bool> Target { get; }
    internal string Snapshot { get; }
    internal Func<string, Func<EmissionId, TFact, TInput>> Restore { get; }
}

/// <summary>Declare a reaction independently of the store and execution host.</summary>
public static class ProcessSubscriptions
{
    /// <summary>Activate a Process for each matching live event. Use the emission ID to deduplicate
    /// admissions, including recovery after a committed start whose acknowledgement was lost.</summary>
    /// <typeparam name="TEntity">Event owner.</typeparam>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <typeparam name="TInput">Process input.</typeparam>
    /// <param name="source">Live event selection.</param>
    /// <param name="target">Atomic Process returning true on admission or exact replay.</param>
    /// <param name="input">Stable input projection, independent of host state.</param>
    /// <returns>Unbound activation declaration.</returns>
    /// <exception cref="ArgumentException">Missing arguments or a historical start.</exception>
    public static ProcessSubscription<TEntity, TFact, TInput> Start<TEntity, TFact, TInput>(
        this EntityEventSubscription<TEntity, TFact> source, ProcessModel<TInput, bool> target,
        Func<EmissionId, TFact, TInput> input) where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        return new(source, target, "null", _ => input);
    }

    /// <summary>Retain non-secret routing data per activation interval. Recovery projects the input
    /// with the original data even if a replacement host has different settings.</summary>
    /// <typeparam name="TEntity">Event owner.</typeparam>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <typeparam name="TInput">Process input.</typeparam>
    /// <typeparam name="TSettings">Immutable JSON-round-trippable routing data.</typeparam>
    /// <param name="source">Live event selection.</param>
    /// <param name="target">Atomic Process returning true on admission or exact replay.</param>
    /// <param name="settings">Current version of the routing data.</param>
    /// <param name="input">Stable projection using only the supplied arguments.</param>
    /// <returns>Unbound activation declaration.</returns>
    /// <exception cref="ArgumentException">Missing arguments or a historical start.</exception>
    /// <exception cref="JsonException">Invalid settings representation.</exception>
    public static ProcessSubscription<TEntity, TFact, TInput> Start<TEntity, TFact, TInput, TSettings>(
        this EntityEventSubscription<TEntity, TFact> source, ProcessModel<TInput, bool> target,
        TSettings settings, Func<EmissionId, TFact, TSettings, TInput> input)
        where TEntity : notnull where TFact : notnull where TSettings : notnull
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(input);
        return new(source, target, JsonSerializer.Serialize(settings), json =>
        {
            var pinned = JsonSerializer.Deserialize<TSettings>(json)
                ?? throw new JsonException("Missing Process routing settings.");
            return (id, fact) => input(id, fact, pinned);
        });
    }
}
