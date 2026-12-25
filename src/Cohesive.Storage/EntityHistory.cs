using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Storage;

/// <summary>Authorized reads of visible revisions and the facts recorded by the same trusted action.</summary>
/// <remarks>Revision zero is the opening. A visible revision need not be an event stream position.</remarks>
public abstract class EntityHistory<TEntity> where TEntity : notnull
{
    readonly IEntityAuditReader audit;
    readonly EntityRuntime<TEntity> runtime;

    /// <summary>Bind the exact attributed audit convention and event runtime for one entity.</summary>
    protected EntityHistory(EntityRuntime<TEntity> runtime, IEntityAuditReader audit)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(audit);
        if (runtime.Events is null || !audit.Policy.IncludeAttribution || runtime.AuditPolicy != audit.Policy)
            throw new InvalidOperationException("History requires the registered event runtime and an attributed audit.");
        this.runtime = runtime;
        this.audit = audit;
    }

    internal EntityRuntime<TEntity> Runtime => runtime;

    /// <summary>Prepare a reusable, side-effect-free simulation from visible history.</summary>
    /// <typeparam name="TCommand">Application command carrying the operation and arguments.</typeparam>
    /// <param name="seed">Pure factory taking partition and id. Supply identity and inert placeholders only.
    /// Every audited field is overwritten from history. Never project private placeholders as historical values.</param>
    /// <param name="operation">Pure selector for the registered operation name.</param>
    /// <param name="maximumSteps">Positive upper bound per request.</param>
    /// <returns>An empty immutable vocabulary. Register supported commands before use.</returns>
    /// <exception cref="ArgumentNullException">A factory or selector is missing.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The step limit is not positive.</exception>
    public HistoricalSimulation<TEntity, TCommand> Simulation<TCommand>(Func<string, string, TEntity> seed,
        Func<TCommand, string> operation, int maximumSteps)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSteps);
        return new(this, seed, operation, maximumSteps);
    }

    /// <summary>Read one bounded audit timeline. Return null for a missing subject or revision.</summary>
    public async Task<EntityRevision<TEntity>?> AtRevisionAsync(string partition, string id, int revision,
        CancellationToken cancellationToken = default, int maximumSnapshots = 1000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (revision < 0) return null;
        var timeline = await audit.ReadAsync(partition, id, maximumSnapshots, cancellationToken).ConfigureAwait(false);
        return timeline is null || revision > timeline.Changes.Count
            ? null : new(this, audit.Policy, partition, timeline, revision);
    }

    internal Task<RecordedEvent<TFact>?> FindAsync<TFact, TResult>(string partition, string id,
        Guid? changeId, Transition<TEntity, TFact, TResult> evolution, CancellationToken ct) where TFact : notnull
    {
        var source = runtime.EventsOf(evolution);
        ct.ThrowIfCancellationRequested();
        return changeId is { } key ? LookupAsync(source, partition, id, key, ct)
            : Task.FromResult<RecordedEvent<TFact>?>(null);
    }

    /// <summary>Resolve one exact fact. Implementations must reject multiple matches for the same action.</summary>
    protected abstract Task<RecordedEvent<TFact>?> LookupAsync<TFact>(EntityEventRelation<TEntity, TFact> source,
        string partition, string id, Guid changeId, CancellationToken cancellationToken) where TFact : notnull;
}

/// <summary>An immutable cursor over visible, committed field changes through a requested revision.</summary>
public sealed class EntityRevision<TEntity> where TEntity : notnull
{
    readonly EntityHistory<TEntity> history;
    readonly EntityAuditPolicy policy;
    readonly string partition;
    readonly EntityTimeline timeline;
    readonly int revision;

    internal EntityRevision(EntityHistory<TEntity> history, EntityAuditPolicy policy, string partition,
        EntityTimeline timeline, int revision) =>
        (this.history, this.policy, this.partition, this.timeline, this.revision) = (history, policy, partition, timeline, revision);

    internal TEntity Restore(TEntity seed)
    {
        var fields = new Dictionary<string, JsonElement>(timeline.Opening);
        for (var i = 0; i < revision; i++)
            foreach (var (name, change) in timeline.Changes[i].Fields)
                fields[name] = change.After;
        var values = ObservationValue.FromObject(seed).WithFields(policy.Fields.Select(field =>
            KeyValuePair.Create(FieldPath.FromField(field.Field), ObservationValue.FromJsonElement(fields[field.Name]))));
        return values.Deserialize<TEntity>(AuditScalar.Options)
            ?? throw new InvalidOperationException("Missing historical state.");
    }

    /// <summary>Find the most recent change to a directly audited scalar, or its opening value at revision zero.</summary>
    /// <exception cref="ArgumentException">The selected field is not visible in this audit.</exception>
    public HistoricalChange<TEntity, TValue> LastChange<TValue>(Expression<Func<TEntity, TValue>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var boxed = Expression.Lambda<Func<TEntity, object?>>(Expression.Convert(selector.Body, typeof(object)), selector.Parameters);
        if (!FieldPath.Capture(boxed).TryGetDirectFieldName(out var field)
            || policy.Fields.FirstOrDefault(f => f.Field == field) is not { } visible)
            throw new ArgumentException("Select a direct audited field.", nameof(selector));

        for (var i = revision - 1; i >= 0; i--)
        {
            var change = timeline.Changes[i];
            if (change.Fields.TryGetValue(visible.Name, out var delta))
                return new(history, partition, timeline.Id, i + 1, delta.After, change.Attribution?.ChangeId);
        }
        return new(history, partition, timeline.Id, 0, timeline.Opening[visible.Name], null);
    }
}

/// <summary>Value at the last visible change and its optional link to a recorded business fact.</summary>
public sealed class HistoricalChange<TEntity, TValue> where TEntity : notnull
{
    readonly EntityHistory<TEntity> history;
    readonly string partition, id;
    readonly Guid? changeId;

    internal HistoricalChange(EntityHistory<TEntity> history, string partition, string id, int revision,
        JsonElement after, Guid? changeId)
    {
        (this.history, this.partition, this.id, Revision, this.changeId) = (history, partition, id, revision, changeId);
        After = after.Deserialize<TValue>(AuditScalar.Options)!;
    }

    /// <summary>Visible revision that set this value, or zero for the opening.</summary>
    public int Revision { get; }

    /// <summary>The selected field's value at the requested revision.</summary>
    public TValue After { get; }

    /// <summary>Find a fact of the registered evolution for this subject and action.
    /// Returns null for openings, unattributed history or no matching fact. Ambiguous matches fail.</summary>
    public Task<RecordedEvent<TFact>?> EventAsync<TFact, TResult>(Transition<TEntity, TFact, TResult> evolution,
        CancellationToken cancellationToken = default) where TFact : notnull =>
        history.FindAsync(partition, id, changeId, evolution, cancellationToken);
}

static class AuditScalar
{
    internal static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };
}
