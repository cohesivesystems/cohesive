using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Processes.Compilation;

namespace Cohesive.Processes.Execution;

public static partial class ProcessReferenceInterpreter
{
    /// <summary>
    /// Executes one finite canonical activation while materializing naturally asynchronous host evidence.
    /// </summary>
    /// <param name="context">Physical operation context carrying cancellation and infrastructure attribution.</param>
    /// <param name="plan">Exact compiled canonical Process plan.</param>
    /// <param name="state">Immutable continuation state at activation entry.</param>
    /// <param name="activation">Finite activation request interpreted by the canonical reducer.</param>
    /// <param name="host">Asynchronous physical host for exact operations reached by the reducer.</param>
    /// <returns>The same canonical activation decision produced by synchronous reference interpretation.</returns>
    /// <remarks>
    /// An invocation owns one reducer. Each host occurrence suspends the current token until the result
    /// can be applied in canonical order. Cancellation discards the private reducer without publishing a
    /// partial decision. Retrying from the retained input requires host-specific reconciliation of effects.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Any argument is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="context"/> is cancelled or the asynchronous host cancels physical execution.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A host returns null or invalid evidence.
    /// </exception>
    public static ValueTask<ProcessActivationDecision> ActivateAsync(
        OperationContext context,
        CompiledProcessPlan plan,
        ProcessContinuationState state,
        ProcessActivation activation,
        IAsyncProcessReferenceHost host)
    {
        RequireOrdinaryActivation(plan);
        return ReduceAsync(context, plan, state, activation, host);
    }

    // The ephemeral executor admits atomic plans only after the binding supplies the participant host.
    internal static async ValueTask<ProcessActivationDecision> ReduceAsync(OperationContext context,
        CompiledProcessPlan plan, ProcessContinuationState state, ProcessActivation activation, IAsyncProcessReferenceHost host,
        bool deferTrace = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(activation);
        ArgumentNullException.ThrowIfNull(host);

        context.ThrowIfCancellationRequested();
        if (plan.RequiresDurableReadProgress)
            throw new ArgumentException("processes.read.progress.unsupported: Host cannot retain read progress across restarts.", nameof(host));
        return await new AsynchronousEngine(plan, state, activation, context, host, deferTrace).RunAsync().ConfigureAwait(false);
    }

    static ProcessOperationResult RequireOperationResult(ProcessOperationResult? result, string operation)
    {
        if (result is null)
            throw new InvalidOperationException($"The asynchronous Process host returned null {operation} evidence.");
        if (!result.IsValidOutcome())
            throw new InvalidOperationException($"The asynchronous Process host returned invalid {operation} evidence.");
        return result;
    }

    sealed class AsynchronousEngine(CompiledProcessPlan plan, ProcessContinuationState state,
        ProcessActivation activation, OperationContext context, IAsyncProcessReferenceHost host, bool deferTrace)
        : Engine(plan, state, activation, deferTrace)
    {
        // Only the engine consumes these private suspensions, exactly once.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        protected override async ValueTask Invoke(ProcessTransitionInvocation request, Operation operation)
        {
            var result = await host.InvokeTransitionAsync(context, request).ConfigureAwait(false);
            var evidence = RequireOperationResult(result, "Transition");
            context.ThrowIfCancellationRequested();
            ResumeOperation(operation, evidence);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        protected override async ValueTask EvaluateRead(ProcessRelationEvaluation request, Operation operation)
        {
            var result = request.Policy is null
                ? await host.EvaluateRelationAsync(context, request).ConfigureAwait(false)
                : await ProcessReadExecution.EvaluateAsync(context, request, host).ConfigureAwait(false);
            var evidence = RequireOperationResult(result, "Relation/Query");
            context.ThrowIfCancellationRequested();
            ResumeOperation(operation, evidence);
        }

        protected override async ValueTask Resolve(ProcessSignalTargetResolution request, Action<ProcessSignalTargetResult> complete)
        {
            var result = await host.ResolveSignalTargetAsync(context, request).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The asynchronous Process host returned null Signal-target evidence.");
            Resume(request.Token, request.Node, result, complete);
        }

        void Resume<T>(TokenId token, ExecutionNodeId node, T result, Action<T> complete)
        {
            context.ThrowIfCancellationRequested();
            ExecuteGuarded(token, node, () => complete(result));
        }
    }
}
