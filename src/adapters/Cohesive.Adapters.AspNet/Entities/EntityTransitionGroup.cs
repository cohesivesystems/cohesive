using Cohesive.Transitions.Authoring;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Cohesive.Adapters.AspNet.Entities;

/// <summary>Shared route and response declarations for commands on one entity.</summary>
public sealed class EntityTransitionGroup<TEntity, TResponse, TError> where TEntity : notnull
{
    readonly TypedEntityApiBindings<TEntity> bindings;
    readonly string prefix;
    readonly Func<TEntity, Ok<TResponse>> applied;
    readonly Func<string, Conflict<TError>> conflict;

    internal EntityTransitionGroup(TypedEntityApiBindings<TEntity> bindings, string prefix,
        Func<TEntity, Ok<TResponse>> applied, Func<string, Conflict<TError>> conflict)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        this.bindings = bindings;
        this.prefix = prefix.TrimEnd('/');
        this.applied = applied ?? throw new ArgumentNullException(nameof(applied));
        this.conflict = conflict ?? throw new ArgumentNullException(nameof(conflict));
    }

    /// <summary>Starts a prefixed command with its own input and response projections.</summary>
    public TypedEntityTransitionBinding<TEntity, TInput, TOutcome> Transition<TInput, TOutcome>(string name,
        string path, Transition<TEntity, TInput, TOutcome> transition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return bindings.Transition(name, prefix + "/" + path.TrimStart('/'), transition);
    }

    /// <summary>Maps the shared success response and a fixed domain conflict code.</summary>
    public void Command<TOutcome>(string name, string path, Transition<TEntity, Cohesive.Prelude.Unit, TOutcome> transition,
        string conflictCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conflictCode);
        Command(name, path, transition, _ => conflictCode);
    }

    /// <summary>Maps an outcome-specific conflict code through the same declared conflict response.</summary>
    public void Command<TOutcome>(string name, string path, Transition<TEntity, Cohesive.Prelude.Unit, TOutcome> transition,
        Func<TOutcome, string> conflictCode)
    {
        ArgumentNullException.ThrowIfNull(conflictCode);
        Transition(name, path, transition).OnApplied((state, _) => applied(state)).OnRejected(outcome => conflict(conflictCode(outcome)));
    }
}
