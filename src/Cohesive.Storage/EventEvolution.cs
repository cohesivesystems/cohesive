using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Model.Authoring;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Storage;

/// <summary>Serialized payload members grouped by their change from a historical revision.</summary>
/// <param name="Added">New fields with an automatic null or absent value.</param>
/// <param name="Required">Added fields that need an explicit historical value.</param>
/// <param name="Removed">Fields that would be lost.</param>
/// <param name="Changed">Existing names with a different portable field contract.</param>
public sealed record EventCompatibility(ImmutableArray<string> Added, ImmutableArray<string> Required,
    ImmutableArray<string> Removed, ImmutableArray<string> Changed)
{
    /// <summary>Whether all historical records can be read without any application defaults.</summary>
    public bool IsCompatible => Required.IsEmpty && Removed.IsEmpty && Changed.IsEmpty;

    internal static EventCompatibility Compare(ObjectTypeRef prior, ObjectTypeRef current)
    {
        var old = prior.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var next = current.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var added = next.Values.Where(f => !old.ContainsKey(f.Name));
        static bool NeedsValue(ObjectFieldTypeDef f) =>
            f.Presence == FieldPresence.Required && f.Nullability == FieldNullability.NonNullable;
        return new([.. added.Where(f => !NeedsValue(f)).Select(f => f.Name)],
            [.. added.Where(NeedsValue).Select(f => f.Name)],
            [.. old.Keys.Except(next.Keys, StringComparer.Ordinal)],
            [.. old.Keys.Where(name => next.TryGetValue(name, out var field) && field != old[name])]);
    }
}

/// <summary>Explicit constants for new fields when reading one historical revision.</summary>
/// <typeparam name="TFact">Current event contract.</typeparam>
public sealed class EventDefaults<TFact> where TFact : notnull
{
    internal EventDefaults() { }
    internal Dictionary<string, ObservationValue> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>Supply a historical value for an added, direct property of the current contract.</summary>
    /// <typeparam name="TValue">Property type.</typeparam>
    /// <param name="field">A direct event property.</param>
    /// <param name="value">Constant copied to portable data at registration.</param>
    /// <returns>This configuration.</returns>
    /// <exception cref="ArgumentException">The selector is indirect or repeated.</exception>
    public EventDefaults<TFact> Default<TValue>(Expression<Func<TFact, TValue>> field, TValue value)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.Body is not MemberExpression { Expression: ParameterExpression root } member || root != field.Parameters[0])
            throw new ArgumentException("Select a direct event property.", nameof(field));
        Values.Add(DefaultClrTypeRefMapper.GetSerializedMemberName(member.Member), ObservationValue.FromObject(value));
        return this;
    }
}

/// <summary>One exact stored revision and the additions needed to read it in the selected schema.</summary>
/// <param name="Source">Original evolution and payload contract.</param>
/// <param name="Defaults">Constant additions indexed by serialized field name.</param>
public sealed record EventRevisionProjection(EventSourceDefinition Source, ImmutableDictionary<string, ObservationValue> Defaults);

public sealed partial class EntityEventRelation<TEntity, TFact>
{
    readonly EntityEventPolicy? policy;

    /// <summary>Selected exact revisions, starting with the target schema. Replay always uses the original reducer.</summary>
    public ImmutableArray<EventRevisionProjection> Revisions { get; }

    internal EntityEventRelation(DomainEntity<TEntity> entity, EventSourceDefinition definition, EntityEventPolicy? policy = null)
    {
        Entity = entity;
        Definition = definition;
        this.policy = policy;
        Revisions = [new(definition, ImmutableDictionary<string, ObservationValue>.Empty)];
    }

    EntityEventRelation(EntityEventRelation<TEntity, TFact> current, EventRevisionProjection previous)
    {
        Entity = current.Entity;
        Definition = current.Definition;
        policy = current.policy;
        Revisions = current.Revisions.Add(previous);
    }

    EventSourceDefinition Resolve<TOld>(EntityEvent<TEntity, TOld> previous) where TOld : notnull
    {
        ArgumentNullException.ThrowIfNull(previous);
        return Resolve(previous.EntityId, previous.Contract.Document.Reference);
    }

    EventSourceDefinition Resolve(DerivedEntityEvent previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var source = Resolve(previous.EntityId, previous.Contract.Reference);
        if (source.Evolution != previous.Evolution.Reference)
            throw new ArgumentException("The registered historical evolution differs from the archive.", nameof(previous));
        return source;
    }

    EventSourceDefinition Resolve(ShapeId entity, ExecutionDefinitionReference contract)
    {
        if (policy is null || entity != Entity.Definition.Shape.Id)
            throw new ArgumentException("Expected a declared revision on this entity.", nameof(contract));
        var source = policy.Resolve(contract);
        if (source.Evolution.DefinitionId != Definition.Evolution.DefinitionId ||
            source.Evolution.RevisionId == Definition.Evolution.RevisionId)
            throw new ArgumentException("Expected a different revision of the same event.", nameof(contract));
        return source;
    }

    /// <summary>Compare the current schema with a registered archive without the historical CLR payload type.</summary>
    /// <param name="previous">An exact historical event.</param>
    /// <returns>Serialized field changes.</returns>
    public EventCompatibility CompareRevision(DerivedEntityEvent previous) =>
        EventCompatibility.Compare((ObjectTypeRef)Resolve(previous).Payload.Type!, (ObjectTypeRef)Definition.Payload.Type!);

