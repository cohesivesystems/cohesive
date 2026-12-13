using Cohesive.Execution;
using Cohesive.Processes.IR;
using static Cohesive.Processes.Authoring.ProcessAuthoringIdentities;

namespace Cohesive.Processes.Authoring;

/// <summary>Business disposition of a sequential saga. Only Completed is a successful Process return.</summary>
public enum SagaOutcome
{
    /// <summary>The final request committed.</summary>
    Completed = 1,
    /// <summary>The first request was refused without a committed effect.</summary>
    Rejected,
    /// <summary>A subsequent request was refused and all committed effects were corrected.</summary>
    Compensated,
    /// <summary>A correction was refused. Earlier dependencies remain in place for intervention.</summary>
    InterventionRequired
}

/// <summary>Authors a finite sequence of durable requests with receipt-driven reverse compensation.</summary>
/// <remarks>
/// Each forward request consumes the process input. A result attests commitment and its exact payload
/// becomes the corrective request's input. A failure attests no effect. Ambiguity must be reconciled
/// by the durable request binding before a branch can run. No distributed isolation is implied.
/// </remarks>
public sealed class SequentialSaga<TInput>
{
    readonly ProcessAuthoringMetadata metadata;
    readonly DurableRequestBindingCatalog bindings;
    readonly List<Step> steps = [];

    sealed record Step(ExecutionNodeId Id, ExecutionNodeId Undo,
        Action<ProcessBuilder<TInput, SagaOutcome>, ExecutionNodeId, ExecutionNodeId, ExecutionNodeId> Lower);

    static readonly ExecutionNodeId Completed = new("saga/completed");
    static readonly ExecutionNodeId Rejected = new("saga/rejected");
    static readonly ExecutionNodeId Compensated = new("saga/compensated");
    static readonly ExecutionNodeId Intervention = new("saga/intervention");

    /// <summary>Require stable attempts and check the same binding catalog used at execution.</summary>
    public SequentialSaga(ProcessAuthoringMetadata metadata, DurableRequestBindingCatalog bindings)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(bindings);
        if (metadata.EntryId != null || metadata.AtomicIsolation != null ||
            metadata.RecoveryPolicy != ProcessRecoveryPolicy.ContinueAttempt)
            throw new ArgumentException("A saga derives its entry, continues the original attempt and cannot hold an atomic scope.", nameof(metadata));
        this.metadata = metadata;
        this.bindings = bindings;
    }

    /// <summary>Register one effect and its exact corrective request. Only a committed result supplies a receipt.</summary>
    public SequentialSaga<TInput> Then<TForward, TReceipt, TUndo>(
        ExecutionNodeId id, RequestProtocol<TInput, TForward> forward, RequestProtocol<TReceipt, TUndo> compensate)
        where TForward : notnull where TUndo : notnull
    {
        RequireAvailable(id);
        var result = Validate(forward);
        Validate(compensate);
        if (result.PayloadType != typeof(TReceipt) || result.Schema.Contract != compensate.InputContract)
            throw new ArgumentException($"Compensation for '{id}' must consume its committed receipt.", nameof(compensate));
        var undo = NodeFor(id, "compensate");

        steps.Add(new(id, undo, (builder, next, refused, corrected) =>
        {
            var receipt = builder.Output<TReceipt>(BindingFor(id, "receipt"), result.Schema.Contract);
            Emit(builder, id, forward, builder.Input.Value, next, refused, receipt.RequireOutput());
            Emit(builder, undo, compensate, receipt.Value, corrected, Intervention);
        }));
        return this;
    }

    /// <summary>Close the scope with a final request. Its refusal triggers recovery of earlier commits.</summary>
    public Process<TInput, SagaOutcome> CompleteWith<TFinal>(ExecutionNodeId id, RequestProtocol<TInput, TFinal> final)
        where TFinal : notnull
    {
        RequireAvailable(id);
        Validate(final);
        if (steps.Count == 0)
            throw new InvalidOperationException("A saga requires at least one compensable request.");
        return ProcessAuthoring.Create<TInput, SagaOutcome>(metadata, builder =>
        {
            builder.UseDerivedEntry(steps[0].Id);
            // Every refusal joins the same reverse chain at its last confirmed predecessor.
            // Its receipt dominates that correction, even after a durable cut.
            for (int i = 0; i < steps.Count; i++)
            {
                var next = i + 1 < steps.Count ? steps[i + 1].Id : id;
                steps[i].Lower(builder, next, i == 0 ? Rejected : steps[i - 1].Undo,
                    i == 0 ? Compensated : steps[i - 1].Undo);
            }
            Emit(builder, id, final, builder.Input.Value, Completed, steps[^1].Undo);
            builder.Return(Completed, builder.Constant(SagaOutcome.Completed));
            builder.Fail(Rejected, builder.Constant(SagaOutcome.Rejected));
            builder.Fail(Compensated, builder.Constant(SagaOutcome.Compensated));
            builder.Fail(Intervention, builder.Constant(SagaOutcome.InterventionRequired));
        });
    }

    void RequireAvailable(ExecutionNodeId id)
    {
        if (string.IsNullOrWhiteSpace(id.Value) || id == Completed || id == Rejected || id == Compensated ||
            id == Intervention || steps.Any(step => step.Id == id || step.Undo == id || step.Id == NodeFor(id, "compensate")))
            throw new ArgumentException($"Invalid, reserved or duplicate saga step '{id}'.", nameof(id));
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
            throw new ArgumentException("A saga request needs one committed result and only definitive refusals.");
        return outcomes.Single(o => o.Definition is RequestResultDefinition);
    }

    static void Emit<T, TOutcomes>(ProcessBuilder<TInput, SagaOutcome> builder, ExecutionNodeId id,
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
