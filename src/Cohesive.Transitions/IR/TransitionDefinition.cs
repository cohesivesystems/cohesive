using Cohesive.Transitions.Machines;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Cohesive.Execution;

namespace Cohesive.Transitions.IR;

/// <summary>Canonical semantics for initializing an aggregate that is authoritatively absent.</summary>
public sealed record TransitionSubjectCreation
{
    /// <summary>Creates explicit absent-subject initialization semantics.</summary>
    /// <param name="id">Stable identity for initialization diagnostics, source maps, and traces.</param>
    /// <param name="initialObservation">
    /// Pure input-derived expression producing the complete initial aggregate observation.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is default.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="initialObservation"/> is <see langword="null"/>.</exception>
    [JsonConstructor]
    public TransitionSubjectCreation(
        ExecutionNodeId id,
        Expr initialObservation)
    {
        if (string.IsNullOrWhiteSpace(id.Value))
            throw new ArgumentException("Transition subject creation requires a stable node identity.", nameof(id));

        Id = id;
        InitialObservation = initialObservation ?? throw new ArgumentNullException(nameof(initialObservation));
    }

    /// <summary>Stable identity for initialization diagnostics, source maps, and traces.</summary>
    public ExecutionNodeId Id { get; }

    /// <summary>Pure input-derived expression producing the complete initial aggregate observation.</summary>
    public Expr InitialObservation { get; }
}

/// <summary>How a transition accounts for its entity's authoritative machine.</summary>
public enum EntityMachineEffect
{
    /// <summary>Successful paths must execute exactly one named movement.</summary>
    Movement,
    /// <summary>Successful paths preserve classification and execute no named movement.</summary>
    Preserve
}

/// <summary>
/// Canonical, portable semantic definition of one deterministic aggregate transition.
/// </summary>
/// <remarks>
/// Definition identity, revision, fingerprint, provenance, and descriptive metadata belong to the surrounding
/// <see cref="ExecutionDefinitionDocument"/>. This payload contains only fingerprint-bearing Transition semantics.
/// It is a finite tree and contains no runtime callbacks, services, storage handles, or adapter state.
/// </remarks>
public sealed record TransitionDefinition : IImmutableExecutionDefinition
{
    /// <summary>Creates a canonical Transition IR definition.</summary>
    /// <param name="input">Typed invocation input contract.</param>
    /// <param name="observation">Typed finite aggregate observation contract.</param>
    /// <param name="outcome">Typed value contract shared by admission and body outcomes.</param>
    /// <param name="preconditions">Ordered admission rules evaluated before the body.</param>
    /// <param name="body">Finite structured transition body.</param>
    /// <param name="invariants">Ordered post-update invariants checked by an interpreter.</param>
    /// <param name="subjectCreation">
    /// Optional explicit absent-subject initialization. Omission requires an existing aggregate observation.
    /// </param>
    /// <param name="machineBinding">Entity-owned lifecycle classification, retained from the entity shape.</param>
    /// <param name="machineEffect">Movement coverage or explicit state preservation.</param>
    /// <param name="changes">Pure net-change event projections in declaration order.</param>
    [JsonConstructor]
    public TransitionDefinition(
        ValueContract input,
        ValueContract observation,
        ValueContract outcome,
        ImmutableArray<TransitionAdmissionRule> preconditions,
        SequenceTransitionNode body,
        ImmutableArray<TransitionInvariant> invariants = default,
        TransitionSubjectCreation? subjectCreation = null,
        EntityMachineBinding? machineBinding = null,
        EntityMachineEffect machineEffect = EntityMachineEffect.Movement,
        ImmutableArray<TransitionChangeProjection> changes = default)
    {
        Input = input;
        Observation = observation;
        Outcome = outcome;
        Preconditions = preconditions.IsDefault ? [] : preconditions;
        Body = body;
        Invariants = invariants.IsDefault ? [] : invariants;
        SubjectCreation = subjectCreation;
        MachineBinding = machineBinding;
        MachineEffect = machineEffect;
        Changes = changes.IsDefaultOrEmpty ? default : changes;
    }

    /// <summary>Typed invocation input contract.</summary>
    public ValueContract Input { get; }

    /// <summary>Typed finite aggregate observation contract.</summary>
    public ValueContract Observation { get; }

    /// <summary>Typed value contract shared by every admission and body outcome.</summary>
    public ValueContract Outcome { get; }

    /// <summary>Ordered admission rules evaluated before the body.</summary>
    public ImmutableArray<TransitionAdmissionRule> Preconditions { get; }

    /// <summary>Finite structured transition body.</summary>
    public SequenceTransitionNode Body { get; }

    /// <summary>Ordered post-update invariants checked by an interpreter.</summary>
    public ImmutableArray<TransitionInvariant> Invariants { get; }

    /// <summary>
    /// Explicit absent-subject initialization semantics, or <see langword="null"/> when the subject must exist.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TransitionSubjectCreation? SubjectCreation { get; }

