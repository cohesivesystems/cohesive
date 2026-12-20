using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Cohesive.Model;

namespace Cohesive.Storage;

/// <summary>A present proposal. Null revision means the field's source revision is unknown.</summary>
public sealed record FieldProposal<T>(string Source, T Value, int? Revision, string? Actor);

/// <summary>One decision under a stable rule. Alternatives are eligible, in descending precedence, even on ties.</summary>
public sealed record FieldDecision<T>(string Field, string Rule, ImmutableArray<string> Priority, FieldProposal<T>? Winner,
    ImmutableArray<FieldProposal<T>> Alternatives)
{
    /// <summary>Reason for the selection. Each alternative lost on source priority.</summary>
    public string Reason => Winner is null ? "absent" : Alternatives.IsEmpty ? "only-source" : "source-priority";
}

/// <summary>Immutable precedence over a field's independent proposals. The same bindings drive capture and reads.</summary>
/// <remarks>Use a new rule ID when precedence changes. Keep the old declaration to interpret old revisions.
/// Write the proposal and its field revision together, including on equal assignments. Omission leaves both intact.</remarks>
public sealed class FieldReconciliation<TEntity, TValue> where TEntity : notnull
{
    readonly ImmutableArray<Source> sources;
    readonly TValue? absent;
    readonly bool hasSentinel;

    /// <summary>Stable output field ID independent of its display label.</summary>
    public string Field { get; }

    /// <summary>Application-defined rule version used to explain decisions.</summary>
    public string Rule { get; }

    /// <summary>Source IDs from highest to lowest priority, including currently absent sources.</summary>
    public ImmutableArray<string> Priority { get; } = [];

    /// <summary>Start a rule for direct JSON scalar fields. Null denotes absence. Zero and false remain valid proposals.</summary>
    /// <exception cref="ArgumentException">An ID is blank.</exception>
    public FieldReconciliation(string field, string rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        (Field, Rule, sources) = (field, rule, []);
    }

    /// <summary>Also treat an explicitly selected domain sentinel as absent.</summary>
    public FieldReconciliation(string field, string rule, TValue absent) : this(field, rule)
    {
        this.absent = absent;
        hasSentinel = true;
    }

    FieldReconciliation(FieldReconciliation<TEntity, TValue> prior, Source source)
    {
        if (prior.sources.Any(item => item.Id == source.Id))
            throw new ArgumentException($"Duplicate source '{source.Id}'.", nameof(source));
        Priority = prior.Priority.Add(source.Id);
        hasSentinel = prior.hasSentinel;
        (Field, Rule, absent, sources) = (prior.Field, prior.Rule, prior.absent, prior.sources.Add(source));
    }

    /// <summary>Append a lower-priority source. Revision zero records unknown provenance on legacy data.</summary>
    /// <exception cref="ArgumentException">A source is blank or repeated, or a selector is indirect.</exception>
    public FieldReconciliation<TEntity, TValue> Prefer(string source, Expression<Func<TEntity, TValue>> value,
        Expression<Func<TEntity, int>>? revision = null) =>
        new(this, new Source(source, new(value), revision is null ? null : new(revision), null));

    /// <summary>Append an override. A blank actor means there is no active override.</summary>
    /// <exception cref="ArgumentException">A source is blank or repeated, or a selector is indirect.</exception>
    public FieldReconciliation<TEntity, TValue> PreferOverride(string source, Expression<Func<TEntity, TValue>> value,
        Expression<Func<TEntity, string>> actor) => new(this, new Source(source, new(value), null, new(actor)));

    /// <summary>Include exactly the declared dependencies in an audit, preserving existing aliases and labels.</summary>
    /// <exception cref="ArgumentException">A selector does not belong to the entity or an alias collides.</exception>
    public EntityAudit<TEntity> Capture(EntityAudit<TEntity> audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        foreach (var source in Sources())
        {
            audit = source.Value.Capture(audit);
            if (source.Revision is { } revision) audit = revision.Capture(audit);
            if (source.Actor is { } actor) audit = actor.Capture(audit);
        }
        return audit;
    }

    /// <summary>Resolve the current state in declaration order. Never compare revisions across sources.</summary>
    /// <exception cref="InvalidOperationException">No sources were declared or a revision is negative.</exception>
    public FieldDecision<TValue> Resolve(TEntity state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Decide(state, null);
    }

    /// <summary>Evaluate the same rule on a single authorized historical cut.</summary>
    /// <exception cref="InvalidOperationException">A dependency is absent from history or the declaration is invalid.</exception>
    public FieldDecision<TValue> Explain(ReconciliationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Decide(default!, snapshot);
    }

