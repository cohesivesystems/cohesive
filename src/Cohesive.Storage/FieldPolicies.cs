using System.Collections.Immutable;
using System.Linq.Expressions;

namespace Cohesive.Storage;

/// <summary>Resolve a recorded policy version against the same facts used for the decision.</summary>
/// <typeparam name="TEntity">Entity carrying the proposals and rule ID.</typeparam>
/// <typeparam name="TValue">Proposed scalar type.</typeparam>
public sealed class FieldPolicies<TEntity, TValue> where TEntity : notnull
{
    readonly FieldReconciliation<TEntity, TValue>.Column<string> version;
    readonly ImmutableArray<FieldReconciliation<TEntity, TValue>> rules;
    readonly FieldReconciliation<TEntity, TValue>.Column<string>? legacyField;
    readonly string? legacyValue;

    internal FieldPolicies(Expression<Func<TEntity, string>> selector, FieldReconciliation<TEntity, TValue> original,
        FieldReconciliation<TEntity, TValue>[] additional)
    {
        ArgumentNullException.ThrowIfNull(additional);
        version = new(selector);
        rules = [original, .. additional];
        Validate();
    }

    FieldPolicies(FieldPolicies<TEntity, TValue> prior, Expression<Func<TEntity, string>> field, string value,
        FieldReconciliation<TEntity, TValue> legacy)
    {
        if (prior.legacyField is not null) throw new ArgumentException("The legacy discriminator is already configured.");
        ArgumentNullException.ThrowIfNull(value);
        version = prior.version;
        legacyField = new(field);
        legacyValue = value;
        rules = prior.rules.Add(legacy);
        Validate();
    }

    /// <summary>Retained rules in capture order, beginning with the unmarked default.</summary>
    public ImmutableArray<FieldReconciliation<TEntity, TValue>> Rules => rules;

    void Validate()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (rule.Priority.IsEmpty || rule.Field != rules[0].Field)
                throw new ArgumentException($"Rule '{rule.Rule}' must declare sources for '{rules[0].Field}'.");
            if (!ids.Add(rule.Rule)) throw new ArgumentException($"Duplicate reconciliation rule '{rule.Rule}'.");
        }
    }

    /// <summary>Interpret an older cohort before explicit policy IDs existed. Recorded IDs always take precedence.</summary>
    /// <param name="field">Previously captured discriminator.</param>
    /// <param name="value">Exact value identifying the legacy cohort.</param>
    /// <param name="legacy">Earlier rule with a distinct ID.</param>
    /// <returns>A new immutable policy set.</returns>
    /// <exception cref="ArgumentException">A second discriminator, conflicting ID or incompatible field.</exception>
    public FieldPolicies<TEntity, TValue> LegacyWhen(Expression<Func<TEntity, string>> field, string value,
        FieldReconciliation<TEntity, TValue> legacy) => new(this, field, value, legacy);

    /// <summary>Enroll all dependencies, preserving fields already captured by the caller.</summary>
    /// <param name="audit">Existing audit declaration.</param>
    /// <returns>Extended field allowlist for all registered versions.</returns>
    /// <exception cref="ArgumentException">A required field is missing or conflicts with an alias.</exception>
    public EntityAudit<TEntity> Capture(EntityAudit<TEntity> audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        foreach (var rule in rules) audit = rule.Capture(audit);
        audit = version.Capture(audit);
        return legacyField?.Capture(audit) ?? audit;
    }

    FieldReconciliation<TEntity, TValue> Select(TEntity state, ReconciliationSnapshot? snapshot)
    {
        string id = version.Read(state, snapshot);
        if (id == "")
            return legacyField is not null && legacyField.Read(state, snapshot) == legacyValue ? rules[^1] : rules[0];
        return ById(id);
    }

    FieldReconciliation<TEntity, TValue> ById(string id)
    {
        foreach (var rule in rules)
            if (rule.Rule == id) return rule;
        throw new InvalidOperationException($"Unknown reconciliation rule for '{rules[0].Field}'.");
    }

    /// <summary>Use the rule recorded on the current entity.</summary>
    /// <param name="state">Live proposal state.</param>
    /// <param name="asOf">Time for evaluating eligibility.</param>
    /// <returns>The winning proposal, attribution and exact rule ID.</returns>
    /// <exception cref="InvalidOperationException">Unknown version or invalid evidence.</exception>
    public FieldDecision<TValue> Resolve(TEntity state, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Select(state, null).Resolve(state, asOf);
    }

    /// <summary>Use the rule recorded at the requested revision, independent of later rollouts.</summary>
    /// <param name="snapshot">Authorized historical cut.</param>
    /// <param name="asOf">Time for evaluating eligibility.</param>
    /// <returns>The decision under the recorded policy.</returns>
    /// <exception cref="InvalidOperationException">Unknown version or missing dependencies.</exception>
    public FieldDecision<TValue> Explain(ReconciliationSnapshot snapshot, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Select(default!, snapshot).Explain(snapshot, asOf);
    }

    /// <summary>Compare a registered proposal to each recorded rule at the same instant, without writes.</summary>
    /// <param name="proposedRule">Exact registered version to simulate.</param>
    /// <param name="asOf">One time for both sides of every comparison.</param>
    /// <param name="snapshots">Authorized, bounded cuts of this entity in one partition, in report order.</param>
    /// <returns>Every comparison including unchanged rows. A change of source alone counts as impact.</returns>
    /// <exception cref="ArgumentException">Missing target, null row, duplicate subject or mixed partitions.</exception>
    /// <exception cref="InvalidOperationException">Unknown rule or incomplete historical evidence.</exception>
    public FieldPolicyImpact<TValue> Preview(string proposedRule, DateTimeOffset asOf,
        IReadOnlyList<ReconciliationSnapshot> snapshots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposedRule);
        ArgumentNullException.ThrowIfNull(snapshots);
        var proposed = ById(proposedRule);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var rows = ImmutableArray.CreateBuilder<FieldPolicyComparison<TValue>>(snapshots.Count);
        string? partition = null;
        foreach (var snapshot in snapshots)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            partition ??= snapshot.PartitionKey;
            if (snapshot.PartitionKey != partition || !ids.Add(snapshot.Id))
                throw new ArgumentException("Provide one revision per subject in a single partition.", nameof(snapshots));
            rows.Add(new(snapshot.Id, snapshot.Revision, Explain(snapshot, asOf), proposed.Explain(snapshot, asOf)));
        }
        return new(proposedRule, asOf, rows.MoveToImmutable());
    }
}

