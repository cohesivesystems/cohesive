using Cohesive.Execution;
using Cohesive.Prelude;

namespace Cohesive.Api.Execution.Services;

/// <summary>Host binding exposing the exact model and budget used for every invocation.</summary>
/// <typeparam name="TInput">Process input.</typeparam>
/// <typeparam name="TResult">Terminal decision.</typeparam>
public interface IPreparedAtomicProcess<TInput, TResult>
{
    /// <summary>Bound process document.</summary>
    ExecutionDefinitionDocument Document { get; }
    /// <summary>Authority and partition enforced by the bound executor.</summary>
    InteractionAuthorityScope Scope { get; }
    /// <summary>Cooperative terminal budget.</summary>
    TimeSpan Timeout { get; }
    /// <summary>Run one attempt under the request identity.</summary>
    /// <param name="context">Request context.</param>
    /// <param name="input">Process input.</param>
    /// <returns>Protected execution decision.</returns>
    ValueTask<AtomicProcessExecution<TResult>> ExecuteAsync(OperationContext context, TInput input);
}