    ImmutableArray<Source> Sources() => sources.IsEmpty
        ? throw new InvalidOperationException($"No sources declared for '{Field}'.") : sources;

    FieldDecision<TValue> Decide(TEntity state, ReconciliationSnapshot? snapshot)
    {
        FieldProposal<TValue>? winner = null;
        var alternatives = ImmutableArray.CreateBuilder<FieldProposal<TValue>>();
        foreach (var source in Sources())
        {
            var value = source.Value.Read(state, snapshot);
            var revision = source.Revision?.Read(state, snapshot);
            var actor = source.Actor?.Read(state, snapshot);
            if (revision < 0) throw new InvalidOperationException("A proposal revision cannot be negative.");
            if (source.Actor is not null && string.IsNullOrWhiteSpace(actor)) continue;
            if (value is null || (hasSentinel && EqualityComparer<TValue>.Default.Equals(value, absent))) continue;
            var proposal = new FieldProposal<TValue>(source.Id, value, revision == 0 ? null : revision, actor);
            if (winner is null) winner = proposal;
            else alternatives.Add(proposal);
        }
        return new(Field, Rule, Priority, winner, alternatives.ToImmutable());
    }

    sealed record Source(string Id, Column<TValue> Value, Column<int>? Revision, Column<string>? Actor)
    {
        public string Id { get; } = !string.IsNullOrWhiteSpace(Id) ? Id
            : throw new ArgumentException("A source ID is required.", nameof(Id));
    }

    sealed class Column<T>
    {
        readonly Expression<Func<TEntity, object?>> boxed;
        readonly string field;
        readonly Func<TEntity, T> get;

        public Column(Expression<Func<TEntity, T>> selector)
        {
            ArgumentNullException.ThrowIfNull(selector);
            if (selector.Body is not MemberExpression { Expression: ParameterExpression } member || member.Type != typeof(T))
                throw new ArgumentException("Select a direct entity field without conversion.", nameof(selector));
            boxed = Expression.Lambda<Func<TEntity, object?>>(Expression.Convert(selector.Body, typeof(object)), selector.Parameters);
            if (!FieldPath.Capture(boxed).TryGetDirectFieldName(out field!))
                throw new ArgumentException("Select a direct entity field.", nameof(selector));
            get = selector.Compile(preferInterpretation: true);
        }

        public EntityAudit<TEntity> Capture(EntityAudit<TEntity> audit) =>
            audit.Policy.Fields.Any(item => item.Field == field) ? audit : audit.Field(boxed);

        public T Read(TEntity state, ReconciliationSnapshot? snapshot) =>
            snapshot is null ? get(state) : snapshot.Read<T>(field);
    }
}

/// <summary>One committed cut shared by all decisions. Raw audit fields are never exposed by the result.</summary>
public sealed class ReconciliationSnapshot
{
    readonly Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);

    /// <summary>Subject-local visible revision. Zero is enrollment or creation.</summary>
    public int Revision { get; }

    ReconciliationSnapshot(EntityAuditPolicy policy, EntityTimeline timeline, int revision)
    {
        Revision = revision;
        var values = new Dictionary<string, JsonElement>(timeline.Opening);
        for (var i = 0; i < revision; i++)
            foreach (var (name, change) in timeline.Changes[i].Fields)
                values[name] = change.After;
        foreach (var field in policy.Fields)
            if (values.TryGetValue(field.Name, out var value)) fields.Add(field.Field, value);
    }

    internal T Read<T>(string field) => fields.TryGetValue(field, out var value)
        ? value.Deserialize<T>()! : throw new InvalidOperationException($"Missing reconciliation field '{field}'.");

    /// <summary>Read one bounded timeline after authorizing its partition and subject. Null revision selects latest.</summary>
    /// <returns>Null for an absent subject or a revision outside the retained timeline.</returns>
    /// <exception cref="InvalidOperationException">Reader bound exceeded or incompatible audit layout.</exception>
    public static async Task<ReconciliationSnapshot?> ReadAsync(IEntityAuditReader reader, string partitionKey, string id,
        int? revision = null, int maximumSnapshots = 1000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var timeline = await reader.ReadAsync(partitionKey, id, maximumSnapshots, cancellationToken).ConfigureAwait(false);
        if (timeline is null || revision < 0 || revision > timeline.Changes.Count) return null;
        return new(reader.Policy, timeline, revision ?? timeline.Changes.Count);
    }
}
