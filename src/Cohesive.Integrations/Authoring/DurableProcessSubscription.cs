using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;

namespace Cohesive.Integrations.Authoring;

// Bind the typed repository once per host. Only the initial admission needs a row.
internal interface IProcessInputReader
{
    Func<string, CancellationToken, Task<T?>> Required<T>(DomainEntity<T> entity) where T : class;
}

internal delegate ValueTask<(bool Ready, TInput Input)> AdmissionProjection<TFact, TInput>(
    EmissionId emission, TFact fact, CancellationToken ct);

/// <summary>One durable request Process per selected live event, with routing pinned at publication.</summary>
public sealed class DurableProcessSubscription<TEntity, TFact, TInput, TResult>
    where TEntity : notnull where TFact : notnull
{
    internal DurableProcessSubscription(EntityEventSubscription<TEntity, TFact> source,
        ProcessModel<TInput, TResult> process, DurableProcessRequests requests, string snapshot,
        Func<IProcessInputReader, Func<string, AdmissionProjection<TFact, TInput>>> bind,
        QualifiedShapeId? requiredEntity = null)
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
        Bind = bind;
        RequiredEntity = requiredEntity;
    }

    /// <summary>When present, the publisher must reserve exclusive admission per subject until
    /// the Process completes with this exact result. A failed or cancelled instance never releases it.</summary>
    public ObservationValue? ExclusiveReleaseResult { get; private init; }

    /// <summary>Require transactional admission of the selected event before publication.
    /// The exclusivity key is the source subject within this subscription and partition.</summary>
    /// <param name="releaseOn">The one successful result permitting another occurrence.</param>
    /// <returns>A new declaration. Bind it on both the publisher and the durable reader.</returns>
    public DurableProcessSubscription<TEntity, TFact, TInput, TResult> RequireExclusiveAdmission(TResult releaseOn)
    {
        ArgumentNullException.ThrowIfNull(releaseOn);
        if (ExclusiveReleaseResult.HasValue)
            throw new InvalidOperationException("Exclusive admission is already declared.");
        return new(this) { ExclusiveReleaseResult = ObservationValue.FromObject(releaseOn) };
    }

    DurableProcessSubscription(DurableProcessSubscription<TEntity, TFact, TInput, TResult> source)
    {
        Source = source.Source;
        Plan = source.Plan;
        Requests = source.Requests;
        Snapshot = source.Snapshot;
        Bind = source.Bind;
        RequiredEntity = source.RequiredEntity;
    }

    /// <summary>The exact event and optional predicate.</summary>
    public EntityEventSubscription<TEntity, TFact> Source { get; }
    /// <summary>The validated Process to resume across worker replacement.</summary>
    public CompiledProcessPlan Plan { get; }
    /// <summary>Entity shape needed at admission, or null for a caller-supplied projector.</summary>
    public QualifiedShapeId? RequiredEntity { get; }
    internal DurableProcessRequests Requests { get; }
    internal string Snapshot { get; }
    internal Func<IProcessInputReader, Func<string, AdmissionProjection<TFact, TInput>>> Bind { get; }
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
        return new(source, target, requests, JsonSerializer.Serialize(settings), _ => json =>
        {
            var pinned = Restore<TSettings>(json);
            return async (id, fact, ct) => (true, await input(id, fact, pinned, ct).ConfigureAwait(false));
        });
    }

    /// <summary>Read a required entity from the publication partition at first admission.
    /// A missing row keeps the event pending. Recovery uses the committed input without another read.</summary>
    /// <typeparam name="TEntity">Publisher type.</typeparam>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <typeparam name="TInput">Durable Process input.</typeparam>
    /// <typeparam name="TResult">Process result.</typeparam>
    /// <typeparam name="TSettings">Non-secret JSON routing settings.</typeparam>
    /// <typeparam name="TRow">Entity required for admission.</typeparam>
    /// <param name="source">Live event selection.</param>
    /// <param name="target">Request Process.</param>
    /// <param name="requests">Recoverable request bindings.</param>
    /// <param name="settings">Routing data pinned by publication interval.</param>
    /// <param name="required">Entity registered alongside the publisher.</param>
    /// <param name="key">Entity identifier derived from the event. The event cannot select the partition.</param>
    /// <param name="input">Pure projection of event identity, fact, current row and retained settings.</param>
    /// <returns>A durable reaction with a typed point read.</returns>
    /// <exception cref="ArgumentException">A required declaration is missing or incompatible.</exception>
    /// <exception cref="JsonException">The settings cannot be serialized.</exception>
    public static DurableProcessSubscription<TEntity, TFact, TInput, TResult> StartDurable<TEntity, TFact, TInput, TResult, TSettings, TRow>(
        this EntityEventSubscription<TEntity, TFact> source, ProcessModel<TInput, TResult> target,
        DurableProcessRequests requests, TSettings settings, DomainEntity<TRow> required, Func<TFact, string> key,
        Func<EmissionId, TFact, TRow, TSettings, TInput> input)
        where TEntity : notnull where TFact : notnull where TSettings : notnull where TRow : class
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(input);
        return new(source, target, requests, JsonSerializer.Serialize(settings), reader =>
        {
            var read = reader.Required(required);
            return json =>
            {
                var pinned = Restore<TSettings>(json);
                return async (id, fact, ct) =>
                {
                    var rowId = key(fact);
                    ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
                    var row = await read(rowId, ct).ConfigureAwait(false);
                    return row is null ? (false, default!) : (true, input(id, fact, row, pinned));
                };
            };
        }, required.Definition.StateShape.QualifiedId);
    }

    static TSettings Restore<TSettings>(string json) =>
        JsonSerializer.Deserialize<TSettings>(json) ?? throw new JsonException("Missing Process settings.");
}
