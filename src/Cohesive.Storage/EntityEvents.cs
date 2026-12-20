using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Execution;
using Cohesive.Prelude;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.IR;
using Cohesive.Transitions.Machines;
using Cohesive.Transitions.Model;

namespace Cohesive.Storage;

/// <summary>One committed action. Only the opening carries a snapshot. A business fact carries its exact reducer.</summary>
public sealed record EntityStreamEntry(long Position, long Version, EntityObservationSnapshot? Opening,
    ImmutableArray<TransitionExecutedPatch> Changes, ExecutionDefinitionReference? Reducer, PortableValue? Fact);

/// <summary>Portable event policy. The projection and evolution are compiled once, without retaining author callbacks.</summary>
public sealed class EntityEventPolicy
{
    sealed record Rule(CompiledTransitionPlan? Select, CompiledTransitionPlan Evolve,
        ExecutionDefinitionReference Reference, ExecutionDefinitionReference? Emission = null, bool Historical = false);
    readonly ImmutableDictionary<ExecutionDefinitionReference, Rule> rules;
    readonly ImmutableDictionary<ExecutionDefinitionReference, CompiledTransitionPlan> reducers;
    readonly EntityDefinition definition;

    internal EntityEventPolicy(EntityDefinition definition)
        : this(definition, ImmutableDictionary<ExecutionDefinitionReference, Rule>.Empty) { }

    EntityEventPolicy(EntityDefinition definition, ImmutableDictionary<ExecutionDefinitionReference, Rule> rules)
    {
        this.definition = definition;
        this.rules = rules;
        reducers = rules.Values.DistinctBy(x => x.Reference).ToImmutableDictionary(x => x.Reference, x => x.Evolve);
    }

    /// <summary>Exact evolution documents required by this stream.</summary>
    public IEnumerable<ExecutionDefinitionReference> Reducers => reducers.Keys;

    internal EventSourceDefinition Resolve(ExecutionDefinitionReference contract)
    {
        var rule = rules.Values.FirstOrDefault(r => r.Emission == contract)
            ?? throw new ArgumentException($"No recorded producer for the exact event contract '{contract.DefinitionId.Value}'.");
        return new(rule.Reference, rule.Evolve.Definition.Input);
    }

