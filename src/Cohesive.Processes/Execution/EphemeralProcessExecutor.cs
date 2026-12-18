using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;

namespace Cohesive.Processes.Execution;

/// <summary>Prepared, invocation-local execution of a finite Process through the canonical interpreter.</summary>
/// <remarks>
/// The executor retains only immutable preparation. Each invocation owns its continuation and host evidence;
/// there is no scheduler, checkpoint store, mutation retry, or recovery after interruption. Ordinary hosts commit independently.
/// An atomic binding supplies all operations within one transaction and publishes only on terminal success.
/// Hosts must enforce authorization and conditional commits and must not produce interaction emissions.
/// </remarks>
public sealed class EphemeralProcessExecutor
{
    readonly IAtomicProcessBinding? atomic;

    /// <summary>Prepare an atomic realization. An ordinary host cannot be substituted at invocation.</summary>
    public static EphemeralProcessExecutor BindAtomic(IAtomicProcessBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.Plan.Definition.AtomicIsolation != binding.Isolation || !Enum.IsDefined(binding.Isolation))
            throw new ArgumentException("The binding must supply the exact declared atomic isolation level.", nameof(binding));
        return new(binding.Plan, binding);
    }

    /// <summary>Admits a plan once, without resolving or invoking any physical operation.</summary>
    /// <exception cref="ArgumentNullException">The plan is null.</exception>
    /// <exception cref="ArgumentException">The plan needs an unsupported construct or atomic scope.</exception>
    public EphemeralProcessExecutor(CompiledProcessPlan plan) : this(plan, null) { }

    EphemeralProcessExecutor(CompiledProcessPlan plan, IAtomicProcessBinding? atomic)
    {
        this.atomic = atomic;
        ArgumentNullException.ThrowIfNull(plan);
        Realization = atomic is null ? Realize(plan)
            : ProcessInterpreterRealizationCompiler.Compile(plan, atomic.Capabilities, ProcessExecutionLifetime.Ephemeral);
        var validation = Diagnostics(Realization);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join("; ", validation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")), nameof(plan));
        Plan = plan;
    }

    /// <summary>Exact immutable Process authority, shared across invocations.</summary>
    public CompiledProcessPlan Plan { get; }

    /// <summary>Explains unsupported demands before any input, repository, or host is evaluated.</summary>
    /// <remarks>This target supports sequential host operations and finite branch selection. Durable boundaries,
    /// interactions, child work and parallel admission require another realization. Per-operation persistence
    /// guarantees remain the host's responsibility; successful validation does not establish ACID semantics.</remarks>
    /// <exception cref="ArgumentNullException">The plan is null.</exception>
    public static DocumentValidationResult Validate(CompiledProcessPlan plan) => Diagnostics(Realize(plan));

    /// <summary>Compiler-owned capability evidence for this exact plan and its ephemeral operating boundaries.</summary>
    public ProcessInterpreterRealizationReport Realization { get; }

    /// <summary>Declared finite-host capabilities, including explicit recovery gaps.</summary>
    public static ProcessInterpreterCapabilityProfile CapabilityProfile => Profile.Value;

    static readonly Lazy<ProcessInterpreterCapabilityProfile> Profile = new(() =>
    {
        var evidence = new List<ProcessInterpreterCapabilityEvidence>();
        foreach (var wireName in new[] { ProcessWireNames.InvokeTransitionNode, ProcessWireNames.EvaluateRelationNode,
            ProcessWireNames.ChoiceNode, ProcessWireNames.MatchNode, ProcessWireNames.ReturnNode, ProcessWireNames.FailNode })
            evidence.Add(new(new($"ephemeral/construct/{wireName}"), ProcessInterpreterRequirementKey.ForConstruct(wireName), CapabilityRealizationKind.Native));
        foreach (var key in new[] { ProcessInterpreterGuarantees.ExactDefinitionPinning,
            ProcessInterpreterGuarantees.StableExecutionIdentity, ProcessInterpreterGuarantees.StatusTraceAndExplain })
            evidence.Add(new(new($"ephemeral/{key.Name}"), key, CapabilityRealizationKind.Native));
        evidence.Add(new(new("ephemeral/replay"), ProcessInterpreterGuarantees.DeterministicReplay,
            CapabilityRealizationKind.Constrained, operatingBoundaries: [new("activation-local-materialization/no-restart")]));
        evidence.Add(new(new("ephemeral/effects"), ProcessInterpreterGuarantees.ExternalEffectDelivery,
            CapabilityRealizationKind.Constrained, operatingBoundaries: [new("host/no-interaction-emissions"), new("invocation/no-automatic-mutation-retry")]));
        evidence.Add(new(new("ephemeral/payloads"), ProcessInterpreterGuarantees.SensitiveAndOversizedPayloads,
            CapabilityRealizationKind.Constrained, operatingBoundaries: [new("invocation/protected-in-memory-evidence")]));
        evidence.AddRange(ProcessRecoveryRequirements.WorkerTakeover.Select(key =>
            new ProcessInterpreterCapabilityEvidence(new("ephemeral/" + key.Name), key, CapabilityRealizationKind.Unavailable)));
        return new(new("cohesive.processes/ephemeral/v2"), new("cohesive.processes/ephemeral"), [.. evidence]);
    });

    static ProcessInterpreterRealizationReport Realize(CompiledProcessPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return ProcessInterpreterRealizationCompiler.Compile(plan, Profile.Value, ProcessExecutionLifetime.Ephemeral);
    }

    static DocumentValidationResult Diagnostics(ProcessInterpreterRealizationReport report) => new(
        [.. report.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d =>
            new DocumentValidationDiagnostic(
                d.Requirement == ProcessInterpreterGuarantees.WholeDefinitionAtomicity ? "processes.ephemeral.atomicScopeUnsupported"
                    : d.Requirement?.Category == ProcessInterpreterRequirementCategory.Construct ? "processes.ephemeral.constructUnsupported"
                    : "processes.ephemeral.capabilityUnsupported",
                d.Severity, d.Message, "/realization"))]);

    /// <summary>Executes one fresh attempt with a cooperative deadline and no automatic continuation or retry.</summary>
    /// <param name="context">Invocation identity, time provider, and caller cancellation.</param>
    /// <param name="continuation">Fresh invocation identity; reusing it does not provide deduplication.</param>
    /// <param name="input">Input satisfying the exact Process contract.</param>
    /// <param name="activationContext">Explicit authority, lineage and activation-local delivery policy.</param>
    /// <param name="host">Invocation-scoped physical operations; must honor cancellation and emit no interactions.</param>
    /// <param name="timeout">Positive finite cancellation budget, measured using the context's time provider.</param>
    /// <param name="attribution">Optional admitted start context for scoped reads.</param>
    /// <returns>Canonical terminal decision, including output and ordered execution evidence.</returns>
    /// <remarks>The deadline requests cancellation; it cannot forcibly interrupt an uncooperative host. This method
    /// waits for host quiescence rather than abandon a potentially writing task. Cancellation or an exception can
    /// follow committed writes and must never be interpreted as rollback or permission to retry the mutation.</remarks>
    /// <exception cref="ArgumentException">Input, invocation identity, or delivery policy is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Timeout is not positive and representable by a timer.</exception>
    /// <exception cref="OperationCanceledException">Caller cancellation or deadline is observed; writes may have committed.</exception>
    /// <exception cref="EphemeralProcessExecutionException">Host execution or canonical evidence validation fails; earlier outcomes are retained.</exception>
    public ValueTask<EphemeralProcessResult> ExecuteAsync(OperationContext context,
        ProcessContinuationIdentity continuation, PortableValue input, ProcessActivationContext activationContext,
        IAsyncProcessReferenceHost host, TimeSpan timeout, ProcessControlCommandContext? attribution = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (atomic is not null) throw new InvalidOperationException("Only the transaction-bound host can execute this Process.");
        return ExecuteCoreAsync(context, continuation, input, activationContext, host, timeout, attribution);
    }

    /// <summary>Execute one atomic attempt. A failed decision aborts all operations. Exceptions during commit
    /// can mean an unknown outcome and never cause automatic retry.</summary>
    public ValueTask<EphemeralProcessResult> ExecuteAtomicAsync(OperationContext context,
        ProcessContinuationIdentity continuation, PortableValue input, ProcessActivationContext activationContext,
        TimeSpan timeout, ProcessControlCommandContext? attribution = null)
    {
        if (atomic is null) throw new InvalidOperationException("An atomic Process binding is required.");
        return ExecuteCoreAsync(context, continuation, input, activationContext, null, timeout, attribution);
    }

    async ValueTask<EphemeralProcessResult> ExecuteCoreAsync(OperationContext context,
        ProcessContinuationIdentity continuation, PortableValue input, ProcessActivationContext activationContext,
        IAsyncProcessReferenceHost? host, TimeSpan timeout, ProcessControlCommandContext? attribution)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(activationContext);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (activationContext.Delivery.Durability != InteractionDurabilityDemand.ActivationLocal)
            throw new ArgumentException("Ephemeral execution requires activation-local delivery.", nameof(activationContext));
        context.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(timeout, context.TimeProvider);
        using var linked = context.CancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, deadline.Token)
            : null;
        var cancellation = linked ?? deadline;
        var scoped = context.WithCancellationToken(cancellation.Token);
        var state = ProcessReferenceInterpreter.Create(Plan, continuation, input);
        var activation = new ProcessActivation(new("ephemeral/0"), ProcessActivationCause.Start,
            context.UtcNow, activationContext);
        await using var session = atomic is null ? null
            : await atomic.BeginAsync(scoped, activationContext, input).ConfigureAwait(false);
        var observedHost = new ObservedHost(session ?? host ?? throw new InvalidOperationException("Missing atomic session."), attribution);
        try
        {
            var decision = await ProcessReferenceInterpreter.ReduceAsync(
                scoped, Plan, state, activation, observedHost, deferTrace: true).ConfigureAwait(false);
            if (!decision.Emissions.IsEmpty)
                throw new InvalidOperationException("The ephemeral host produced interactions without a qualified delivery boundary; writes may already have committed.");
            if (decision.Disposition is not (ProcessActivationDisposition.Completed or ProcessActivationDisposition.Failed
                or ProcessActivationDisposition.Cancelled or ProcessActivationDisposition.Rejected))
                throw new InvalidOperationException("Ephemeral execution did not terminate; no background continuation was admitted.");
            if (session is IStagedAtomicProcessSession { UnconfirmedWrite: not null } staged)
                await staged.FlushAsync(scoped).ConfigureAwait(false);
            var evidence = Snapshot();
            if (session is not null && decision.Disposition == ProcessActivationDisposition.Completed)
            {
                scoped.ThrowIfCancellationRequested();
                await session.CommitAsync(scoped.CancellationToken).ConfigureAwait(false);
            }
            return new(decision, evidence);
        }
        catch (OperationCanceledException exception)
        {
            throw new EphemeralProcessInterruptedException(Snapshot(), exception);
        }
        catch (Exception exception)
        {
            throw new EphemeralProcessExecutionException(Snapshot(), exception);
        }

        EphemeralProcessEvidence Snapshot()
        {
            // A failed combined command never completed the earlier locked write,
            // even though its provisional decision allowed the reducer to branch.
            var interrupted = observedHost.InFlight;
            if (session is IStagedAtomicProcessSession { UnconfirmedWrite: { } node })
            {
                observedHost.Results.Remove(node);
                interrupted = node;
            }
            return new(Plan.DefinitionReference, continuation,
                observedHost.Results.ToImmutable(), interrupted);
        }
    }

    sealed class ObservedHost(IAsyncProcessReferenceHost inner, ProcessControlCommandContext? attribution) : IAsyncProcessReferenceHost
    {
        // Each attempt owns one builder. Freezing it publishes the immutable map
        // without copying a second mutable dictionary into the evidence.
        internal ImmutableDictionary<ExecutionNodeId, ProcessOperationResult>.Builder Results { get; }
            = ImmutableDictionary.CreateBuilder<ExecutionNodeId, ProcessOperationResult>();
        internal ExecutionNodeId? InFlight { get; private set; }

        // Only the reducer consumes these private observations, once per
        // invocation or read attempt. Published evidence never owns a suspension.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<ProcessOperationResult> InvokeTransitionAsync(OperationContext context, ProcessTransitionInvocation invocation)
        {
            InFlight = invocation.Node;
            return Observe(invocation.Node, await inner.InvokeTransitionAsync(context, invocation).ConfigureAwait(false));
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<ProcessOperationResult> EvaluateRelationAsync(OperationContext context, ProcessRelationEvaluation evaluation)
        {
            InFlight = evaluation.Node;
            if (attribution is not null) evaluation = evaluation.WithInvocationStartContext(attribution);
            return Observe(evaluation.Node, await inner.EvaluateRelationAsync(context, evaluation).ConfigureAwait(false), replaceFailedRead: evaluation.Policy is { MaxAttempts: > 1 });
        }

        ProcessOperationResult Observe(ExecutionNodeId node, ProcessOperationResult result, bool replaceFailedRead = false)
        {
            if (result is null || !result.IsValidOutcome())
                throw new InvalidOperationException("The ephemeral host returned invalid operation evidence.");
            // Builder.Add accepts an equal value twice. Preserve the host's
            // duplicate-node rejection even when the outcomes compare equal.
            if (Results.TryGetValue(node, out var previous))
            {
                if (!replaceFailedRead || previous.IsSuccessful)
                    throw new ArgumentException("Duplicate operation evidence for the same Process node.");
                Results[node] = result;
            }
            else
                Results.Add(node, result);
            InFlight = null;
            if (!result.Emissions.IsEmpty)
                throw new InvalidOperationException("The ephemeral host produced interactions without a qualified delivery boundary; writes may already have committed.");
            return result;
        }

        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(OperationContext context,
            ProcessSignalTargetResolution resolution) => throw new InvalidOperationException("Signals are not admitted by this realization.");
    }

}


