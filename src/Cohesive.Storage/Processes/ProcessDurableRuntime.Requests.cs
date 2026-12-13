using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;

namespace Cohesive.Storage.Processes;

public sealed partial class ProcessDurableRuntime
{
    /// <summary>Starts or resumes a bounded Request-driven Process using its canonical graph.</summary>
    /// <param name="context">Explicit cancellation and physical observation context.</param>
    /// <param name="plan">Exact compiled definition; the graph alone determines Request order and failure branches.</param>
    /// <param name="start">Original trusted start receipt, unchanged on every resume.</param>
    /// <param name="maximumCycles">Maximum fork-advance, dispatch or reply-consumption cycles in this invocation; positive, defaults to 64.</param>
    /// <returns>The last activation or blocking runtime result, including the current checkpoint and diagnostics. A successful runtime disposition does not imply semantic completion; inspect the checkpoint terminal outcome.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The cycle limit is not positive.</exception>
    /// <exception cref="OperationCanceledException">Caller cancellation was observed; retain original start and operation evidence.</exception>
    /// <remarks>
    /// The local driver admits ready all-join siblings before dispatch. Multiple requests can be outstanding,
    /// but this driver advances one operation at a time under the existing lease and recovery policy.
    /// It consumes only durably admitted replies using original timestamps and stable activation identities.
    /// External waits and unresolved operations return control without inventing a retry.
    /// Physical store exceptions may propagate; callers must preserve exact evidence for reconciliation.
    /// </remarks>
    public async Task<ProcessDurableActivationResult> RunRequestsAsync(
        OperationContext context, CompiledProcessPlan plan, ProcessStartReceipt start, int maximumCycles = 64)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCycles);
        var initialized = await InitializeAsync(context, plan, start).ConfigureAwait(false);
        if (!Confirmed(initialized.Disposition))
            return new(initialized.Disposition, initialized.Snapshot, diagnostics: initialized.Diagnostics);
        var continuation = start.Request.InitialContinuation;
        var activationContext = new ProcessActivationContext(start.Request.Context.Authorization.AuthorityScope,
            new(continuation.ProcessInstanceId.Value), new(InteractionDurabilityDemand.Durable,
                InteractionVisibilityDemand.AfterOriginCommit), plan.Document.Metadata.Provenance);
        var result = await ActivateAsync(context, plan, continuation,
            Activation("start", ProcessActivationCause.Start, start.AcceptedAtUtc)).ConfigureAwait(false);
        for (var cycle = 0; cycle < maximumCycles && Confirmed(result.Disposition); cycle++)
        {
            context.ThrowIfCancellationRequested();
            var snapshot = result.Snapshot!;
            var checkpoint = snapshot.Checkpoint;
            if (checkpoint.Continuation.Terminal.Kind != ExecutionTerminalOutcomeKind.None)
                return result;
            // Only all-joins obligate every branch. A race or quorum requires a host
            // that owns the disposition of outstanding losers.
            if (checkpoint.Continuation.Forks.Any(f => !f.Resolved &&
                plan.GetNode(f.Join) is JoinProcessNode { Policy.Mode: not ProcessJoinMode.All }))
                return Blocked(snapshot, "A partial join requires a driver that handles unselected branches.");
            if (checkpoint.Continuation.Tokens.Any(t => t.ForkMembership != null &&
                t.Disposition == ExecutionTokenDisposition.Ready))
            {
                result = await AdvanceAsync(context, plan, continuation, activationContext, maximumActivations: 1).ConfigureAwait(false);
                continue;
            }
            // Child completion can race withdrawal. Close only from the retained
            // child acknowledgement, never by re-entering a superseded normal wait.
            var closures = ReadyClosures(checkpoint);
            if (!closures.IsEmpty)
            {
                result = await ActivateAsync(context, plan, continuation,
                    new ProcessActivation(new($"closures/{checkpoint.Continuation.CompletedActivationCount + 1}"),
                        ProcessActivationCause.Control, closures.Max(c => c.ObservedAtUtc),
                        activationContext, [], null, [], closures)).ConfigureAwait(false);
                continue;
            }
            var replies = checkpoint.Inbox.Where(entry => entry.Receipt is null)
                .OrderBy(entry => entry.AdmittedAtUtc).ThenBy(entry => entry.EmissionId.Value, StringComparer.Ordinal).ToArray();
            if (replies.Any(entry => entry.Input.Envelope is not ReplyEnvelope))
                return Blocked(snapshot, "Request execution requires an inbox of terminal replies.");
            if (replies.Length != 0)
            {
                var reply = replies[0];
                result = await ActivateAsync(context, plan, continuation,
                    Activation("reply/" + reply.EmissionId.Value, ProcessActivationCause.Interaction,
                        reply.AdmittedAtUtc, [reply.Input])).ConfigureAwait(false);
                continue;
            }
            var pending = checkpoint.DurableOperations
                .Where(operation => operation.Status != DurableOperationStatus.Dispositioned &&
                    (checkpoint.Control.Mode != ProcessControlMode.Cancelling ||
                        checkpoint.IsCancellationProtocolOperation(operation.OperationId)))
                .MinBy(operation => operation.OperationId.Value, StringComparer.Ordinal);
            if (pending is null)
                return Blocked(snapshot, checkpoint.Control.Mode == ProcessControlMode.Cancelling
                    ? $"Cancellation is waiting for settlement ({checkpoint.Continuation.CancellationFinalization?.Phase}). No eligible operation is ready."
                    : "Request execution requires an outstanding operation. External waits need another driver.");
            var advanced = await AdvanceOperationAsync(context, plan, continuation.ProcessInstanceId, pending.OperationId).ConfigureAwait(false);
            if (!Confirmed(advanced.Disposition))
                return new(advanced.Disposition, advanced.Snapshot, diagnostics: advanced.Diagnostics);
            if (advanced.Operation?.Status != DurableOperationStatus.Dispositioned)
                return Blocked(advanced.Snapshot!, "The original operation requires recovery: " + advanced.Operation?.Status);
            result = new(advanced.Disposition, advanced.Snapshot);
        }
        return Confirmed(result.Disposition) && result.Snapshot?.Checkpoint.Continuation.Terminal.Kind == ExecutionTerminalOutcomeKind.None
            ? Blocked(result.Snapshot!, "The bounded Request cycle budget was exhausted; resume the same start receipt.")
            : result;

        static ImmutableArray<ProcessChildCancellationClosure> ReadyClosures(ProcessDurableCheckpoint checkpoint)
        {
            if (checkpoint.Continuation.CancellationFinalization?.Phase !=
                ProcessCancellationFinalizationPhase.WaitingForPropagatedChildren)
                return [];

            // Preserve canonical intent order even when acknowledgements arrived out of order.
            var settled = checkpoint.DurableOperations.Where(op => op.Status == DurableOperationStatus.Dispositioned)
                .ToDictionary(op => op.OperationId);
            var ready = ImmutableArray.CreateBuilder<ProcessChildCancellationClosure>();
            foreach (var intent in ProcessChildCancellationIntents.Project(checkpoint.Continuation))
            {
                if (settled.TryGetValue(intent.RequestEmission, out var operation))
                    ready.Add(intent.ObserveClosure(operation, checkpoint.Control.UpdatedAtUtc));
            }
            return ready.ToImmutable();
        }

        ProcessActivation Activation(string id, ProcessActivationCause cause, DateTimeOffset observedAtUtc,
            ImmutableArray<ProcessActivationInput> inputs = default) => new(new(id), cause, observedAtUtc,
                activationContext, inputs);
    }

    static bool Confirmed(ProcessDurableRuntimeDisposition disposition) =>
        disposition is ProcessDurableRuntimeDisposition.Applied or ProcessDurableRuntimeDisposition.Replayed;

    static ProcessDurableActivationResult Blocked(ProcessDurableStoreSnapshot snapshot, string message) =>
        new(ProcessDurableRuntimeDisposition.Unsupported, snapshot,
            diagnostics: [new(ProcessDurableRuntimeDiagnosticCodes.OperationRecoveryRequired, Cohesive.Model.DiagnosticSeverity.Error, message)]);
}