    /// <summary>Whether this exact command records this emission as its authoritative private fact.</summary>
    /// <param name="command">Exact producing transition.</param>
    /// <param name="contract">Exact domain event contract.</param>
    /// <returns>True only for derived events registered on this policy.</returns>
    /// <exception cref="ArgumentNullException">A reference is null.</exception>
    public bool RecordsEmission(ExecutionDefinitionReference command, ExecutionDefinitionReference contract)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(contract);
        return rules.TryGetValue(command, out var rule) && !rule.Historical && rule.Emission == contract;
    }

    internal EntityEventPolicy Add<T, TInput, TOutcome>(Transition<T, TInput, TOutcome> command, bool historical = false) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!command.IsValid)
            throw new ArgumentException("Cannot record an invalid transition.", nameof(command));
        var fact = command.DerivedEvent ?? throw new ArgumentException("Declare a derived event with Emit.", nameof(command));
        if (fact.EntityId != definition.Shape.Id || command.Definition.Observation != ValueContract.FromShape(definition.Shape))
            throw new ArgumentException("The derived event targets a different entity.", nameof(command));
        EntityMachineBinding.RequireSame(definition, command.Definition.MachineBinding);
        var reference = fact.Evolution.Reference;
        if (rules.ContainsKey(command.Reference))
            throw new ArgumentException("A command can record only one authoritative action.", nameof(command));
        if (rules.Values.Any(r => r.Reference.DefinitionId == reference.DefinitionId &&
            r.Reference.RevisionId == reference.RevisionId && r.Reference != reference))
            throw new ArgumentException($"Incompatible payload or evolution for '{fact.Contract.Reference.DefinitionId.Value}'. Declare a new revision.");
        var plan = Compile(TransitionStaticCompiler.Compile(fact.Evolution));
        return new(definition, rules.Add(command.Reference, new(null, plan, reference, fact.Contract.Reference, historical)));
    }

    internal EntityEventPolicy Add<T, TInput, TOutcome, TFact, TResult>(DomainEntity<T> entity,
        Transition<T, TInput, TOutcome> command, Expression<Func<T, TInput, TFact>> select,
        Transition<T, TFact, TResult> evolution) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(select);
        ArgumentNullException.ThrowIfNull(evolution);
        if (rules.ContainsKey(command.Reference))
            throw new ArgumentException("A command can record only one authoritative action.");
        if (rules.Values.Any(r => r.Emission is not null && r.Reference.DefinitionId == evolution.Reference.DefinitionId &&
            r.Reference.RevisionId == evolution.Reference.RevisionId && r.Reference != evolution.Reference))
            throw new ArgumentException("A derived event already owns this evolution revision.");
        if (command.Reference == evolution.Reference || !evolution.Definition.Preconditions.IsEmpty
            || evolution.Definition.SubjectCreation is not null || command.Definition.SubjectCreation is not null)
            throw new ArgumentException("An event requires a distinct, admission-free evolution on existing state.");
        foreach (var model in new[] { command.Definition, evolution.Definition })
        {
            if (model.Observation != ValueContract.FromShape(definition.Shape))
                throw new ArgumentException("Event binding targets a different entity.");
            EntityMachineBinding.RequireSame(definition, model.MachineBinding);
        }
        void Project<TSource>(TransitionBuilder<T, TSource, TFact> t, Expression<Func<T, TSource, TFact>> expression)
        {
            if (command.Definition.MachineBinding is not null) t.PreserveMachineState();
            t.Return(new("payload"), TransitionOutcomeDisposition.Applied, expression);
        }
        var id = new ExecutionDefinitionId(evolution.Reference.DefinitionId.Value + "/select");
        var revision = evolution.Reference.RevisionId;
        // A parameterless command uses the canonical absent input rather than a CLR Unit DTO.
        var projection = select is Expression<Func<T, Unit, TFact>> noPayload
            ? Compile(entity.Transition<TFact>(id, revision, t => Project(t, noPayload)).Compile())
            : Compile(entity.Transition<TInput, TFact>(id, revision, t => Project(t, select)).Compile());
        var plan = Compile(evolution.Compile());
        if (projection.Definition.Outcome != plan.Definition.Input)
            throw new ArgumentException("Event projection and reducer contracts differ.");
        if (plan.Analysis.Requirements.OfType<TransitionEmissionRequirement>().Any())
            throw new ArgumentException("Reconstitution cannot publish interactions.");
        return new(definition, rules.Add(command.Reference, new(projection, plan, evolution.Reference)));
    }

    static CompiledTransitionPlan Compile(TransitionCompilationResult result) =>
        result.IsSuccessful ? result.Plan! : throw new ArgumentException(string.Join("; ", result.Validation.Diagnostics));

    static TransitionDecision Run(CompiledTransitionPlan plan, EntityObservationSnapshot before, PortableValue input) =>
        TransitionReferenceInterpreter.DecideFullState(plan, new("entity-history"), input,
            PortableValue.Concrete(plan.Definition.Observation, before.Observation.Value));

    /// <summary>Prepare an opening or validate an applied decision against its exact retained representation.
    /// Only persist alongside a successful conditional commit. Command input never enters the stream.</summary>
    public EntityStreamEntry Prepare(EntityStateAction? previous, EntityWriteRequest write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var state = write.Entity;
        EntityStreamEntry entry;
        if (previous is null)
            entry = new(1, state.Version, state, [], null, null);
        else
        {
            var decision = write.Decision;
            if (decision?.Kind != TransitionDecisionKind.Applied)
                throw new InvalidOperationException("Updates to an event-owned entity require an applied transition.");
            var position = checked(previous.Position + 1);
            if (rules.TryGetValue(decision.Evidence.Definition, out var rule))
            {
                if (rule.Historical)
                    throw new InvalidOperationException("Historical producers are registered for replay only.");
                PortableValue fact;
                if (rule.Select is { } projection)
                {
                    var selected = Run(projection, previous.State, write.CommandInput
                        ?? throw new InvalidOperationException("Missing event projection input."));
                    if (!selected.IsAccepted || selected.Outcome is not { State: PortableValueState.Concrete } outcome)
                        throw new InvalidOperationException("Event projection did not produce a concrete fact.");
                    fact = outcome;
                }
                else
                {
                    // Reuse the same concrete payload that the command staged for publication.
                    var emission = decision.Emissions.Single(e => e.Contract == rule.Emission);
                    fact = PortableValue.Concrete(rule.Evolve.Definition.Input, emission.Payload.Value
                        ?? throw new InvalidOperationException("Missing derived event payload."));
                }
                entry = new(position, state.Version, null, [], rule.Reference, fact);
            }
            else entry = new(position, state.Version, null, decision.Patch, null, null);
        }
        if (Apply(previous, entry).State != state)
            throw new InvalidOperationException("Recorded action does not reproduce the proposed state.");
        return entry;
    }

    /// <summary>Reconstitute one consecutive action. Never runs admission, the original command or publication.</summary>
    public EntityStateAction Apply(EntityStateAction? previous, EntityStreamEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Position != checked((previous?.Position ?? 0) + 1) || entry.Changes.IsDefault)
            throw new InvalidOperationException("Incomplete entity event stream.");
        EntityObservationSnapshot state;
        if (previous is null)
        {
            if (entry.Opening is null || !entry.Changes.IsEmpty || entry.Fact is not null || entry.Reducer is not null)
                throw new InvalidOperationException("Expected an opening snapshot.");
            state = entry.Opening;
        }
        else
        {
            var before = previous.State;
            if (entry.Opening is not null || entry.Version != checked(before.Version + 1))
                throw new InvalidOperationException("Invalid event version or repeated opening.");
            if (entry.Reducer is { } key)
            {
                if (!entry.Changes.IsEmpty || !reducers.TryGetValue(key, out var plan)
                    || entry.Fact is not { State: PortableValueState.Concrete } fact || fact.Contract != plan.Definition.Input)
                    throw new InvalidOperationException("Unknown event evolution or incompatible payload.");
                var applied = Run(plan, before, fact);
                if (applied.Kind != TransitionDecisionKind.Applied || !applied.Emissions.IsEmpty)
                    throw new InvalidOperationException("Invalid retained business event.");
                state = TransitionStateProjector.ApplyToEntity(definition, before.EntityId.Value, applied, before).Snapshot;
            }
            else
            {
                if (entry.Fact is not null) throw new InvalidOperationException("Business event has no reducer.");
                var value = TransitionStateProjector.ApplyChanges(before.Observation.Value, entry.Changes);
                state = definition.CreateState(before.EntityId.Value, value.Fields!, entry.Version).Snapshot;
            }
        }
        if (state.Version != entry.Version) throw new InvalidOperationException("State and event versions disagree.");
        return EntityReconstitution.Apply(definition, previous, new(entry.Position, state));
    }
}
