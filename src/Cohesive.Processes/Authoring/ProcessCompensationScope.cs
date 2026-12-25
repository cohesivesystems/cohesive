using System.ComponentModel;
using Cohesive.Execution;
using Cohesive.Processes.IR;
using static Cohesive.Processes.Authoring.ProcessAuthoringIdentities;

namespace Cohesive.Processes.Authoring;

/// <summary>Syntax-only recovery scope inside a generated Process. Each effect owns its committed receipt.</summary>
public sealed partial class ProcessCompensationScope<TResult>
{
    internal ProcessCompensationScope() { }

    /// <summary>Also unwind when the containing Process explicitly fails. Scoped refusals always unwind.</summary>
    public ProcessCompensationScope<TResult> CompensateOnFailure() => throw ProcessContext.SyntaxOnly();

    /// <summary>On cooperative cancellation, settle the emitted Request and reverse confirmed
    /// receipts before closing the attempt with the supplied cancellation detail.</summary>
    public ProcessCompensationScope<TResult> CompensateOnCancellation(TResult cancelled) => throw ProcessContext.SyntaxOnly();

    /// <summary>Open a sequential child with the same binding catalog, failure policy and
    /// intervention result. Complete transfers ownership to the parent. Compensate undoes
    /// just the child before resuming its parent.</summary>
    public ProcessCompensationScope<TResult> Nested(string name) => throw ProcessContext.SyntaxOnly();

    /// <summary>Bind a committed result to its correction. A definitive refusal unwinds earlier commits
    /// before failing with the supplied domain result. Ambiguous effects require reconciliation.</summary>
    public ProcessAwaitable<TReceipt> Effect<TRequest, TForward, TReceipt, TUndo>(
        RequestProtocol<TRequest, TForward> protocol, TRequest input,
        RequestProtocol<TReceipt, TUndo> compensate, TResult onRefused, ExecutionNodeId? id = null)
        where TForward : notnull where TUndo : notnull => throw ProcessContext.SyntaxOnly();

    /// <summary>Finish with a request whose refusal unwinds earlier commits. Follow with Complete or a successful return.</summary>
    public ProcessTask Effect<TRequest, TForward>(RequestProtocol<TRequest, TForward> protocol,
        TRequest input, TResult onRefused, ExecutionNodeId? id = null) where TForward : notnull =>
        throw ProcessContext.SyntaxOnly();

    /// <summary>End the cancellation window before sending the final request. Refusal still unwinds
    /// earlier receipts. Only expose cancellation through a host that checks the outstanding wait.</summary>
    public ProcessTask Finish<TRequest, TForward>(RequestProtocol<TRequest, TForward> protocol,
        TRequest input, TResult onRefused, ExecutionNodeId? id = null) where TForward : notnull =>
        throw ProcessContext.SyntaxOnly();

    /// <summary>Transfer a child's committed receipts to its parent, or end recovery ownership
    /// at the root. This declaration does not commit a database transaction.</summary>
    public ProcessTask Complete() => throw ProcessContext.SyntaxOnly();

    /// <summary>Reverse a child's commitments and resume the parent. At the root,
    /// unwind committed effects before the immediately following return or failure.</summary>
    public ProcessTask Compensate() => throw ProcessContext.SyntaxOnly();
}

