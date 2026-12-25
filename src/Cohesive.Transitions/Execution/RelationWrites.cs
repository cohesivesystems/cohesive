using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Execution;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Transitions.Execution;

/// <summary>A named existential requirement or exclusion against a complete relation.</summary>
public sealed class RelationInvariant<T> where T : notnull
{
    internal RelationInvariant(string name, DomainEntity<T> subject, object source, string sourceId,
        RelationCorrelation correlation, bool requireMatch)
    {
        Name = name;
        Subject = subject;
        Source = source;
        SourceId = sourceId;
        Correlation = correlation;
        RequireMatch = requireMatch;
    }

    internal DomainEntity<T> Subject { get; }
    internal object Source { get; }
    /// <summary>Stable business reason returned when a check rejects an otherwise valid change.</summary>
    public string Name { get; }
    /// <summary>Related entity set to read while coordinating the write.</summary>
    public string SourceId { get; }
    /// <summary>Whether at least one matching row is required, or all matches are forbidden.</summary>
    public bool RequireMatch { get; }
    /// <summary>Canonical correlation between the proposed state and each related row.</summary>
    public RelationCorrelation Correlation { get; }
}

/// <summary>Declare relations using the domain's authoritative state shapes.</summary>
public static class RelationInvariants
{
    /// <summary>Reject a proposed state that matches another entity in the same set.</summary>
    public static RelationInvariant<T> ExcludePeers<T>(this DomainEntity<T> subject, string name,
        Expression<Func<T, T, bool>> conflict) where T : notnull =>
        Create(subject, name, subject, conflict, false);

    /// <summary>Require a matching row in a related set at admission time.</summary>
    public static RelationInvariant<T> RequireMatch<T, TRow>(this DomainEntity<T> subject, string name,
        DomainEntity<TRow> source, Expression<Func<T, TRow, bool>> predicate)
        where T : notnull where TRow : notnull =>
        Create(subject, name, source, predicate, true);

    static RelationInvariant<T> Create<T, TRow>(DomainEntity<T> subject, string name,
        DomainEntity<TRow> source, Expression<Func<T, TRow, bool>> predicate, bool requireMatch)
        where T : notnull where TRow : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var author = RelationQuery.Expression();
        var left = author.Source(subject);
        var right = author.Source(source);
        return new(name, subject, source, source.Definition.Shape.Id.Value,
            author.Correlate(left.Binding, right.Binding, predicate, name), requireMatch);
    }
}

/// <summary>Complete store checkpoint. The enclosing application persists it with receipts and projections.</summary>
public sealed record RelationWriteSnapshot(
    ImmutableDictionary<string, ImmutableDictionary<string, ObservationValue>> Tables)
{
    /// <summary>Start with no rows in any registered entity set.</summary>
    public static RelationWriteSnapshot Empty { get; } = new(ImmutableDictionary<string, ImmutableDictionary<string, ObservationValue>>.Empty);

    internal ImmutableDictionary<string, ObservationValue> Rows(string table) =>
        Tables.GetValueOrDefault(table, ImmutableDictionary<string, ObservationValue>.Empty);
}

/// <summary>Accepted is populated only after all checks and the state replacement succeed.</summary>
public sealed record RelationWriteResult<T, TOutcome>(T Before, OfflineTransitionResult<T, TOutcome>? Accepted,
    string? ViolatedInvariant) where T : notnull;

/// <summary>Declare command routing, subject-wide invariants and command-specific admission checks.</summary>
public sealed class RelationWritePlan<T, TInput, TOutcome> where T : notnull
{
    readonly DomainEntity<T> subject;
    readonly ImmutableArray<RelationInvariant<T>> invariants;
    readonly Dictionary<string, object> sources = new(StringComparer.Ordinal);
    readonly Dictionary<string, (OfflineTransition<T, TInput, TOutcome> Transition, ImmutableArray<RelationInvariant<T>> Rules)> commands = new(StringComparer.Ordinal);

