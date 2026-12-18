using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Storage;

/// <summary>A visible scalar field. Omitted fields are private.</summary>
/// <param name="Field">Canonical entity field.</param>
/// <param name="Name">Public key.</param>
/// <param name="Label">Summary label.</param>
public sealed record AuditField(string Field, string Name, string Label);

/// <summary>A single visible change.</summary>
/// <param name="Before">Prior committed value.</param>
/// <param name="After">New committed value.</param>
public sealed record AuditDelta(JsonElement Before, JsonElement After);

/// <summary>Net public changes from one transaction.</summary>
/// <param name="Summary">Description rendered in declaration order.</param>
/// <param name="Fields">Only fields whose values changed.</param>
public sealed record AuditChange(string Summary, IReadOnlyDictionary<string, AuditDelta> Fields);

/// <summary>An entity timeline starting at enrollment or creation.</summary>
/// <param name="Id">Identity within the requested partition.</param>
/// <param name="Opening">First visible state.</param>
/// <param name="Changes">Subsequent changes in commit order.</param>
public sealed record EntityTimeline(string Id, IReadOnlyDictionary<string, JsonElement> Opening,
    IReadOnlyList<AuditChange> Changes);

/// <summary>Portable, ordered visibility and display rules, independent of persistence.</summary>
/// <param name="Fields">Visible fields in snapshot order.</param>
/// <param name="Arrow">Text between the old and new values.</param>
/// <param name="Separator">Text between field descriptions.</param>
public sealed record EntityAuditPolicy(ImmutableArray<AuditField> Fields, string Arrow, string Separator)
{
    /// <summary>Render an opening state and ordered committed snapshots. Skip net no-ops.</summary>
    /// <param name="id">Public entity identity.</param>
    /// <param name="snapshots">Arrays of visible JSON scalars in policy order, starting with the opening state.</param>
    /// <returns>The public timeline, or null for an absent subject.</returns>
    /// <exception cref="InvalidOperationException">A snapshot does not match the declared scalar layout.</exception>
    public EntityTimeline? Project(string id, IEnumerable<JsonElement> snapshots)
    {
        var changes = new List<AuditChange>();
        Dictionary<string, JsonElement>? opening = null;
        JsonElement prior = default;
        foreach (var row in snapshots)
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != Fields.Length
                || row.EnumerateArray().Any(x => x.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
                throw new InvalidOperationException("Expected one scalar per declared audit field.");
            if (opening is null)
                opening = Fields.Select((field, i) => (field.Name, Value: row[i])).ToDictionary(x => x.Name, x => x.Value);
            else if (!JsonElement.DeepEquals(prior, row))
                changes.Add(Compare(prior, row));
            prior = row;
        }
        return opening is null ? null : new(id, opening, changes);
    }

    AuditChange Compare(JsonElement before, JsonElement after)
    {
        var fields = new Dictionary<string, AuditDelta>(StringComparer.Ordinal);
        List<string> labels = [];
        for (var i = 0; i < Fields.Length; i++)
        {
            if (JsonElement.DeepEquals(before[i], after[i])) continue;
            var field = Fields[i];
            fields.Add(field.Name, new(before[i], after[i]));
            labels.Add($"{field.Label} {Display(before[i])}{Arrow}{Display(after[i])}");
        }
        return new(string.Join(Separator, labels), fields);
    }

    static string Display(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
}

/// <summary>Author a default-private entity audit convention.</summary>
public static class EntityAudit
{
    /// <summary>Start with no visible fields.</summary>
    /// <typeparam name="T">Entity state.</typeparam>
    /// <param name="entity">Authoritative domain entity.</param>
    /// <returns>An immutable typed convention.</returns>
    public static EntityAudit<T> For<T>(DomainEntity<T> entity) where T : notnull =>
        new(entity ?? throw new ArgumentNullException(nameof(entity)), new([], " → ", " · "));
}

/// <summary>A typed allowlist. Selectors are resolved once and never persisted as callbacks.</summary>
/// <typeparam name="T">Entity state.</typeparam>
public sealed class EntityAudit<T> where T : notnull
{
    internal EntityAudit(DomainEntity<T> entity, EntityAuditPolicy policy) => (Entity, Policy) = (entity, policy);

    /// <summary>Canonical entity owning the fields.</summary>
    public DomainEntity<T> Entity { get; }

    /// <summary>Inspectable audit convention in declaration order.</summary>
    public EntityAuditPolicy Policy { get; }

    /// <summary>Include a direct entity field in the captured state and summary.</summary>
    /// <param name="selector">Canonical field selector.</param>
    /// <param name="label">Display label, defaulting to the public key.</param>
    /// <param name="name">Public key, defaulting to the canonical field name.</param>
    /// <returns>A new convention.</returns>
    /// <exception cref="ArgumentException">Unknown, indirect, duplicate or blank field.</exception>
    public EntityAudit<T> Field(Expression<Func<T, object?>> selector, string? label = null, string? name = null)
    {
        if (!FieldPath.Capture(selector).TryGetDirectFieldName(out var field)
            || !Entity.Definition.Fields.Any(candidate => candidate.Name.Value == field))
            throw new ArgumentException("Select a direct entity field.", nameof(selector));
        name ??= field;
        label ??= name;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (Policy.Fields.Any(f => f.Field == field || StringComparer.OrdinalIgnoreCase.Equals(f.Name, name)))
            throw new ArgumentException($"Duplicate audit field or public name '{name}'.", nameof(selector));
        return new(Entity, Policy with { Fields = Policy.Fields.Add(new(field, name, label)) });
    }

    /// <summary>Customize summary punctuation independently of storage.</summary>
    /// <param name="arrow">Value delimiter.</param>
    /// <param name="separator">Field delimiter.</param>
    /// <returns>A new convention.</returns>
    public EntityAudit<T> Format(string arrow, string separator)
    {
        ArgumentNullException.ThrowIfNull(arrow);
        ArgumentNullException.ThrowIfNull(separator);
        return new(Entity, Policy with { Arrow = arrow, Separator = separator });
    }
}
