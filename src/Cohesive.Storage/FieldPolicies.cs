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
}