    /// <summary>Include a registered archive in typed reads of the current revision.</summary>
    /// <param name="previous">An exact historical event.</param>
    /// <param name="configure">Constants for newly required properties.</param>
    /// <returns>A new relation covering the selected revisions.</returns>
    /// <exception cref="ArgumentException">The revision is unknown, duplicated or incompatible.</exception>
    public EntityEventRelation<TEntity, TFact> IncludeRevision(DerivedEntityEvent previous,
        Action<EventDefaults<TFact>>? configure = null) => Include(Resolve(previous), configure);

    /// <summary>Compare a registered historical fact against the selected contract without changing the relation.</summary>
    /// <typeparam name="TOld">Payload of the registered historical revision.</typeparam>
    /// <param name="previous">Earlier declaration from this event family.</param>
    /// <returns>Field changes relative to that declaration.</returns>
    /// <exception cref="ArgumentException">The declaration is unknown or from another family.</exception>
    public EventCompatibility CompareRevision<TOld>(EntityEvent<TEntity, TOld> previous) where TOld : notnull =>
        EventCompatibility.Compare((ObjectTypeRef)Resolve(previous).Payload.Type!, (ObjectTypeRef)Definition.Payload.Type!);

    /// <summary>Read an additional exact revision using the current schema, preserving stored facts and replay.</summary>
    /// <typeparam name="TOld">Registered historical event payload.</typeparam>
    /// <param name="previous">A different revision of this event on the same entity.</param>
    /// <param name="configure">Explicit values for newly added fields.</param>
    /// <returns>A new bounded relation that includes both revisions.</returns>
    /// <exception cref="ArgumentException">An unknown, duplicate, incompatible or incomplete revision.</exception>
    public EntityEventRelation<TEntity, TFact> IncludeRevision<TOld>(EntityEvent<TEntity, TOld> previous,
        Action<EventDefaults<TFact>>? configure = null) where TOld : notnull =>
        Include(Resolve(previous), configure);

    EntityEventRelation<TEntity, TFact> Include(EventSourceDefinition source, Action<EventDefaults<TFact>>? configure)
    {
        if (Revisions.Any(r => r.Source.Evolution == source.Evolution))
            throw new ArgumentException("Event revision already included.", nameof(source));
        var prior = (ObjectTypeRef)source.Payload.Type!;
        var current = (ObjectTypeRef)Definition.Payload.Type!;
        var diff = EventCompatibility.Compare(prior, current);
        if (!diff.Changed.IsEmpty || !diff.Removed.IsEmpty)
            throw new ArgumentException($"Removed or changed event fields: {string.Join(", ", diff.Removed.Concat(diff.Changed))}.");
        var defaults = new EventDefaults<TFact>();
        configure?.Invoke(defaults);
        var values = defaults.Values;
        foreach (var name in values.Keys)
            if (!diff.Added.Contains(name) && !diff.Required.Contains(name))
                throw new ArgumentException($"Only added fields can have historical defaults: '{name}'.");
        foreach (var field in current.Fields)
        {
            if (values.TryGetValue(field.Name, out var value))
            {
                var contract = new ValueContract(field.Type, cardinality: field.Cardinality,
                    presence: field.Presence, nullability: field.Nullability);
                var portable = value.Kind == ObservationValueKind.Null
                    ? PortableValue.Null(contract) : PortableValue.Concrete(contract, value);
                if (!PortableExecutionValidator.Validate(portable).IsValid)
                    throw new ArgumentException($"Invalid default for '{field.Name}'.");
            }
            else if (diff.Required.Contains(field.Name))
                throw new ArgumentException($"Supply a historical default for '{field.Name}'.");
            else if (diff.Added.Contains(field.Name) && field.Presence == FieldPresence.Required)
                values.Add(field.Name, ObservationValue.Null);
        }
        return new(this, new(source, values.ToImmutableDictionary(StringComparer.Ordinal)));
    }

    /// <summary>Project one stored fact after verifying its exact revision, original contract and target payload.</summary>
    /// <param name="entry">A persisted business event from the owning stream.</param>
    /// <returns>The fact value in the selected schema.</returns>
    /// <exception cref="InvalidOperationException">The entry is outside the relation or has an invalid payload.</exception>
    public ObservationValue Project(EntityStreamEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var revision = Revisions.FirstOrDefault(r => r.Source.Evolution == entry.Reducer);
        if (revision is null || entry.Fact is not { State: PortableValueState.Concrete, Value: { } value } fact ||
            fact.Contract != revision.Source.Payload || !PortableExecutionValidator.Validate(fact).IsValid)
            throw new InvalidOperationException("Unknown or invalid event revision.");
        if (revision.Source == Definition) return value;
        var result = value;
        if (!revision.Defaults.IsEmpty)
        {
            var fields = value.Fields!.ToDictionary(StringComparer.Ordinal);
            foreach (var pair in revision.Defaults)
                if (!fields.TryAdd(pair.Key, pair.Value))
                    throw new InvalidOperationException($"Unexpected historical field '{pair.Key}'.");
            result = ObservationValue.FromObject(fields);
        }
        if (!PortableExecutionValidator.Validate(PortableValue.Concrete(Definition.Payload, result)).IsValid)
            throw new InvalidOperationException("Projected event violates the target schema.");
        return result;
    }
}
