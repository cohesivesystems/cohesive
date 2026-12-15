using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;

namespace Cohesive.Processes.Execution;

/// <summary>Process knowledge of a particular request, independent of provider dispatch status.</summary>
public enum ProcessReceiptStatus
{
    /// <summary>Emitted, awaiting an admitted reply.</summary>
    Pending,
    /// <summary>Evidence is inconclusive or resolution requires intervention.</summary>
    Unresolved,
    /// <summary>The process consumed the successful result.</summary>
    Confirmed,
    /// <summary>The process consumed a definitive refusal.</summary>
    Refused
}

/// <summary>Recovery progress of one forward occurrence.</summary>
public enum ProcessCorrectionStatus
{
    /// <summary>No receipt, no correction, or the scope is no longer active.</summary>
    NotEligible,
    /// <summary>Confirmed and still protected. Dependencies may prevent immediate dispatch.</summary>
    Eligible,
    /// <summary>The corrective request was emitted.</summary>
    Compensating,
    /// <summary>The corrective acknowledgement is inconclusive.</summary>
    Unresolved,
    /// <summary>The exact corrective result was consumed.</summary>
    Compensated,
    /// <summary>The corrective request was definitively refused.</summary>
    InterventionRequired
}

/// <summary>Payload-free request evidence. Physical operation evidence is optional.</summary>
/// <param name="Node">Canonical request node.</param>
/// <param name="Contract">Exact provider protocol.</param>
/// <param name="Emission">Logical occurrence identity retained across retries.</param>
/// <param name="Reply">Winning input identity, when consumed.</param>
/// <param name="Outcome">Winning protocol outcome, when consumed.</param>
/// <param name="Status">What the process can establish about this request.</param>
/// <param name="Operation">Durable operation status when supplied by the worker.</param>
/// <param name="Reconciliations">Recorded reconciliation attempts, or null without a ledger.</param>
public sealed record ProcessScopedRequestEvidence(
    ExecutionNodeId Node, RequestContractReference Contract, EmissionId Emission,
    EmissionId? Reply, RequestTerminalOutcomeId? Outcome, ProcessReceiptStatus Status,
    DurableOperationStatus? Operation, int? Reconciliations);

/// <summary>A scoped effect and the correction, if any, that actually consumed its receipt.</summary>
/// <param name="Scope">Owning root scope.</param>
/// <param name="NestedScope">Innermost declaring child, if any.</param>
/// <param name="Forward">Forward occurrence.</param>
/// <param name="CorrectionContract">Protocol of the planned correction, if the graph contains one.</param>
/// <param name="Correction">Issued correction, never inferred from eligibility alone.</param>
/// <param name="Trigger">Cause of this correction when issued. None before issuance.</param>
/// <param name="Status">Recovery progress for this occurrence.</param>
public sealed record ProcessCompensationEffect(
    ExecutionNodeId Scope, string? NestedScope, ProcessScopedRequestEvidence Forward,
    RequestContractReference? CorrectionContract, ProcessScopedRequestEvidence? Correction,
    ProcessCompensationTrigger Trigger, ProcessCorrectionStatus Status);

/// <summary>Recovery and business termination are separate. A failed shipment can have
/// fully compensated effects, and a successful replacement can have a compensated child.</summary>
/// <param name="Definition">Exact compiled revision and fingerprint.</param>
/// <param name="Continuation">Instance and attempt to which the evidence belongs.</param>
/// <param name="Terminal">Business terminal kind, or None while running.</param>
/// <param name="Cancellation">Retained cancellation phase, if cancellation was requested.</param>
/// <param name="HasScopedRequests">Whether this revision declares scoped provenance, even before execution.</param>
/// <param name="Effects">Issued scoped requests in stable node order. No payloads or terminal values.</param>
public sealed record ProcessCompensationEvidence(
    ExecutionDefinitionReference Definition, ProcessContinuationIdentity Continuation,
    ExecutionTerminalOutcomeKind Terminal, ProcessCancellationFinalizationPhase? Cancellation,
    bool HasScopedRequests, ImmutableArray<ProcessCompensationEffect> Effects)
{
    /// <summary>True when a provider refused a correction or the ledger requires escalation.</summary>
    public bool RequiresIntervention => Effects.Any(effect =>
        effect.Status == ProcessCorrectionStatus.InterventionRequired ||
        effect.Forward.Operation == DurableOperationStatus.EscalationRequired ||
        effect.Correction?.Operation == DurableOperationStatus.EscalationRequired);
}