    /// <summary>Exact entity-owned lifecycle; absent only for an unbound entity.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EntityMachineBinding? MachineBinding { get; }

    /// <summary>Successful-path interpretation in the bound machine.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public EntityMachineEffect MachineEffect { get; }

    /// <summary>Net-change projections for transactional publication, separate from inline body effects.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<TransitionChangeProjection> Changes { get; }

    internal TransitionDefinition AppendChange(TransitionChangeProjection projection) =>
        new(Input, Observation, Outcome, Preconditions, Body, Invariants, SubjectCreation, MachineBinding,
            MachineEffect, Changes.IsDefault ? [projection] : Changes.Add(projection));

    /// <summary>Compares definitions by complete persisted semantic value.</summary>
    /// <param name="other">Definition to compare with this value.</param>
    /// <returns><see langword="true"/> when every persisted semantic member is equal.</returns>
    public bool Equals(TransitionDefinition? other) =>
        ReferenceEquals(this, other)
        || other is not null
        && Input == other.Input
        && Observation == other.Observation
        && Outcome == other.Outcome
        && Preconditions.SequenceEqual(other.Preconditions)
        && Body == other.Body
        && Invariants.SequenceEqual(other.Invariants)
        && SubjectCreation == other.SubjectCreation
        && Equals(MachineBinding, other.MachineBinding)
        && MachineEffect == other.MachineEffect
        && (Changes == other.Changes || !Changes.IsDefault && !other.Changes.IsDefault && Changes.SequenceEqual(other.Changes));

    /// <summary>Returns a structural hash code for persisted semantic value.</summary>
    /// <returns>A hash code derived from all typed contracts, rules, body nodes, and invariants.</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Input);
        hash.Add(Observation);
        hash.Add(Outcome);
        foreach (var precondition in Preconditions)
        {
            hash.Add(precondition);
        }

        hash.Add(Body);
        foreach (var invariant in Invariants)
        {
            hash.Add(invariant);
        }

        hash.Add(SubjectCreation);
        hash.Add(MachineBinding);
        hash.Add(MachineEffect);
        if (!Changes.IsDefault)
            foreach (var change in Changes) hash.Add(change);

        return hash.ToHashCode();
    }
}

/// <summary>
/// One ordered admission predicate and the typed rejection value returned when it does not hold.
/// </summary>
public sealed record TransitionAdmissionRule
{
    /// <summary>Creates an admission rule.</summary>
    /// <param name="id">Stable node identity used by diagnostics, source maps, and traces.</param>
    /// <param name="predicate">Pure predicate that must evaluate to true for admission.</param>
    /// <param name="rejection">Typed outcome expression returned on rejection.</param>
    [JsonConstructor]
    public TransitionAdmissionRule(ExecutionNodeId id, Expr predicate, Expr rejection)
    {
        Id = id;
        Predicate = predicate;
        Rejection = rejection;
    }

    /// <summary>Stable node identity used by diagnostics, source maps, and traces.</summary>
    public ExecutionNodeId Id { get; }

    /// <summary>Pure predicate that must evaluate to true for admission.</summary>
    public Expr Predicate { get; }

    /// <summary>Typed outcome expression returned on rejection.</summary>
    public Expr Rejection { get; }
}

/// <summary>One post-update invariant over the candidate aggregate state.</summary>
public sealed record TransitionInvariant
{
    /// <summary>Creates a transition invariant.</summary>
    /// <param name="id">Stable node identity used by diagnostics, source maps, and traces.</param>
    /// <param name="predicate">Pure predicate that must hold after candidate updates are applied.</param>
    [JsonConstructor]
    public TransitionInvariant(ExecutionNodeId id, Expr predicate)
    {
        Id = id;
        Predicate = predicate;
    }

    /// <summary>Stable node identity used by diagnostics, source maps, and traces.</summary>
    public ExecutionNodeId Id { get; }

    /// <summary>Pure predicate that must hold after candidate updates are applied.</summary>
    public Expr Predicate { get; }
}

/// <summary>One pure after-decision projection. Transport and consumer policies are bound separately.</summary>
public sealed record TransitionChangeProjection
{
    /// <summary>Declare a net change in the existing subject.</summary>
    /// <param name="field">Watched field path.</param>
    /// <param name="contract">Exact event reference.</param>
    /// <param name="payload">Portable payload expression.</param>
    /// <exception cref="ArgumentNullException">Missing contract or payload.</exception>
    [JsonConstructor]
    public TransitionChangeProjection(FieldPath field, DomainEventContractReference contract, Expr payload)
    {
        Field = field;
        Contract = contract ?? throw new ArgumentNullException(nameof(contract));
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
    }

    /// <summary>Field compared between original and final observations.</summary>
    public FieldPath Field { get; }
    /// <summary>Exact versioned domain fact.</summary>
    public DomainEventContractReference Contract { get; }
    /// <summary>Expression over the before and after bindings.</summary>
    public Expr Payload { get; }
}
