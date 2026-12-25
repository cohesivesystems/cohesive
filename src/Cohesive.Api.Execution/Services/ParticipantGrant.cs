using System.Linq.Expressions;
using Cohesive.Authoring;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Api.Execution.Services;

/// <summary>Check one current user grant from a locked subject immediately before this transition.
/// Paths that do not invoke the transition, including earlier accepted replays, skip this check.</summary>
public sealed class ParticipantGrant
{
    ParticipantGrant(ExecutionDefinitionReference transition, string field, ApiAuthorizationRequirement requirement,
        bool distinctFromCaller) => (Transition, Field, Requirement, DistinctFromCaller) =
        (transition, field, requirement, distinctFromCaller);

    /// <summary>Transition that requires the extra grant.</summary>
    public ExecutionDefinitionReference Transition { get; }
    /// <summary>Logical field containing the user identifier.</summary>
    public string Field { get; }
    /// <summary>Current capability in the same scope.</summary>
    public ApiAuthorizationRequirement Requirement { get; }
    /// <summary>Require a different user from the caller.</summary>
    public bool DistinctFromCaller { get; }

    /// <summary>The selector must name a required text field on the existing subject, never command input.</summary>
    public static ParticipantGrant On<TEntity, TInput, TResult>(DomainEntity<TEntity> entity,
        Transition<TEntity, TInput, TResult> transition, Expression<Func<TEntity, string>> participant,
        ApiAuthorizationRequirement require, bool distinctFromCaller = true) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(require);
        var definition = transition.Definition;
        if (definition.SubjectCreation is not null || definition.Observation != ValueContract.FromShape(entity.Definition.Shape))
            throw new ArgumentException("Select a transition on the existing subject.", nameof(transition));
        var author = new ExpressionAuthoring();
        author.Clr.Shape<TEntity>();
        var path = FieldPath.Capture(participant, author.Clr.ResolveMemberPath);
        if (!path.TryGetDirectFieldName(out var name) || !entity.Definition.Fields.Any(f =>
            f.Name.Value == name && f.Type is ScalarTypeRef { Kind: ScalarTypeKind.String } &&
            f.Cardinality == FieldCardinality.Single && f.Nullability == FieldNullability.NonNullable))
            throw new ArgumentException("Select a required direct text field.", nameof(participant));
        return new(transition.Reference, name, require, distinctFromCaller);
    }
}
