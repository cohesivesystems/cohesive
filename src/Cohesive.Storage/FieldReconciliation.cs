using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Model;

namespace Cohesive.Storage;

/// <summary>A present proposal. Null revision means the field's source revision is unknown.</summary>
public sealed record FieldProposal<T>(string Source, T Value, int? Revision, string? Actor);

/// <summary>Why a present proposal could not compete. Its private inputs are omitted.</summary>
/// <param name="Source">Stable source ID.</param>
/// <param name="Reason">Failed eligibility requirement.</param>
public sealed record FieldExclusion(string Source, string Reason);

/// <summary>One decision under a stable rule. Alternatives are eligible, in descending precedence, even on ties.</summary>
public sealed record FieldDecision<T>(string Field, string Rule, ImmutableArray<string> Priority, FieldProposal<T>? Winner,
    ImmutableArray<FieldProposal<T>> Alternatives)
{
    /// <summary>Ineligible proposals in priority order. Omitted when all present proposals qualified.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<FieldExclusion> Excluded { get; init; }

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

    FieldReconciliation(FieldReconciliation<TEntity, TValue> prior, string source, Requirement requirement)
    {
        int index = prior.Priority.IndexOf(source);
        if (index < 0) throw new ArgumentException($"Unknown source '{source}'.", nameof(source));
        var entry = prior.sources[index];
        if (entry.Requirements.Any(r => r is Freshness) && requirement is Freshness)
            throw new ArgumentException($"Duplicate freshness rule for '{source}'.", nameof(source));
        (Field, Rule, absent, hasSentinel, Priority) = (prior.Field, prior.Rule, prior.absent, prior.hasSentinel, prior.Priority);
        sources = prior.sources.SetItem(index, entry with { Requirements = entry.Requirements.Add(requirement) });
    }

    /// <summary>Require a direct scalar to equal a fixed value. The first failing requirement explains exclusion.</summary>
    /// <typeparam name="T">Comparable scalar type.</typeparam>
    /// <param name="source">Previously declared source.</param>
    /// <param name="field">Direct eligibility field.</param>
    /// <param name="expected">Required value.</param>
    /// <param name="reason">Stable exclusion code.</param>
    /// <returns>A new policy including the condition.</returns>
    /// <exception cref="ArgumentException">Unknown source, invalid selector or empty reason.</exception>
    public FieldReconciliation<TEntity, TValue> When<T>(string source, Expression<Func<TEntity, T>> field,
        T expected, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(this, source, new Match<T>(new(field), expected, reason));
    }

    /// <summary>Require a proposal issued within a half-open source-time window, with zero reserved for unknown.</summary>
    /// <param name="source">Previously declared source.</param>
    /// <param name="issuedAtUnixSeconds">Original positive Unix seconds. Never use a retry's arrival time.</param>
    /// <param name="duration">Positive whole seconds.</param>
    /// <returns>A new policy that requires an explicit evaluation instant.</returns>
    /// <exception cref="ArgumentException">Unknown source, duplicate rule, invalid selector or duration.</exception>
    public FieldReconciliation<TEntity, TValue> FreshFor(string source, Expression<Func<TEntity, long>> issuedAtUnixSeconds,
        TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || duration.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentOutOfRangeException(nameof(duration));
        return new(this, source, new Freshness(new(issuedAtUnixSeconds), duration.Ticks / TimeSpan.TicksPerSecond));
    }

    FieldReconciliation(FieldReconciliation<TEntity, TValue> prior, string rule, ImmutableArray<Source> ordered)
        : this(prior.Field, rule)
    {
        (absent, hasSentinel, sources) = (prior.absent, prior.hasSentinel, ordered);
        Priority = [.. ordered.Select(source => source.Id)];
    }

    /// <summary>Create a distinct version with the same sources, guards and provenance in a new order.</summary>
    /// <param name="rule">New stable rule ID.</param>
    /// <param name="priority">Every source ID exactly once, highest priority first.</param>
    /// <returns>An immutable rule. The original remains available to explain earlier decisions.</returns>
    /// <exception cref="ArgumentException">Reused ID or invalid source permutation.</exception>
    /// <exception cref="InvalidOperationException">No sources were declared.</exception>
    public FieldReconciliation<TEntity, TValue> Reprioritize(string rule, params string[] priority)
    {
        ArgumentNullException.ThrowIfNull(priority);
        if (rule == Rule) throw new ArgumentException("A new priority requires a new rule ID.", nameof(rule));
        var remaining = Sources().ToDictionary(s => s.Id, StringComparer.Ordinal);
        var ordered = ImmutableArray.CreateBuilder<Source>(sources.Length);
        foreach (var id in priority)
        {
            if (id is null || !remaining.Remove(id, out var source))
                throw new ArgumentException($"Unknown or repeated source '{id}'.", nameof(priority));
            ordered.Add(source);
        }
        if (remaining.Count != 0)
            throw new ArgumentException($"Missing sources: {string.Join(", ", remaining.Keys)}.", nameof(priority));
        return new(this, rule, ordered.MoveToImmutable());
    }

    /// <summary>Bind versions to a persisted field. This rule handles an empty pre-versioning marker.</summary>
    /// <param name="selector">Direct string field containing the exact rule ID or an empty string.</param>
    /// <param name="versions">Additional rules for the same field, with distinct IDs.</param>
    /// <returns>A policy set shared by live reads, audit capture and historical decisions.</returns>
    /// <exception cref="ArgumentException">Invalid selector, duplicate ID, empty rule or different output field.</exception>
    public FieldPolicies<TEntity, TValue> VersionedBy(Expression<Func<TEntity, string>> selector,
        params FieldReconciliation<TEntity, TValue>[] versions) => new(selector, this, versions);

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
            foreach (var check in source.Requirements) audit = check.Capture(audit);
        }
        return audit;
    }

    /// <summary>Resolve the current state in declaration order. Never compare revisions across sources.</summary>
    /// <exception cref="InvalidOperationException">No sources were declared or a revision is negative.</exception>
    public FieldDecision<TValue> Resolve(TEntity state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Decide(state, null, null);
    }

    /// <summary>Evaluate the same rule on a single authorized historical cut.</summary>
    /// <exception cref="InvalidOperationException">A dependency is absent from history or the declaration is invalid.</exception>
    public FieldDecision<TValue> Explain(ReconciliationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Decide(default!, snapshot, null);
    }

    /// <summary>Evaluate a live entity with the caller's clock sampled once.</summary>
    /// <param name="state">Current state.</param>
    /// <param name="asOf">Evaluation time.</param>
    /// <returns>Eligible values and exclusion reasons.</returns>
    /// <exception cref="InvalidOperationException">Invalid declaration or revision.</exception>
    public FieldDecision<TValue> Resolve(TEntity state, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Decide(state, null, asOf.ToUnixTimeSeconds());
    }

    /// <summary>Evaluate recorded proposals at a fixed instant, independently of the current clock.</summary>
    /// <param name="snapshot">Authorized revision.</param>
    /// <param name="asOf">Evaluation time.</param>
    /// <returns>Eligible values and exclusion reasons.</returns>
    /// <exception cref="InvalidOperationException">Missing dependency, invalid declaration or revision.</exception>
    public FieldDecision<TValue> Explain(ReconciliationSnapshot snapshot, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Decide(default!, snapshot, asOf.ToUnixTimeSeconds());
    }

    ImmutableArray<Source> Sources() => sources.IsEmpty
        ? throw new InvalidOperationException($"No sources declared for '{Field}'.") : sources;

    FieldDecision<TValue> Decide(TEntity state, ReconciliationSnapshot? snapshot, long? now)
    {
        ImmutableArray<FieldExclusion>.Builder? excluded = null;
        FieldProposal<TValue>? winner = null;
        var alternatives = ImmutableArray.CreateBuilder<FieldProposal<TValue>>();
        foreach (var source in Sources())
        {
            var value = source.Value.Read(state, snapshot);
            var revision = source.Revision?.Read(state, snapshot);
            var actor = source.Actor?.Read(state, snapshot);
            string? reason = null;
            // Read every dependency even if absent or already excluded. Incomplete history must fail closed.
            foreach (var check in source.Requirements)
            {
                var failure = check.Failure(state, snapshot, now);
                reason ??= failure;
            }
            if (revision < 0) throw new InvalidOperationException("A proposal revision cannot be negative.");
            if (source.Actor is not null && string.IsNullOrWhiteSpace(actor)) continue;
            if (value is null || (hasSentinel && EqualityComparer<TValue>.Default.Equals(value, absent))) continue;
            if (reason is not null)
            {
                (excluded ??= ImmutableArray.CreateBuilder<FieldExclusion>()).Add(new(source.Id, reason));
                continue;
            }
            var proposal = new FieldProposal<TValue>(source.Id, value, revision == 0 ? null : revision, actor);
            if (winner is null) winner = proposal;
            else alternatives.Add(proposal);
        }
        return new(Field, Rule, Priority, winner, alternatives.ToImmutable()) { Excluded = excluded?.ToImmutable() ?? default };
    }

    abstract record Requirement
    {
        public abstract EntityAudit<TEntity> Capture(EntityAudit<TEntity> audit);
        public abstract string? Failure(TEntity state, ReconciliationSnapshot? snapshot, long? now);
    }

    sealed record Match<T>(Column<T> Field, T Expected, string Reason) : Requirement
    {
        public override EntityAudit<TEntity> Capture(EntityAudit<TEntity> audit) => Field.Capture(audit);
        public override string? Failure(TEntity state, ReconciliationSnapshot? snapshot, long? now) =>
            EqualityComparer<T>.Default.Equals(Field.Read(state, snapshot), Expected) ? null : Reason;
    }

    sealed record Freshness(Column<long> IssuedAt, long Seconds) : Requirement
    {
        public override EntityAudit<TEntity> Capture(EntityAudit<TEntity> audit) => IssuedAt.Capture(audit);
        public override string? Failure(TEntity state, ReconciliationSnapshot? snapshot, long? now)
        {
            if (now is null) throw new InvalidOperationException("Freshness requires an explicit asOf instant.");
            var issued = IssuedAt.Read(state, snapshot);
            if (issued < 0) throw new InvalidOperationException("Negative source timestamp.");
            if (issued == 0) return "unknown-time";
            if (issued > now.Value) return "not-yet-effective";
            return now.Value - issued >= Seconds ? "expired" : null;
        }
    }

    sealed record Source(string Id, Column<TValue> Value, Column<int>? Revision, Column<string>? Actor)
    {
        public ImmutableArray<Requirement> Requirements { get; init; } = [];
        public string Id { get; } = !string.IsNullOrWhiteSpace(Id) ? Id
            : throw new ArgumentException("A source ID is required.", nameof(Id));
    }

    internal sealed class Column<T>
    {
        readonly Expression<Func<TEntity, object?>> boxed;
        readonly string field;
        readonly Func<TEntity, T> get;

        public Column(Expression<Func<TEntity, T>> selector)
        {
            ArgumentNullException.ThrowIfNull(selector);
            (boxed, field) = ReconciliationSnapshot.Select(selector);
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

    /// <summary>Subject identifier from the authorized timeline.</summary>
    public string Id { get; }

    internal string PartitionKey { get; }

    /// <summary>Subject-local visible revision. Zero is enrollment or creation.</summary>
    public int Revision { get; }

    ReconciliationSnapshot(EntityAuditPolicy policy, EntityTimeline timeline, string partitionKey, int revision)
    {
        Id = timeline.Id;
        PartitionKey = partitionKey;
        Revision = revision;
        var values = new Dictionary<string, JsonElement>(timeline.Opening);
        for (var i = 0; i < revision; i++)
            foreach (var (name, change) in timeline.Changes[i].Fields)
                values[name] = change.After;
        foreach (var field in policy.Fields)
            if (values.TryGetValue(field.Name, out var value)) fields.Add(field.Field, value);
    }

    /// <summary>Read one explicitly audited discriminator to select a policy for a historical revision.</summary>
    /// <typeparam name="TEntity">Entity type.</typeparam>
    /// <typeparam name="T">Selected scalar.</typeparam>
    /// <param name="selector">Direct field previously captured on this subject.</param>
    /// <returns>Recorded scalar value.</returns>
    /// <exception cref="ArgumentException">Invalid selector.</exception>
    /// <exception cref="InvalidOperationException">The field was not captured.</exception>
    public T Value<TEntity, T>(Expression<Func<TEntity, T>> selector)
        => Read<T>(Select(selector).Field);

    internal static (Expression<Func<TEntity, object?>> Selector, string Field) Select<TEntity, T>(Expression<Func<TEntity, T>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Body is not MemberExpression { Expression: ParameterExpression } member || member.Type != typeof(T))
            throw new ArgumentException("Select a direct entity field.", nameof(selector));
        var boxed = Expression.Lambda<Func<TEntity, object?>>(Expression.Convert(selector.Body, typeof(object)), selector.Parameters);
        if (!FieldPath.Capture(boxed).TryGetDirectFieldName(out var field))
            throw new ArgumentException("Select a direct entity field.", nameof(selector));
        return (boxed, field);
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
        return new(reader.Policy, timeline, partitionKey, revision ?? timeline.Changes.Count);
    }
}