public sealed partial class ProcessBuilder<TInput, TResult>
{
    /// <summary>Prepare a sequential compensation scope while lowering a generated Process.</summary>
    /// <remarks>Generated code in the application assembly calls this method. Author scopes via ProcessContext.Scope.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public CompensationPlan CompensationScope(string name, DurableRequestBindingCatalog bindings,
        ProcessValue<TResult> intervention, ProcessValue<TResult>? cancelled = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(bindings);
        context.RequireValue(intervention);
        if (context.Metadata.AtomicIsolation != null || context.Metadata.RecoveryPolicy != ProcessRecoveryPolicy.ContinueAttempt)
            throw new ArgumentException("Compensation requires a continuing attempt outside an atomic database scope.");
        if (cancelled != null) context.RequireValue(cancelled);
        return new(this, new(name), bindings, intervention, cancelled);
    }

    /// <summary>Build-time lowering only. No registrations or callbacks survive in the Process document.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed partial class CompensationPlan
    {
        readonly ProcessBuilder<TInput, TResult> builder;
        readonly ExecutionNodeId scope;
        readonly DurableRequestBindingCatalog bindings;
        readonly ProcessValue<TResult> intervention;
        // Cancellation enters at a Request wait. The current receipt is bound on its cancellation
        // edge. Earlier receipts are already bound, so their reverse path can be shared.
        sealed record Correction(Func<ExecutionNodeId, ExecutionNodeId, ProcessCompensationTrigger, ExecutionNodeId> Build,
            ExecutionNodeId? CancelPrefix);
        readonly CompensationGraph<Correction> graph;
        readonly ExecutionNodeId? cancelled;
        bool interventionEmitted;

        // Capture the declaring child during preparation. The delayed success edge
        // and the reversal paths may be built after ownership moved to the parent.
        ProcessCompensationSite Site() => new(scope, graph.NestedScope);

        internal CompensationPlan(ProcessBuilder<TInput, TResult> builder, ExecutionNodeId scope,
            DurableRequestBindingCatalog bindings, ProcessValue<TResult> intervention, ProcessValue<TResult>? cancelled)
        {
            this.builder = builder;
            graph = new(cancelled != null);
            this.scope = scope;
            this.bindings = bindings;
            this.intervention = intervention;
            if (cancelled != null)
            {
                this.cancelled = NodeFor(scope, "cancelled");
                builder.Return(this.cancelled.Value, cancelled);
            }
        }

        /// <summary>Prepare one request and bind its exact receipt to its correction.
        /// The returned authoring action attaches the success edge when the successor is known.</summary>
        public Action<ExecutionNodeId> Effect<TRequest, TForward, TReceipt, TUndo>(
            ExecutionNodeId id, RequestProtocol<TRequest, TForward> protocol, ProcessValue<TRequest> input,
            ProcessValue<TResult> onRefused, ProcessBinding<TReceipt> receipt, RequestProtocol<TReceipt, TUndo> compensate)
            where TForward : notnull where TUndo : notnull
        {
            var result = Validate(protocol);
            Validate(compensate);
            builder.context.RequireValue(receipt.Value);
            if (result.PayloadType != typeof(TReceipt) || result.Schema.Contract != compensate.InputContract ||
                receipt.Contract != result.Schema.Contract)
                throw new ArgumentException($"Compensation for '{id}' must consume its committed receipt.");

            // Construct this refusal path before registering this step. Only the success edge
            // binds the receipt and can lead to subsequent steps that need this correction.
            var refused = NodeFor(id, "refused");
            builder.Fail(refused, onRefused);
            var failure = Recover(refused, ProcessCompensationTrigger.Refusal);
            var site = Site();
            Routes? recovery = null;
            ExecutionNodeId? prefix = null;
            Action? emitPrefix = null;
            if (cancelled is { } terminal)
            {
                EnsureIntervention();
                var previous = graph.BeginEffect()?.CancelPrefix ?? terminal;
                var late = builder.Output<TReceipt>(BindingFor(id, "cancel-receipt"), receipt.Contract);
                var reverseCurrent = Undo(NodeFor(id, "cancel-current"), late.Value, previous, previous);
                recovery = new(reverseCurrent, previous, late.RequireOutput());
                // Only materialize a prefix if a later effect needs it.
                prefix = NodeFor(id, "cancel-prefix");
                emitPrefix = () => Undo(prefix.Value, receipt.Value, previous, previous);
            }
            graph.Register(new((exit, next, trigger) =>
                Undo(new($"{scope.Value}/exit/{exit.Value}/compensate/{id.Value}"), receipt.Value, next, recovery?.Refused, trigger), prefix), emitPrefix);
            return next => Emit(id, site, protocol, input, new(next, failure, receipt.RequireOutput()), recovery);

            ExecutionNodeId Undo(ExecutionNodeId undo, ProcessValue<TReceipt> value, ExecutionNodeId next, ExecutionNodeId? cancelNext,
                ProcessCompensationTrigger trigger = ProcessCompensationTrigger.Cancellation)
            {
                var failed = NodeFor(scope, "intervention");
                Emit(undo, site.Correction(id, trigger), compensate, value, new(next, failed), cancelNext is { } target ? new(target, failed) : null);
                return undo;
            }
        }

        /// <summary>Close the scope with an unpaired final request.</summary>
        public Action<ExecutionNodeId> Effect<TRequest, TForward>(ExecutionNodeId id,
            RequestProtocol<TRequest, TForward> protocol, ProcessValue<TRequest> input, ProcessValue<TResult> onRefused)
            where TForward : notnull
        {
            if (cancelled != null)
                throw new InvalidOperationException("Every cancellable effect must have a correction.");
            return Finish(id, protocol, input, onRefused);
        }

        /// <summary>Emit a final request without a cancellation route, retaining refusal recovery.</summary>
        public Action<ExecutionNodeId> Finish<TRequest, TForward>(ExecutionNodeId id,
            RequestProtocol<TRequest, TForward> protocol, ProcessValue<TRequest> input, ProcessValue<TResult> onRefused)
            where TForward : notnull
        {
            Validate(protocol);
            var refused = NodeFor(id, "refused");
            builder.Fail(refused, onRefused);
            var failure = Recover(refused, ProcessCompensationTrigger.Refusal);
            var site = Site();
            return next => Emit(id, site, protocol, input, new(next, failure));
        }

        /// <summary>Build a reverse path to this exit preserving its domain result. A refused
        /// correction stops before earlier dependencies are released.</summary>
        public ExecutionNodeId Recover(ExecutionNodeId exit, ProcessCompensationTrigger trigger = ProcessCompensationTrigger.Failure) =>
            Reverse(graph.Recover(), exit, exit, trigger);

        /// <summary>Capture the actual receipt boundary while constructing the plan.</summary>
        public void BeginNested(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            graph.BeginNested(name);
        }

        /// <summary>Leave the child's receipts eligible for parent recovery.</summary>
        public void CompleteNested(string name) => graph.CompleteNested(name);

        /// <summary>Detach only the active child's receipts before preparing the next request.</summary>
        public Func<ExecutionNodeId, ExecutionNodeId> CompensateNested(string name)
        {
            var child = graph.CompensateNested(name);
            var exit = new ExecutionNodeId($"{scope.Value}/nested/{name}");
            return next => Reverse(child, exit, next, ProcessCompensationTrigger.Explicit);
        }

        void EnsureIntervention()
        {
            if (!interventionEmitted)
            {
                builder.Fail(NodeFor(scope, "intervention"), intervention);
                interventionEmitted = true;
            }
        }

        ExecutionNodeId Reverse(IReadOnlyList<Correction> pending, ExecutionNodeId exit, ExecutionNodeId next,
            ProcessCompensationTrigger trigger)
        {
            if (pending.Count == 0) return next;
            EnsureIntervention();
            // Prepending in source order makes the latest correction run first.
            foreach (var correct in pending)
                next = correct.Build(exit, next, trigger);
            return next;
        }

        RequestProtocolOutcome Validate<T, TOutcomes>(RequestProtocol<T, TOutcomes> protocol) where TOutcomes : notnull
        {
            ArgumentNullException.ThrowIfNull(protocol);
            var name = protocol.Request.Definition.DefinitionId.Value;
            if (!protocol.IsValid)
                throw new ArgumentException($"Invalid request protocol '{name}'.", nameof(protocol));
            var policy = protocol.Definition.Response;
            if (policy.Retry is not (RequestRetrySemantics.StableIdentity or RequestRetrySemantics.ReconcileBeforeRetry)
                || policy.AmbiguousOutcome != RequestResolutionSemantics.Reconcile
                || policy.UnresolvedOutcome is not (RequestResolutionSemantics.Escalate or RequestResolutionSemantics.Reconcile))
                throw new ArgumentException($"'{name}' must preserve identity and reconcile ambiguous effects.");
            if (!bindings.TryResolve(protocol.Request, out var binding) || binding is null)
                throw new ArgumentException($"No durable binding for '{name}'.");
            if (binding.IdempotencyEvidence == DurableOperationIdempotencyEvidence.None)
                throw new ArgumentException($"'{name}' requires idempotency evidence.");
            var validation = new DurableOperationReferenceExecutor(protocol.Catalog).ValidateBinding(binding);
            if (!validation.IsValid)
                throw new ArgumentException($"Invalid binding for '{name}': " +
                    string.Join(", ", validation.Diagnostics.Select(d => d.Code)));
            var outcomes = protocol.TerminalOutcomes;
            if (outcomes.Count(o => o.Definition is RequestResultDefinition) != 1 ||
                !outcomes.Any(o => o.Definition is RequestFailureDefinition) ||
                outcomes.Any(o => o.Definition is not (RequestResultDefinition or RequestFailureDefinition)))
                throw new ArgumentException("A scoped request needs one committed result and only definitive refusals.");
            return outcomes.Single(o => o.Definition is RequestResultDefinition);
        }

        readonly record struct Routes(ExecutionNodeId Committed, ExecutionNodeId Refused, ProcessOutputBinding? Receipt = null);

        void Emit<T, TOutcomes>(ExecutionNodeId id, ProcessCompensationSite site, RequestProtocol<T, TOutcomes> protocol,
            ProcessValue<T> input, Routes normal, Routes? cancellation = null, ProcessOutputBinding? settled = null)
            where TOutcomes : notnull
        {
            builder.BuildRequest(id, protocol.Request, input, [.. protocol.TerminalOutcomes.Select(outcome =>
            {
                var branch = NodeForRequestOutcome(id, outcome.Id);
                var committed = outcome.Definition is RequestResultDefinition;
                ProcessContinuation Route(Routes routes, string role) =>
                    new(builder.Edge(branch, role, committed ? routes.Committed : routes.Refused),
                        committed ? routes.Receipt : null);
                return builder.BuildRequestOutcome(branch, outcome.Id, Route(normal, "next"),
                    onCancellation: cancellation is { } recovery ? Route(recovery, "cancel") : null);
            })], settled, site);
        }
    }
}
