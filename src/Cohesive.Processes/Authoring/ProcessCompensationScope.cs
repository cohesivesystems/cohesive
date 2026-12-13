using System.ComponentModel;
using Cohesive.Execution;
using Cohesive.Processes.IR;
using static Cohesive.Processes.Authoring.ProcessAuthoringIdentities;

namespace Cohesive.Processes.Authoring;

/// <summary>Syntax-only recovery scope inside a generated Process. Each effect owns its committed receipt.</summary>
public sealed class ProcessCompensationScope<TResult>
{
    internal ProcessCompensationScope() { }

    /// <summary>Also unwind when the containing Process explicitly fails. Scoped refusals always unwind.</summary>
    public ProcessCompensationScope<TResult> CompensateOnFailure() => throw ProcessContext.SyntaxOnly();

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
        ProcessValue<TResult> intervention)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(bindings);
        context.RequireValue(intervention);
        if (context.Metadata.AtomicIsolation != null || context.Metadata.RecoveryPolicy != ProcessRecoveryPolicy.ContinueAttempt)
            throw new ArgumentException("Compensation requires a continuing attempt outside an atomic database scope.");
        return new(this, new(name), bindings, intervention);
    }

    /// <summary>Build-time lowering only. No registrations or callbacks survive in the Process document.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class CompensationPlan
    {
        readonly ProcessBuilder<TInput, TResult> builder;
        readonly ExecutionNodeId scope;
        readonly DurableRequestBindingCatalog bindings;
        readonly ProcessValue<TResult> intervention;
        readonly List<Func<ExecutionNodeId, ExecutionNodeId, ExecutionNodeId>> corrections = [];
        readonly Stack<(string Name, int Start)> nested = new();
        bool interventionEmitted;

        internal CompensationPlan(ProcessBuilder<TInput, TResult> builder, ExecutionNodeId scope,
            DurableRequestBindingCatalog bindings, ProcessValue<TResult> intervention)
        {
            this.builder = builder;
            this.scope = scope;
            this.bindings = bindings;
            this.intervention = intervention;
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
            var forward = Prepare(id, protocol, input, onRefused, receipt.RequireOutput());
            corrections.Add((exit, next) =>
            {
                var undo = new ExecutionNodeId($"{scope.Value}/exit/{exit.Value}/compensate/{id.Value}");
                Emit(builder, undo, compensate, receipt.Value, next, NodeFor(scope, "intervention"));
                return undo;
            });
            return forward;
        }

        /// <summary>Close the scope with an unpaired final request.</summary>
        public Action<ExecutionNodeId> Effect<TRequest, TForward>(ExecutionNodeId id,
            RequestProtocol<TRequest, TForward> protocol, ProcessValue<TRequest> input, ProcessValue<TResult> onRefused)
            where TForward : notnull
        {
            Validate(protocol);
            return Prepare(id, protocol, input, onRefused, null);
        }

        Action<ExecutionNodeId> Prepare<TRequest, TForward>(ExecutionNodeId id,
            RequestProtocol<TRequest, TForward> protocol, ProcessValue<TRequest> input, ProcessValue<TResult> onRefused,
            ProcessOutputBinding? receipt) where TForward : notnull
        {
            var refused = NodeFor(id, "refused");
            builder.Fail(refused, onRefused);
            var failure = Recover(refused);
            return next => Emit(builder, id, protocol, input, next, failure, receipt);
        }

        /// <summary>Build a reverse path to this exit preserving its domain result. A refused
        /// correction stops before earlier dependencies are released.</summary>
        public ExecutionNodeId Recover(ExecutionNodeId exit) => Reverse(corrections, exit, exit);

        /// <summary>Capture the actual receipt boundary while constructing the plan.</summary>
        public void BeginNested(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            nested.Push((name, corrections.Count));
        }

        /// <summary>Leave the child's receipts eligible for parent recovery.</summary>
        public void CompleteNested(string name) => CloseNested(name);

        /// <summary>Detach only the active child's receipts before preparing the next request.</summary>
        public Func<ExecutionNodeId, ExecutionNodeId> CompensateNested(string name)
        {
            int first = CloseNested(name);
            int count = corrections.Count - first;
            var child = corrections.GetRange(first, count);
            corrections.RemoveRange(first, count);
            var exit = new ExecutionNodeId($"{scope.Value}/nested/{name}");
            return next => Reverse(child, exit, next);
        }

        int CloseNested(string name)
        {
            if (!nested.TryPeek(out var child) || child.Name != name)
                throw new InvalidOperationException($"Cannot close inactive compensation scope '{name}'.");
            if (child.Start == corrections.Count)
                throw new InvalidOperationException($"Compensation scope '{name}' owns no receipts.");
            return nested.Pop().Start;
        }

        ExecutionNodeId Reverse(List<Func<ExecutionNodeId, ExecutionNodeId, ExecutionNodeId>> pending,
            ExecutionNodeId exit, ExecutionNodeId next)
        {
            if (pending.Count == 0) return next;
            if (!interventionEmitted)
            {
                builder.Fail(NodeFor(scope, "intervention"), intervention);
                interventionEmitted = true;
            }
            // Prepending in source order makes the latest correction run first.
            foreach (var correct in pending)
                next = correct(exit, next);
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

        static void Emit<T, TOutcomes>(ProcessBuilder<TInput, TResult> builder, ExecutionNodeId id,
            RequestProtocol<T, TOutcomes> protocol, ProcessValue<T> input, ExecutionNodeId success,
            ExecutionNodeId failure, ProcessOutputBinding? receipt = null) where TOutcomes : notnull
        {
            builder.Request(id, protocol.Request, input, [.. protocol.TerminalOutcomes.Select(outcome =>
            {
                var branch = NodeForRequestOutcome(id, outcome.Id);
                var committed = outcome.Definition is RequestResultDefinition;
                var edge = builder.Edge(branch, "next", committed ? success : failure);
                return builder.RequestOutcome(branch, outcome.Id, new(edge, committed ? receipt : null));
            })]);
        }
    }
}
