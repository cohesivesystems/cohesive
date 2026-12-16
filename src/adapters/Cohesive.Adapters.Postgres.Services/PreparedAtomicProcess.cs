using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Storage;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Prepares direct invocations of generated atomic models on PostgreSQL.</summary>
public static class AtomicProcessExtensions
{
    /// <summary>Bind the model's typed dependencies once. The caller owns admission and request identity.</summary>
    /// <typeparam name="TInput">Process input.</typeparam>
    /// <typeparam name="TResult">Declared result.</typeparam>
    /// <param name="storage">Registration owning all participants.</param>
    /// <param name="model">Fully constructed generated model.</param>
    /// <param name="scope">Trusted authority and partition for every invocation.</param>
    /// <param name="authorizeResource">Check each locked row or creation candidate against the current context.</param>
    /// <param name="timeout">Positive execution budget per attempt.</param>
    /// <param name="authorizeQuery">Explicit grant for each bounded projection. Required for native queries.</param>
    /// <param name="receipts">Receipt registrations require explicit state-only opt-in.</param>
    /// <returns>A reusable command with no shared invocation state.</returns>
    /// <exception cref="ArgumentException">Invalid declaration, grant, scope or timeout.</exception>
    /// <exception cref="NotSupportedException">The registration cannot provide the requested guarantees.</exception>
    /// <exception cref="PostgresAtomicProcessException">Process compilation failed.</exception>
    public static PreparedAtomicProcess<TInput, TResult> PrepareAtomic<TInput, TResult>(
        this PostgresPersistenceRegistration storage, ProcessModel<TInput, TResult> model,
        InteractionAuthorityScope scope, Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource,
        TimeSpan timeout, Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery = null,
        AtomicReceiptPolicy receipts = AtomicReceiptPolicy.Reject)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(model);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        var binding = storage.BindAtomic(model.Definition, scope, model.Dependencies, authorizeResource,
            authorizeQuery: authorizeQuery, receipts: receipts);
        return new(binding, timeout);
    }
}

/// <summary>A typed activation-local command. Each invocation uses a fresh attempt with no automatic retry.</summary>
/// <typeparam name="TInput">Process input.</typeparam>
/// <typeparam name="TResult">Declared result.</typeparam>
public sealed class PreparedAtomicProcess<TInput, TResult>
{
    readonly EphemeralProcessExecutor executor;
    readonly InteractionAuthorityScope scope;
    readonly TimeSpan timeout;

    internal PreparedAtomicProcess(IAtomicProcessBinding binding, TimeSpan timeout)
    {
        executor = EphemeralProcessExecutor.BindAtomic(binding);
        scope = binding.Scope;
        this.timeout = timeout;
    }

    /// <summary>Run one transaction under the supplied caller context. Only completed decisions commit.</summary>
    /// <param name="context">Per-request identity, cancellation and clock.</param>
    /// <param name="input">Value matching the exact input contract.</param>
    /// <returns>The decision and protected evidence, including any rolled-back rejection.</returns>
    /// <exception cref="ArgumentException">Invalid context or process input.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled or the execution deadline elapsed.</exception>
    /// <exception cref="EphemeralProcessExecutionException">Execution or commit failed. The outcome may be uncertain.</exception>
    public async ValueTask<AtomicProcessExecution<TResult>> ExecuteAsync(OperationContext context, TInput input)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        var plan = executor.Plan;
        var value = PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(input));
        if (!PortableExecutionValidator.Validate(value, plan.ValidationContext.ShapeGraph).IsValid)
            throw new ArgumentException("Input must satisfy the exact process contract.", nameof(input));
        var id = Guid.NewGuid().ToString("N");
        var execution = await executor.ExecuteAtomicAsync(context, new(new(id), new("1")), value,
            new(scope, new(id), new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal),
                plan.Document.Metadata.Provenance), timeout).ConfigureAwait(false);
        return new(execution);
    }
}

/// <summary>Typed access to a single atomic process decision.</summary>
/// <typeparam name="TResult">Declared result.</typeparam>
public sealed class AtomicProcessExecution<TResult>
{
    internal AtomicProcessExecution(EphemeralProcessResult execution) => Execution = execution;

    /// <summary>Original terminal decision and protected operation evidence.</summary>
    public EphemeralProcessResult Execution { get; }

    /// <summary>True only for a failed attempt with a strict transition refusal. Handled TryTransition outcomes are ordinary results.</summary>
    public bool IsTransitionRejected => Execution.Decision.Disposition == ProcessActivationDisposition.Failed
        && Execution.Evidence.CompletedOperations.Values.Any(operation =>
            operation.Failure?.Code == PostgresPersistenceRegistration.TransitionRejectedCode);

    /// <summary>Decode the disclosed result after commit. Decoding failure does not undo the commit.</summary>
    /// <returns>The typed terminal output.</returns>
    /// <exception cref="InvalidOperationException">The attempt failed or no output was disclosed.</exception>
    /// <exception cref="OperationCanceledException">The process was cancelled.</exception>
    /// <exception cref="System.Text.Json.JsonException">Output is incompatible with the declared result.</exception>
    public TResult RequireResult() => Execution.Decision.State.Terminal.RequireOutput<TResult>();
}
