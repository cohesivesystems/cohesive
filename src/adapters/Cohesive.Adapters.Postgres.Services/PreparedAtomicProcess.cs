using System.Linq.Expressions;
using Cohesive.Transitions.Authoring;
using Cohesive.Processes.IR;
using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Storage;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Prepares direct invocations of generated atomic models on PostgreSQL.</summary>
public static class AtomicProcessExtensions
{
    /// <summary>Lower a subject selector and typed transition into one ordinary atomic Process.
    /// Publication, admission and authorization use the same locked subject as an authored Process.</summary>
    public static PreparedAtomicProcess<TInput, TResult> PrepareAtomic<TEntity, TInput, TResult>(
        this PostgresPersistenceRegistration storage, Transition<TEntity, TInput, TResult> transition,
        Expression<Func<TInput, object?>> subject, InteractionAuthorityScope scope,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, TimeSpan timeout,
        ProcessIsolation isolation = ProcessIsolation.ReadCommitted)
        where TEntity : notnull where TInput : notnull where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(transition);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        var reference = transition.Reference;
        var metadata = new ProcessAuthoringMetadata(new("atomic/" + reference.DefinitionId.Value),
            reference.RevisionId, ProcessRecoveryPolicy.ContinueAttempt, transition.Document.Metadata.Provenance);
        var model = ServiceMutation.Apply(transition, subject).Build(metadata.RequireAtomicity(isolation));
        return new(storage.BindAtomicCore(model, scope, [ProcessDependency.Transition(transition)], authorizeResource,
            shapeGraph: null, validateResource: null, admit: null), timeout);
    }

    /// <summary>
    /// Bind the generated model once for a trusted authority and partition. Each ExecuteAsync uses its own atomic
    /// attempt. The caller supplies admission and identity. Grant locked rows with authorizeResource and native
    /// queries with authorizeQuery. StateOnly opts out of transition receipts. Use WithConflictRetries to retry confirmed PostgreSQL serialization failures and deadlocks.
    /// </summary>
    /// <typeparam name="TInput">Process input.</typeparam>
    /// <typeparam name="TResult">Declared result.</typeparam>
    /// <param name="storage">Registration owning all participants.</param>
    /// <param name="model">Fully constructed generated model.</param>
    /// <param name="scope">Trusted authority and partition for every invocation.</param>
    /// <param name="authorizeResource">Check each locked row or creation candidate against the current context.</param>
    /// <param name="timeout">Positive execution budget shared across attempts.</param>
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
        var binding = storage.BindAtomicCore(model.Definition, scope, model.Dependencies, authorizeResource,
            shapeGraph: null, validateResource: null, admit: null,
            authorizeQuery: authorizeQuery, receipts: receipts);
        return new(binding, timeout);
    }
}

/// <summary>A typed activation-local command. Each invocation makes one attempt by default.</summary>
/// <typeparam name="TInput">Process input.</typeparam>
/// <typeparam name="TResult">Declared result.</typeparam>
public sealed class PreparedAtomicProcess<TInput, TResult> : IPreparedAtomicProcess<TInput, TResult>
{
    readonly PostgresPersistenceRegistration.ICreateValidation validation;
    readonly EphemeralProcessExecutor executor;
    readonly InteractionAuthorityScope scope;
    readonly TimeSpan timeout;
    readonly int maxAttempts = 1;

    /// <summary>Check live create columns and conflict keys after migrations and before dispatch.</summary>
    /// <param name="cancellationToken">Cancels catalog inspection.</param>
    /// <returns>Completion without writes. Commands without creation participants need no connection.</returns>
    /// <exception cref="PostgresSchemaValidationException">A mapped create table, column or key is incompatible.</exception>
    public Task ValidateCreateMappingsAsync(CancellationToken cancellationToken = default) =>
        validation.ValidateCreateMappingsAsync(cancellationToken);

    /// <inheritdoc/>
    public ExecutionDefinitionDocument Document => executor.Plan.Document;
    /// <inheritdoc/>
    public TimeSpan Timeout => timeout;
    /// <inheritdoc/>
    public InteractionAuthorityScope Scope => scope;

    internal PreparedAtomicProcess(PostgresPersistenceRegistration.ICreateValidation binding, TimeSpan timeout)
    {
        validation = binding;
        executor = EphemeralProcessExecutor.BindAtomic(binding);
        scope = binding.Scope;
        this.timeout = timeout;
    }

    PreparedAtomicProcess(PreparedAtomicProcess<TInput, TResult> command, int maxAttempts)
    {
        validation = command.validation;
        executor = command.executor;
        scope = command.scope;
        timeout = command.timeout;
        this.maxAttempts = maxAttempts;
    }

    /// <summary>
    /// Return a new command that retries the entire transaction only on PostgreSQL serialization failure
    /// (40001) or deadlock (40P01). Each attempt gets fresh state and repeats authorization under one timeout.
    /// </summary>
    /// <remarks>
    /// Use only with repeatable callbacks. Rejections, cancellation and uncertain commit outcomes are never
    /// retried. Only the last attempt supplies the result or exception evidence.
    /// </remarks>
    /// <param name="maxAttempts">Total attempts including the first. One disables retries.</param>
    /// <exception cref="ArgumentOutOfRangeException">The attempt count is not positive.</exception>
    public PreparedAtomicProcess<TInput, TResult> WithConflictRetries(int maxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
        return new(this, maxAttempts);
    }

    /// <summary>Execute under the supplied caller context. Only completed decisions commit.</summary>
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
        var remaining = timeout;
        var started = maxAttempts > 1 ? context.TimeProvider.GetTimestamp() : 0;
        for (var attempt = 1; ; attempt++)
        {
            context.ThrowIfCancellationRequested();
            var id = Guid.NewGuid().ToString("N");
            try
            {
                var execution = await executor.ExecuteAtomicAsync(context, new(new(id), new("1")), value,
                    new(scope, new(id), new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal),
                        plan.Document.Metadata.Provenance), remaining).ConfigureAwait(false);
                return new(execution);
            }
            catch (EphemeralProcessExecutionException error) when (attempt < maxAttempts &&
                error.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                // The executor has disposed the aborted transaction. Replay the frozen input, never an
                // individual write. A lost connection or ambiguous commit cannot enter this path.
                remaining = timeout - context.TimeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw new OperationCanceledException("Atomic command deadline elapsed.", error);
            }
        }
    }
}