    /// <summary>Every registered transition checks these invariants on its proposed state.</summary>
    public RelationWritePlan(DomainEntity<T> subject, params RelationInvariant<T>[] invariants)
    {
        this.subject = subject ?? throw new ArgumentNullException(nameof(subject));
        sources.Add(subject.Definition.Shape.Id.Value, subject);
        this.invariants = Validate([.. invariants]);
    }

    ImmutableArray<RelationInvariant<T>> Validate(ImmutableArray<RelationInvariant<T>> rules)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var additions = new Dictionary<string, object>(sources, StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule.Subject != subject || !names.Add(rule.Name))
                throw new ArgumentException("Use uniquely named rules for this subject.", nameof(rules));
            if (additions.TryGetValue(rule.SourceId, out var other) && other != rule.Source)
                throw new ArgumentException($"Conflicting entity declarations for '{rule.SourceId}'.", nameof(rules));
            additions[rule.SourceId] = rule.Source;
        }
        foreach (var rule in rules)
            sources[rule.SourceId] = rule.Source;
        return rules;
    }

    /// <summary>Attach checks that apply only when executing this command.</summary>
    public RelationWritePlan<T, TInput, TOutcome> On(string command, OfflineTransition<T, TInput, TOutcome> transition,
        params RelationInvariant<T>[] checks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(transition);
        if (commands.ContainsKey(command))
            throw new ArgumentException($"Duplicate command '{command}'.", nameof(command));
        commands.Add(command, (transition, Validate(invariants.AddRange(checks))));
        return this;
    }

    /// <summary>Freeze the routing and relations into one isolated writer over a trusted checkpoint.</summary>
    public RelationWriter<T, TInput, TOutcome> Open(T initial, RelationWriteSnapshot? snapshot = null) =>
        new(subject.Definition.Shape.Id.Value, ObservationValue.FromObject(initial),
            commands.ToImmutableDictionary(), sources.ToImmutableDictionary(), snapshot ?? RelationWriteSnapshot.Empty);
}

/// <summary>
/// Coordinates reads and replacements in one in-memory store. All writers must share this instance.
/// Independent processes require an outer transaction spanning load, decision and persistence.
/// </summary>
public sealed class RelationWriter<T, TInput, TOutcome> where T : notnull
{
    readonly object gate = new();
    internal readonly string Table;
    readonly Dictionary<(string Source, string Field), Dictionary<string, HashSet<string>>> indexes = [];
    readonly ObservationValue initial;
    readonly ImmutableDictionary<string, (OfflineTransition<T, TInput, TOutcome> Transition, ImmutableArray<RelationInvariant<T>> Rules)> commands;
    readonly ImmutableDictionary<string, object> sources;
    RelationWriteSnapshot snapshot;

    internal RelationWriter(string table, ObservationValue initial,
        ImmutableDictionary<string, (OfflineTransition<T, TInput, TOutcome>, ImmutableArray<RelationInvariant<T>>)> commands,
        ImmutableDictionary<string, object> sources, RelationWriteSnapshot snapshot)
    {
        Table = table;
        this.initial = initial;
        this.commands = commands;
        this.sources = sources;
        this.snapshot = snapshot;
        foreach (var (_, rules) in commands.Values)
            foreach (var rule in rules)
                if (rule.Correlation.Equality is { } eq)
                    indexes.TryAdd((rule.SourceId, eq.Related), new(StringComparer.Ordinal));
        foreach (var ((source, field), index) in indexes)
            foreach (var (key, row) in snapshot.Rows(source))
                Add(index, key, RelationEquality.Key(row, field));
    }

    // A write changes the candidate set for every command, including ones it does not execute.
    internal IEnumerable<(string Source, string Field)> IndexedFields => indexes.Keys;

    /// <summary>Inspect the frozen checks in execution order, including their source IDs and predicates.</summary>
    public ImmutableArray<RelationInvariant<T>> InvariantsFor(string command) => commands[command].Rules;