/// <summary>Two decisions using the same captured inputs and evaluation time.</summary>
/// <param name="Id">Subject within the authorized population.</param>
/// <param name="Revision">Recorded revision used for both decisions.</param>
/// <param name="Before">Decision under the recorded rule.</param>
/// <param name="After">Decision under the proposed rule.</param>
public sealed record FieldPolicyComparison<T>(string Id, int Revision, FieldDecision<T> Before, FieldDecision<T> After)
{
    /// <summary>Whether the winner appeared, disappeared or changed value.</summary>
    public bool ValueChanged => (Before.Winner, After.Winner) switch
    {
        (null, null) => false,
        (null, _) or (_, null) => true,
        (var before, var after) => !EqualityComparer<T>.Default.Equals(before.Value, after.Value)
    };

    /// <summary>Whether the winning source or its actor changed, even if the values agree.</summary>
    public bool SourceChanged => Before.Winner?.Source != After.Winner?.Source || Before.Winner?.Actor != After.Winner?.Actor;
}

/// <summary>Ordered, read-only comparison of a fixed population. Rule or exclusion changes alone do not change the winner.</summary>
public sealed class FieldPolicyImpact<T>
{
    internal FieldPolicyImpact(string proposedRule, DateTimeOffset asOf, ImmutableArray<FieldPolicyComparison<T>> rows)
    {
        ProposedRule = proposedRule;
        AsOf = asOf;
        Rows = rows;
        foreach (var row in rows)
        {
            bool value = row.ValueChanged, source = row.SourceChanged;
            if (value) ValueChanges++;
            if (source) SourceChanges++;
            if (value || source) Affected++;
        }
    }

    /// <summary>Proposed rule ID, including for an empty population.</summary>
    public string ProposedRule { get; }

    /// <summary>Single evaluation time for all comparisons.</summary>
    public DateTimeOffset AsOf { get; }

    /// <summary>One comparison for every supplied subject, in caller order.</summary>
    public ImmutableArray<FieldPolicyComparison<T>> Rows { get; }

    /// <summary>Number of distinct subjects changing value or source.</summary>
    public int Affected { get; }

    /// <summary>Number of changed effective values.</summary>
    public int ValueChanges { get; }

    /// <summary>Number of changes in winning source or actor.</summary>
    public int SourceChanges { get; }
}