/// <summary>Invocation-local host evidence shared by terminal results and physical interruptions.</summary>
/// <param name="Definition">Exact Process authority.</param>
/// <param name="Continuation">Invocation identity; not a durable checkpoint.</param>
/// <param name="CompletedOperations">Last returned canonical outcome per node, including authoritative receipt locators.
/// For a retried read this is the last returned attempt; InterruptedOperation may identify a later interrupted attempt.</param>
/// <param name="InterruptedOperation">Host call entered without returned evidence; effects may be uncertain.</param>
/// <remarks>This evidence may contain private data. It requires resource authorization and must not be exported
/// as telemetry labels or a public exception payload. Missing evidence never proves absence of a commit.</remarks>
public sealed record EphemeralProcessEvidence(ExecutionDefinitionReference Definition,
    ProcessContinuationIdentity Continuation, ImmutableDictionary<ExecutionNodeId, ProcessOperationResult> CompletedOperations,
    ExecutionNodeId? InterruptedOperation);

/// <summary>A canonical terminal decision with the host evidence needed to reconcile earlier effects.</summary>
/// <param name="Decision">Native Process decision, including its public output and trace.</param>
/// <param name="Evidence">Returned host outcomes, including receipts even when a later step failed.</param>
public sealed record EphemeralProcessResult(ProcessActivationDecision Decision, EphemeralProcessEvidence Evidence);

/// <summary>Cancellation of an ephemeral attempt; does not imply rollback or safe replay.</summary>
public sealed class EphemeralProcessInterruptedException : OperationCanceledException
{
    internal EphemeralProcessInterruptedException(EphemeralProcessEvidence evidence, OperationCanceledException cause)
        : base("Ephemeral execution was interrupted; inspect operation evidence before deciding whether any mutation can be retried.", cause, cause.CancellationToken) => Evidence = evidence;

    /// <summary>Protected invocation evidence; missing outcomes may represent uncertain effects.</summary>
    public EphemeralProcessEvidence Evidence { get; }
}

/// <summary>A physical execution failure retaining earlier host outcomes without claiming rollback.</summary>
public sealed class EphemeralProcessExecutionException : Exception
{
    internal EphemeralProcessExecutionException(EphemeralProcessEvidence evidence, Exception cause)
        : base("Ephemeral execution failed; inspect operation evidence before deciding whether any mutation can be retried.", cause) => Evidence = evidence;

    /// <summary>Protected invocation evidence, including any returned authoritative commit locators.</summary>
    public EphemeralProcessEvidence Evidence { get; }
}
