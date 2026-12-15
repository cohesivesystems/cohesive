using Cohesive.Execution;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Storage;

/// <summary>Reusable direct command binding. Authorization runs even on receipt replay.</summary>
public sealed class PreparedEntityCommand<TEntity, TInput, TOutcome> where TEntity : notnull
{
    readonly EntityTransitionClient client;
    readonly EntityCommand<TEntity, TInput, TOutcome> command;

    /// <summary>Check compilation, storage capabilities and exact event contracts before serving calls.</summary>
    public PreparedEntityCommand(EntityCommand<TEntity, TInput, TOutcome> command, IEntityRepository repository,
        InteractionAuthorityScope authority, Func<OperationContext, EntityTransitionOperationRequest, ValueTask<bool>> authorize)
    {
        this.command = command ?? throw new ArgumentNullException(nameof(command));
        client = new(repository, authority, authorize, command.Contracts);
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
        return client.ExecuteAsync(command.Transition, subjectId, input, new(activation), context);
    }
}