/// <summary>Read-only projection shared by the interpreter, durable checkpoint and scheduler.</summary>
public static class ProcessCompensationInspection
{
    /// <summary>Inspect a validated continuation without running the plan, querying providers
    /// or reading domain values. Older plans without scoped provenance yield no effects.</summary>
    /// <param name="plan">Exact compiled plan for this attempt.</param>
    /// <param name="state">Retained process state including settled waits and admitted replies.</param>
    /// <param name="operations">Optional durable ledger for this attempt.</param>
    /// <returns>One row per emitted scoped effect and its actual recovery progress.</returns>
    /// <exception cref="ArgumentException">Inconsistent continuation, ambiguous occurrence or foreign ledger.</exception>
    public static ProcessCompensationEvidence InspectCompensation(this CompiledProcessPlan plan,
        ProcessContinuationState state, IEnumerable<DurableOperationState>? operations = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(state);
        var validation = ProcessContinuationValidator.Validate(plan, state);
        if (!validation.IsValid)
            throw new ArgumentException($"Invalid compensation continuation: {validation.Diagnostics[0].Code}", nameof(state));

        var ledger = IndexOperations(state, operations);
        var winners = state.InputReceipts.Where(r => r.Disposition == ProcessInputAdmissionDisposition.Consumed)
            .ToDictionary(r => r.Emission);
        var forwards = new Dictionary<ExecutionNodeId, (ProcessCompensationSite Site, ProcessScopedRequestEvidence Request)>();
        var corrections = new Dictionary<ExecutionNodeId, (ProcessCompensationTrigger Trigger, ProcessScopedRequestEvidence Request)>();
        if (plan.Compensation is not { } index)
            return new(state.Definition, state.Continuation, state.Terminal.Kind,
                state.CancellationFinalization?.Phase, false, []);
        var eligible = ReachableCorrections(plan, index, state);

        foreach (var wait in state.Waits)
        {
            if (plan.GetNode(wait.Node) is not RequestProcessNode { Compensation: { } site } node) continue;
            var occurrence = Observe(node, wait, ledger, winners);
            // Compensation scopes reject recurrence. Never pair a repeated site by
            // timestamp, protocol name or incidental wait ordering.
            if (site.Corrects is { } effect)
            {
                var trigger = wait.IssuedDuringCancellation ? ProcessCompensationTrigger.Cancellation : site.Trigger;
                if (!corrections.TryAdd(effect, (trigger, occurrence)))
                    throw new ArgumentException("Multiple corrections for one effect.", nameof(state));
            }
            else if (!forwards.TryAdd(node.Id, (site, occurrence)))
                throw new ArgumentException("Multiple occurrences of one scoped effect.", nameof(state));
        }

        var effects = ImmutableArray.CreateBuilder<ProcessCompensationEffect>(forwards.Count);
        foreach (var (site, forward) in forwards.Values.OrderBy(item => item.Request.Node.Value, StringComparer.Ordinal))
        {
            index.Protocols.TryGetValue(forward.Node, out var protocol);
            corrections.Remove(forward.Node, out var undo);
            if (undo.Request != null && forward.Status != ProcessReceiptStatus.Confirmed)
                throw new ArgumentException("Correction without a confirmed receipt.", nameof(state));
            var status = undo.Request?.Status switch
            {
                ProcessReceiptStatus.Confirmed => ProcessCorrectionStatus.Compensated,
                ProcessReceiptStatus.Refused => ProcessCorrectionStatus.InterventionRequired,
                ProcessReceiptStatus.Unresolved => ProcessCorrectionStatus.Unresolved,
                ProcessReceiptStatus.Pending => ProcessCorrectionStatus.Compensating,
                null when forward.Status == ProcessReceiptStatus.Confirmed && eligible.Contains(forward.Node) => ProcessCorrectionStatus.Eligible,
                _ => ProcessCorrectionStatus.NotEligible
            };
            effects.Add(new(site.Scope, site.NestedScope, forward, protocol, undo.Request, undo.Trigger, status));
        }
        if (corrections.Count != 0)
            throw new ArgumentException("Correction without a forward occurrence.", nameof(state));
        return new(state.Definition, state.Continuation, state.Terminal.Kind,
            state.CancellationFinalization?.Phase, true, effects.MoveToImmutable());
    }