    void RejectNestedWrite()
    {
        if (Monitor.IsEntered(gate))
            throw new InvalidOperationException("A relation write cannot start another write on the same store.");
    }

    /// <summary>Capture an immutable point-in-time image of all registered sets.</summary>
    public RelationWriteSnapshot Snapshot { get { lock (gate) return snapshot; } }

    /// <summary>Read a detached snapshot of committed subject states.</summary>
    public IEnumerable<KeyValuePair<string, T>> Read() =>
        Snapshot.Rows(Table).Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Deserialize<T>()!));

    /// <summary>Replace one reference fact under the same gate. Subject state must use Execute.</summary>
    public void Put<TRow>(DomainEntity<TRow> source, string key, TRow row) where TRow : notnull
    {
        RejectNestedWrite();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var id = ReferenceId(source);
        ArgumentNullException.ThrowIfNull(row);
        var value = ObservationValue.FromObject(row);
        lock (gate)
            Replace(id, key, value);
    }

    internal string ReferenceId<TRow>(DomainEntity<TRow> source) where TRow : notnull
    {
        var id = source.Definition.Shape.Id.Value;
        if (id == Table || !sources.TryGetValue(id, out var registered) || registered != source)
            throw new ArgumentException("Expected a declared reference source.", nameof(source));
        return id;
    }

    static void Add(Dictionary<string, HashSet<string>> index, string id, string? value)
    {
        if (value is null) return;
        if (!index.TryGetValue(value, out var ids))
            index.Add(value, ids = new(StringComparer.Ordinal));
        ids.Add(id);
    }

    void Replace(string id, string key, ObservationValue value)
    {
        var rows = snapshot.Rows(id);
        var replacement = snapshot.Tables.SetItem(id, rows.SetItem(key, value));
        foreach (var ((source, field), index) in indexes)
        {
            if (source != id) continue;
            var old = rows.TryGetValue(key, out var prior) ? RelationEquality.Key(prior, field) : null;
            var next = RelationEquality.Key(value, field);
            if (old == next) continue;
            if (old is not null && index[old].Remove(key) && index[old].Count == 0)
                index.Remove(old);
            Add(index, key, next);
        }
        snapshot = new(replacement);
    }

    internal RelationWriteResult<T, TOutcome> Propose(string command, ObservationValue? current,
        TInput input, ActivationId invocation)
    {
        var before = (current ?? initial).Deserialize<T>()!;
        var result = commands[command].Transition.Execute(before, input, invocation);
        return new(before, result.IsAccepted ? result : null, null);
    }

    IEnumerable<string> Candidates(RelationInvariant<T> rule, ObservationValue proposed)
    {
        if (rule.Correlation.Equality is { } eq && RelationEquality.Key(proposed, eq.Proposed) is { } key)
            return indexes[(rule.SourceId, eq.Related)].GetValueOrDefault(key) ?? Enumerable.Empty<string>();
        return snapshot.Rows(rule.SourceId).Keys;
    }

    /// <summary>Load current state, propose a transition, check the derived read sets and publish atomically.</summary>
    public RelationWriteResult<T, TOutcome> Execute(string command, string key, TInput input, ActivationId invocation)
    {
        RejectNestedWrite();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (gate)
        {
            var decision = Propose(command, snapshot.Rows(Table).TryGetValue(key, out var row) ? row : null, input, invocation);
            if (decision.Accepted is null) return decision;
            var proposed = ObservationValue.FromObject(decision.Accepted.State);
            foreach (var rule in InvariantsFor(command))
            {
                var rows = snapshot.Rows(rule.SourceId);
                var found = Candidates(rule, proposed).Any(id =>
                    (rule.SourceId != Table || id != key) && rule.Correlation.Matches(proposed, rows[id]));
                if (found != rule.RequireMatch)
                    return new(decision.Before, null, rule.Name);
            }
            Replace(Table, key, proposed);
            return decision;
        }
    }
}
