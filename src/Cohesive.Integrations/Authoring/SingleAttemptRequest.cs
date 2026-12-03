using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>A typed provider call with one physical attempt per explicit invocation.</summary>
public sealed class SingleAttemptRequest<TInput,TResult>
{
    readonly Func<TInput,CancellationToken,Task<TResult>> invoke;

    internal SingleAttemptRequest(RequestContractReference definition, Func<TInput,CancellationToken,Task<TResult>> invoke)
    {
        Definition = definition;
        this.invoke = invoke;
    }

    /// <summary>The exact Request contract and response obligations implemented by this binding.</summary>
    public RequestContractReference Definition { get; }

    /// <summary>Invokes the bound provider once and propagates its result, cancellation or failure.</summary>
    public Task<TResult> ExecuteAsync(TInput input, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return invoke(input, cancellationToken);
    }
}
