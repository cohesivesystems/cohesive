using Cohesive.Execution;
using Cohesive.Prelude;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Storage;

/// <summary>Reusable direct command binding. Authorization runs even on receipt replay.</summary>
public sealed class PreparedEntityCommand<TEntity, TInput, TOutcome> where TEntity : notnull
{
    /// <summary>Canonical state shape used to project committed receipts without rereading live state.</summary>
    public Cohesive.Transitions.Model.EntityDefinition EntityDefinition => command.Entity;
    readonly EntityTransitionClient client;
    readonly ExecutionDefinitionReference? replayFrom;
    readonly EntityCommand<TEntity, TInput, TOutcome> command;

    /// <summary>Check compilation, storage capabilities and exact event contracts before serving calls.</summary>
    /// <remarks>Optionally allow exact, separately authorized receipt reads for one compatible older
    /// revision of this command. The caller must support both result formats. Old code never executes.</remarks>
    public PreparedEntityCommand(EntityCommand<TEntity, TInput, TOutcome> command, IEntityRepository repository,
        InteractionAuthorityScope authority, Func<OperationContext, EntityTransitionOperationRequest, ValueTask<bool>> authorize,
        ExecutionDefinitionReference? replayFrom = null)
    {
        this.command = command ?? throw new ArgumentNullException(nameof(command));
        if (replayFrom is not null && replayFrom.DefinitionId != command.Transition.Reference.DefinitionId)
            throw new ArgumentException("Replay requires the same command ID.", nameof(replayFrom));
        this.replayFrom = replayFrom;
        client = new(repository, authority, authorize, command.Contracts);
        if (repository.EntityDefinition.Shape.Id != command.Entity.Shape.Id)
            throw new ArgumentException("Command and repository belong to different entities.", nameof(repository));
        client.Prepare(command.Transition);
    }

    /// <summary>Execute with a durable activation ID scoped by definition and subject. Keep the same key on retry.</summary>
    public ValueTask<EntityTransitionExecutionResult> ExecuteAsync(string subjectId, TInput input, string operationId,
        OperationContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var id = command.Transition.Reference.DefinitionId.Value;
        var activation = FormattableString.Invariant($"command/{id.Length}:{id}/{subjectId.Length}:{subjectId}/{operationId}");
        return client.ExecuteCoreAsync(command.Transition, subjectId, input, new(activation), context, null, replayFrom);
    }
}

/// <summary>Direct execution of prepared commands that carry no application input.</summary>
public static class ParameterlessEntityCommands
{
    /// <summary>Supply the same singleton input on every attempt, including receipt replay.</summary>
    /// <typeparam name="TEntity">Stored entity.</typeparam>
    /// <typeparam name="TOutcome">Decision outcome.</typeparam>
    /// <param name="command">Prepared command.</param>
    /// <param name="subjectId">Existing subject identity.</param>
    /// <param name="operationId">Stable invocation key for this subject and command.</param>
    /// <param name="context">Current authorization and cancellation context.</param>
    /// <returns>The committed or replayed receipt, or a classified failure.</returns>
    /// <exception cref="ArgumentException">A required argument is missing or a key is blank.</exception>
    public static ValueTask<EntityTransitionExecutionResult> ExecuteAsync<TEntity, TOutcome>(
        this PreparedEntityCommand<TEntity, Unit, TOutcome> command, string subjectId,
        string operationId, OperationContext context) where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.ExecuteAsync(subjectId, Unit.Value, operationId, context);
    }
}
