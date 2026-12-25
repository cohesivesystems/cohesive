using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.IR;
using Cohesive.Transitions.Machines;
using Cohesive.Transitions.Model;

namespace Cohesive.Storage;

/// <summary>One non-committing decision. Rejected commands retain the previous state.</summary>
/// <typeparam name="TEntity">Simulated subject.</typeparam>
/// <param name="State">Candidate state, including placeholders for non-audited fields.</param>
/// <param name="Decision">Interpreter evidence. Emissions are never dispatched.</param>
public sealed record HistoricalStep<TEntity>(TEntity State, TransitionDecision Decision)
{
    /// <summary>Whether the transition accepted this command.</summary>
    public bool IsAccepted => Decision.IsAccepted;
}

/// <summary>Immutable, bounded command vocabulary for one historical subject.</summary>
/// <typeparam name="TEntity">Entity whose audit supplies the simulated values.</typeparam>
/// <typeparam name="TCommand">Application command, including operation and arguments.</typeparam>
public sealed class HistoricalSimulation<TEntity, TCommand> where TEntity : notnull
{
    delegate HistoricalStep<TEntity> Execute(TEntity state, TCommand command, ActivationId invocation);

    readonly EntityHistory<TEntity> history;
    readonly Func<string, string, TEntity> seed;
    readonly Func<TCommand, string> operation;
    readonly int maximumSteps;
    readonly ImmutableDictionary<string, Execute> commands;

    internal HistoricalSimulation(EntityHistory<TEntity> history, Func<string, string, TEntity> seed,
        Func<TCommand, string> operation, int maximumSteps)
        : this(history, seed, operation, maximumSteps, ImmutableDictionary<string, Execute>.Empty) { }

    HistoricalSimulation(EntityHistory<TEntity> history, Func<string, string, TEntity> seed,
        Func<TCommand, string> operation, int maximumSteps, ImmutableDictionary<string, Execute> commands) =>
        (this.history, this.seed, this.operation, this.maximumSteps, this.commands) =
            (history, seed, operation, maximumSteps, commands);

    /// <summary>Compile an existing-entity transition once. Only directly audited scalar reads and writes are supported.</summary>
    /// <param name="name">Unique case-sensitive operation.</param>
    /// <param name="transition">Canonical command for this subject.</param>
    /// <param name="input">Pure mapping from a request step to the transition input.</param>
    /// <returns>A new vocabulary including this operation.</returns>
    /// <exception cref="ArgumentException">Invalid name, duplicate operation, foreign entity or invalid transition.</exception>
    /// <exception cref="NotSupportedException">Creation or a dependency outside the retained audit.</exception>
    public HistoricalSimulation<TEntity, TCommand> Command<TInput, TOutcome>(string name,
        Transition<TEntity, TInput, TOutcome> transition, Func<TCommand, TInput> input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(input);
        if (commands.ContainsKey(name))
            throw new ArgumentException($"Duplicate simulation command '{name}'.", nameof(name));
        var entity = history.Runtime.Definition;
        if (transition.Definition.Observation != ValueContract.FromShape(entity.Shape))
            throw new ArgumentException("Transition targets another entity.", nameof(transition));
        EntityMachineBinding.RequireSame(entity, transition.Definition.MachineBinding);
        var runner = OfflineTransition.Prepare(transition);
        var analysis = runner.Plan.Analysis;
        foreach (var read in analysis.GetRequirements<TransitionObservationRequirement>())
            RequireVisible(read.Access.Path);
        foreach (var write in analysis.GetRequirements<TransitionWriteRequirement>())
            RequireVisible(write.Path);
        return new(history, seed, operation, maximumSteps, commands.Add(name, Apply));

        void RequireVisible(FieldPath? path)
        {
            if (path is not { } fieldPath || !fieldPath.TryGetDirectFieldName(out var field)
                || !history.Runtime.AuditPolicy!.Fields.Any(f => f.Field == field))
                throw new NotSupportedException($"Simulation command '{name}' requires an unaudited or unsupported field '{path}'.");
        }

        HistoricalStep<TEntity> Apply(TEntity state, TCommand command, ActivationId invocation)
        {
            var result = runner.Execute(state, input(command), invocation);
            return new(result.State, result.Decision);
        }
    }

    /// <summary>Check a step against the registered operation names.</summary>
    /// <param name="step">One application command.</param>
    /// <returns>True if the command has a registered handler. Domain guards run during simulation.</returns>
    public bool Supports(TCommand step) => step is not null && operation(step) is { } key && commands.ContainsKey(key);

    /// <summary>Fork one visible revision, then execute in order without committing or publishing.</summary>
    /// <param name="partition">Authorized partition.</param>
    /// <param name="id">Authorized subject.</param>
    /// <param name="revision">Opening at zero or a later visible change.</param>
    /// <param name="steps">Nonempty bounded sequence. Rejections do not end the sequence.</param>
    /// <param name="cancellationToken">Cancels the history read and subsequent steps.</param>
    /// <returns>Ordered decisions, or null for an absent subject or revision.</returns>
    /// <exception cref="ArgumentException">Unknown step or invalid plan length.</exception>
    /// <exception cref="InvalidOperationException">The historical record or a transition could not be interpreted.</exception>
    public async Task<IReadOnlyList<HistoricalStep<TEntity>>?> RunAsync(string partition, string id, int revision,
        IReadOnlyList<TCommand> steps, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count < 1 || steps.Count > maximumSteps)
            throw new ArgumentOutOfRangeException(nameof(steps), $"Expected 1 to {maximumSteps} steps.");
        var plan = new (TCommand Step, Execute Apply)[steps.Count];
        for (var i = 0; i < plan.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = steps[i];
            if (step is null || operation(step) is not { } key || !commands.TryGetValue(key, out var apply))
                throw new ArgumentException($"Unknown simulation command at step {i}.", nameof(steps));
            plan[i] = (step, apply);
        }
        var past = await history.AtRevisionAsync(partition, id, revision, cancellationToken).ConfigureAwait(false);
        if (past is null) return null;
        var state = past.Restore(seed(partition, id));
        var trace = new HistoricalStep<TEntity>[plan.Length];
        for (var i = 0; i < plan.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            trace[i] = plan[i].Apply(state, plan[i].Step, new($"preview/{i}"));
            state = trace[i].State;
        }
        return trace;
    }
}