    // Eligibility is structural. A receipt can still be protected across a
    // timer or durable cut, but stops being eligible after scope.Complete().
    static HashSet<ExecutionNodeId> ReachableCorrections(CompiledProcessPlan plan,
        ProcessCompensationIndex index, ProcessContinuationState state)
    {
        HashSet<ExecutionNodeId> eligible = [];
        if (state.Terminal.Kind != ExecutionTerminalOutcomeKind.None) return eligible;
        HashSet<ExecutionNodeId> visited = [];
        Stack<ExecutionNodeId> pending = new();
        foreach (var token in state.Tokens)
            if (token.Disposition is ExecutionTokenDisposition.Waiting or ExecutionTokenDisposition.Ready
                or ExecutionTokenDisposition.Active or ExecutionTokenDisposition.Pending)
                pending.Push(token.Node);
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            if (plan.GetNode(id) is RequestProcessNode { Compensation.Corrects: { } effect })
                eligible.Add(effect);
            foreach (var next in index.Successors[id]) pending.Push(next);
        }
        return eligible;
    }

    static Dictionary<EmissionId, DurableOperationState> IndexOperations(ProcessContinuationState state,
        IEnumerable<DurableOperationState>? operations)
    {
        var ledger = new Dictionary<EmissionId, DurableOperationState>();
        foreach (var operation in operations ?? [])
        {
            if (operation?.Request.Context.Origin is not ProcessInteractionOrigin origin ||
                origin.Definition != state.Definition || origin.Continuation != state.Continuation ||
                !ledger.TryAdd(operation.OperationId, operation))
                throw new ArgumentException("Expected unique operations from the same definition and attempt.", nameof(operations));
        }
        return ledger;
    }

    static ProcessScopedRequestEvidence Observe(RequestProcessNode node, ProcessWaitState wait,
        IReadOnlyDictionary<EmissionId, DurableOperationState> ledger,
        IReadOnlyDictionary<EmissionId, ProcessInputReceipt> winners)
    {
        if (wait.ObligationEmission is not { } id)
            throw new ArgumentException("A scoped request needs an emission.", nameof(wait));
        if (ledger.TryGetValue(id, out var operation) &&
            (operation.Request.Context.Origin.Node != node.Id || operation.Request.Contract != node.Contract ||
             operation.Request.ResponseTarget is not ProcessTokenInteractionTarget target ||
             target.WaitRegistrationId != wait.RegistrationId || target.Token != wait.Token))
            throw new ArgumentException("Operation does not match the scoped wait.", nameof(ledger));

        // Dispatch, provider acknowledgement and even a buffered reply are not
        // committed evidence in Process until this exact wait consumes the reply.
        var status = !wait.Active || operation?.Status is DurableOperationStatus.ReconciliationRequired
            or DurableOperationStatus.TerminalOutcomeRequired or DurableOperationStatus.EscalationRequired
            ? ProcessReceiptStatus.Unresolved : ProcessReceiptStatus.Pending;
        RequestTerminalOutcomeId? outcome = null;
        if (wait.WinnerInput is { } winner)
        {
            if (!winners.TryGetValue(winner, out var receipt) || receipt.WaitRegistrationId != wait.RegistrationId ||
                receipt.Input.Envelope is not ReplyEnvelope reply || reply.InReplyTo != id ||
                !node.Outcomes.Any(branch => branch.Id == wait.WinnerClause && branch.Outcome == reply.Outcome.Id))
                throw new ArgumentException("Missing or unrelated winning receipt.", nameof(wait));
            outcome = reply.Outcome.Id;
            status = reply.Outcome switch
            {
                RequestResultOutcome => ProcessReceiptStatus.Confirmed,
                RequestFailureOutcome => ProcessReceiptStatus.Refused,
                _ => throw new ArgumentException("Invalid scoped terminal outcome.", nameof(wait))
            };
        }
        return new(node.Id, node.Contract, id, wait.WinnerInput, outcome, status,
            operation?.Status, operation?.Reconciliations.Length);
    }
}
