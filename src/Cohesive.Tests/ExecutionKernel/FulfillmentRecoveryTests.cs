using Cohesive.Execution;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;
using Cohesive.Storage.Processes;
using Microsoft.DurableTask.Client;
using static Cohesive.Tests.ExecutionKernel.DurableTaskSequentialProcessInterpreterTests;
using static Cohesive.Tests.ExecutionKernel.ProcessCancellationCompensationTests;
using static Cohesive.Tests.ExecutionKernel.ProcessCompensationInspectionTests;

namespace Cohesive.Tests.ExecutionKernel;

[Collection(nameof(DurableTaskSequentialProcessInterpreterTests))]
public sealed class FulfillmentRecoveryTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public enum Incident { NoCarrier, ReversalDenied, Withdraw }

    // Expected business calls are specified independently of the generated recovery graph.
    static string[] Expected(Incident incident) => incident switch
    {
        Incident.NoCarrier => ["reserve", "authorize", "book", "revoke(payment)", "release(stock)"],
        Incident.ReversalDenied => ["reserve", "authorize", "book", "revoke(payment)"],
        Incident.Withdraw => ["reserve", "authorize", "revoke(payment)", "release(stock)"],
        _ => throw new ArgumentOutOfRangeException(nameof(incident))
    };

    static void Check(Incident incident, DurableTaskSequentialProcessStart start,
        ProcessCompensationEvidence report, IReadOnlyList<RequestEnvelope> requests)
    {
        Assert.Equal(Expected(incident), requests.Select(r =>
            RecordShippingCall(r.Contract.Definition.DefinitionId.Value, r.Payload)));
        Assert.Equal(start.Receipt.Request.Definition, report.Definition);
        Assert.Equal(start.Receipt.Request.InitialContinuation, report.Continuation);
        Assert.True(report.HasScopedRequests);
        var cancelled = incident == Incident.Withdraw;
        var denied = incident == Incident.ReversalDenied;
        Assert.Equal(cancelled ? ExecutionTerminalOutcomeKind.Cancelled : ExecutionTerminalOutcomeKind.Failed, report.Terminal);
        Assert.Equal(cancelled ? ProcessCancellationFinalizationPhase.Acknowledged : null, report.Cancellation);
        Assert.Equal(denied, report.RequiresIntervention);
        Assert.Equal(cancelled ? 2 : 3, report.Effects.Length);
        if (!cancelled)
        {
            var booking = Effect(report, "book");
            Assert.Equal(ProcessReceiptStatus.Refused, booking.Forward.Status);
            Assert.Null(booking.Correction);
        }
        var payment = Effect(report, "authorize");
        Assert.Equal("payment", payment.NestedScope);
        Assert.NotNull(payment.Correction);
        Assert.Equal("revoke", payment.Correction.Contract.Definition.DefinitionId.Value);
        Assert.Equal(denied ? ProcessCorrectionStatus.InterventionRequired : ProcessCorrectionStatus.Compensated, payment.Status);
        var stock = Effect(report, "reserve");
        Assert.Equal(denied ? ProcessCorrectionStatus.NotEligible : ProcessCorrectionStatus.Compensated, stock.Status);
        if (denied)
            Assert.Null(stock.Correction);
        else
        {
            Assert.NotNull(stock.Correction);
            Assert.Equal("release", stock.Correction.Contract.Definition.DefinitionId.Value);
        }
        foreach (var effect in report.Effects.Where(e => e.Correction != null))
        {
            Assert.Equal(ProcessReceiptStatus.Confirmed, effect.Forward.Status);
            Assert.Equal(cancelled ? ProcessCompensationTrigger.Cancellation : ProcessCompensationTrigger.Refusal, effect.Trigger);
            Assert.Equal(effect.CorrectionContract, effect.Correction!.Contract);
        }

        var occurrences = report.Effects.SelectMany(e => new[] { e.Forward, e.Correction }).OfType<ProcessScopedRequestEvidence>().ToArray();
        Assert.Equal(requests.Count, occurrences.Length);
        Assert.Distinct(occurrences.Select(o => o.Reply));
        foreach (var request in requests)
        {
            var origin = Assert.IsType<ProcessInteractionOrigin>(request.Context.Origin);
            Assert.Equal(start.ActivationContext.Provenance, request.Context.Provenance);
            Assert.Equal(report.Definition, origin.Definition);
            Assert.Equal(report.Continuation, origin.Continuation);
            var row = Assert.Single(occurrences, r => r.Emission == request.Context.EmissionId);
            Assert.Equal(origin.Node, row.Node);
            Assert.Equal(request.Contract, row.Contract);
            Assert.NotNull(row.Reply);
            var name = request.Contract.Definition.DefinitionId.Value;
            var refused = name == "book" || (denied && name == "revoke");
            Assert.Equal(refused ? ProcessReceiptStatus.Refused : ProcessReceiptStatus.Confirmed, row.Status);
            Assert.Equal(new RequestTerminalOutcomeId(refused ? "refused" : "committed"), row.Outcome);
        }
    }

    static RequestTerminalOutcome Decide(Incident incident, string name) =>
        name == "book" || (name == "revoke" && incident == Incident.ReversalDenied)
            ? new RequestFailureOutcome(new("refused"), StringValue("denied"))
            : new RequestResultOutcome(new("committed"), StringValue(name switch
            {
                "reserve" => "stock", "authorize" => "payment", _ => "done"
            }));

    [Theory]
    [InlineData(Incident.NoCarrier)]
    [InlineData(Incident.ReversalDenied)]
    [InlineData(Incident.Withdraw)]
    public void Reference(Incident incident)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var state = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var step = ProcessReferenceInterpreter.Activate(plan, state,
            Activation(state, ProcessActivationCause.Start, start), RejectingHost.Instance);
        List<RequestEnvelope> requests = [];
        foreach (var _ in Expected(incident))
        {
            var request = Assert.IsType<RequestEnvelope>(Assert.Single(step.Emissions));
            requests.Add(request);
            var name = request.Contract.Definition.DefinitionId.Value;
            if (name == "authorize" && incident == Incident.Withdraw)
            {
                step = Cancel(plan, step.State, start, "cancel-shipping");
                Assert.Empty(step.Emissions);
                Assert.Equal(ProcessCancellationFinalizationPhase.Compensating, step.State.CancellationFinalization?.Phase);
            }
            Assert.Equal(ExecutionTerminalOutcomeKind.None, step.State.Terminal.Kind);
            var reply = Reply(plan, bindings, request, Decide(incident, name), requests.Count);
            step = ProcessReferenceInterpreter.Activate(plan, step.State,
                Activation(step.State, ProcessActivationCause.Interaction, start, inputs: [reply]), RejectingHost.Instance);
        }
        Assert.Empty(step.Emissions);
        Check(incident, start, plan.InspectCompensation(step.State), requests);
    }

    // The provider survives worker loss. Retain actual requests and results under the
    // caller's deduplication key so a second physical call cannot reapply an effect.
    sealed class Provider(CompiledProcessPlan plan, Incident incident, bool loseReversalReply = false)
        : IDurableOperationAdapter
    {
        readonly Dictionary<DurableOperationDeduplicationKey, RequestTerminalOutcome> ledger = [];
        public bool CanConfirm { get; init; } = true;
        public List<RequestEnvelope> Requests { get; } = [];
        public List<DurableOperationInvocation> Deliveries { get; } = [];
        public TaskCompletionSource? Authorizing { get; init; }
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication, DurableOperationReconciliationCapability.Supported,
            [.. plan.Definition.Nodes.OfType<RequestProcessNode>().Select(n => n.Contract).Distinct()]);

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(OperationContext context,
            DurableOperationInvocation invocation)
        {
            Deliveries.Add(invocation);
            var request = invocation.Request;
            var name = request.Contract.Definition.DefinitionId.Value;
            if (name == "authorize" && Authorizing != null)
            {
                Authorizing.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45));
            }
            if (!ledger.TryGetValue(invocation.DeduplicationKey, out var entry))
            {
                entry = Decide(incident, name);
                ledger.Add(invocation.DeduplicationKey, entry);
                Requests.Add(request);
                if (loseReversalReply && name == "revoke")
                    return new DurableOperationFailureObservation(new(DurableOperationFailurePhase.InCall,
                        DurableOperationEffectEvidence.Ambiguous, DurableOperationFailureDisposition.Retryable, "lost-reply"));
            }
            return new DurableOperationOutcomeObservation(entry);
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request) =>
            ValueTask.FromResult<DurableOperationReconciliationObservation>(
                CanConfirm
                    ? new DurableOperationReconciledOutcome(ledger[request.DeduplicationKey])
                    : new DurableOperationUnresolved());
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_FulfillmentRecoveryAfterLostReversalReply()
    {
        var (plan, bindings) = CancellableShippingPlan();
        foreach (var incident in Enum.GetValues<Incident>())
        {
            var provider = new Provider(plan, incident, loseReversalReply: true)
            {
                Authorizing = incident == Incident.Withdraw ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null
            };
            var (start, completed, report) = await RunScheduledShipping(plan, bindings, provider,
                provider.Authorizing is { } gate ? (gate.Task, provider.Resume) : null);
            Assert.Equal(incident == Incident.Withdraw ? OrchestrationRuntimeStatus.Completed : OrchestrationRuntimeStatus.Failed,
                completed.RuntimeStatus);
            Check(incident, start, report, provider.Requests);
            Assert.Equal(1, Effect(report, "authorize").Correction!.Reconciliations);
            Assert.Equal(provider.Requests.Count, provider.Deliveries.Count);
        }
    }

    [Theory]
    [InlineData(Incident.NoCarrier)]
    [InlineData(Incident.ReversalDenied)]
    [InlineData(Incident.Withdraw)]
    public async Task NativeRestartAtEveryCommit(Incident incident)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var start = Start(plan, "order");
        int count = 0;
        HashSet<string> beforeDelivery = [];
        HashSet<string> duplicated = [];
        var expected = await Run(null);
        Assert.True(count > 0);
        output.WriteLine($"{incident} covers {count} aggregate commits before and after persistence.");
        foreach (var phase in Enum.GetValues<ProcessStoreCrashPhase>())
        {
            for (var i = 1; i <= count; i++)
            {
                var crash = ProcessStoreCrashScript.Once(ProcessStoreMutationKind.AggregateCommit, phase, i);
                output.WriteLine($"Commit {i} of {count}, {phase}");
                var actual = await Run(crash);
                Assert.Single(crash.Crashes);
                Assert.Equal(expected.Effects.ToArray(), actual.Effects.ToArray());
            }
        }
        Assert.Contains("authorize", beforeDelivery);
        Assert.Contains("revoke", beforeDelivery);
        Assert.Contains("authorize", duplicated);
        Assert.Contains("revoke", duplicated);

        async Task<ProcessCompensationEvidence> Run(ProcessStoreCrashScript? script)
        {
            var provider = new Provider(plan, incident);
            bool armed = incident != Incident.Withdraw;
            var store = new InMemoryProcessDurableStore(c =>
            {
                if (!armed) return false;
                if (script != null) return script.ShouldCrash(c);
                if (c.MutationKind == ProcessStoreMutationKind.AggregateCommit && c.Phase == ProcessStoreCrashPhase.BeforeAtomicCommit)
                    count++;
                return false;
            });
            var context = OperationContext.Create(timeProvider: new Clock(start.Receipt.AcceptedAtUtc));
            var worker = Worker(store, bindings, provider, "shipping");
            var instance = start.Receipt.Request.InitialContinuation.ProcessInstanceId;
            if (incident == Incident.Withdraw)
            {
                // Other cases cover the common prefix. Here inject from the cancellation
                // command onwards, while authorization is still outstanding.
                var waiting = await worker.RunRequestsAsync(context, plan, start.Receipt, maximumCycles: 2);
                var before = waiting.Snapshot!.Checkpoint;
                Assert.Equal("authorize", Assert.Single(before.Continuation.OutstandingRequests).Contract.Definition.DefinitionId.Value);
                var command = Withdraw(start, ProcessControlTestFixture.Create().Expectation(before.Control), context.UtcNow);
                armed = true;
                var accepted = await worker.CancelAsync(context, plan, command, start.ActivationContext);
                if (accepted.Disposition == ProcessDurableRuntimeDisposition.CommitOutcomeUnknown)
                {
                    Restart();
                    accepted = await worker.CancelAsync(context, plan, command, start.ActivationContext);
                }
                Assert.Equal(ProcessControlMode.Cancelling, accepted.Snapshot!.Checkpoint.Control.Mode);
            }

            var result = await worker.RunRequestsAsync(context, plan, start.Receipt);
            if (result.Disposition == ProcessDurableRuntimeDisposition.CommitOutcomeUnknown)
            {
                var interrupted = (await store.LoadAsync(context, instance))!.Checkpoint;
                foreach (var op in interrupted.DurableOperations)
                    if (op.Status == DurableOperationStatus.Dispatched &&
                        !provider.Deliveries.Any(d => d.Request.Context.EmissionId == op.OperationId))
                        beforeDelivery.Add(op.Request.Contract.Definition.DefinitionId.Value);

                if (incident == Incident.Withdraw)
                {
                    if (interrupted.Control.Mode == ProcessControlMode.Cancelled)
                        Check(incident, start, interrupted.InspectCompensation(plan), provider.Requests);
                    else
                        Assert.Equal(ProcessControlMode.Cancelling, interrupted.Control.Mode);
                }
                Restart();
                result = await worker.RunRequestsAsync(context, plan, start.Receipt);
            }
            Assert.True(result.Disposition is ProcessDurableRuntimeDisposition.Applied or ProcessDurableRuntimeDisposition.Replayed,
                $"{result.Disposition} {string.Join(", ", result.Diagnostics)}");
            var final = (await store.LoadAsync(context, instance))!.Checkpoint;
            if (incident == Incident.Withdraw)
                Assert.Equal(ProcessControlMode.Cancelled, final.Control.Mode);
            var report = final.InspectCompensation(plan);
            Check(incident, start, report, provider.Requests);
            foreach (var group in provider.Deliveries.GroupBy(d => d.Request.Context.EmissionId).Where(g => g.Count() > 1))
            {
                Assert.Single(group.Select(d => d.DeduplicationKey).Distinct());
                Assert.Single(group.Select(d => d.AttemptId).Distinct());
                Assert.Single(group.Select(d => d.Fence).Distinct());
                Assert.Single(group.Select(d => d.Request).Distinct());
                duplicated.Add(group.First().Request.Contract.Definition.DefinitionId.Value);
            }
            return report;

            void Restart()
            {
                Assert.Single(script!.Crashes);
                // Resume with the same claimant while its operation lease is live.
                worker = Worker(store, bindings, provider, "shipping");
            }
        }
    }

    // A lost store acknowledgement leaves the dispatch durable. A different worker
    // must honor the live claim, then reconcile the expired attempt before continuing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakeoverAfterReversalCommit(bool providerCanConfirm)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var provider = new Provider(plan, Incident.NoCarrier) { CanConfirm = providerCanConfirm };
        var crash = ProcessStoreCrashScript.Once(ProcessStoreMutationKind.AggregateCommit,
            ProcessStoreCrashPhase.BeforeAtomicCommit);
        var store = new InMemoryProcessDurableStore(c =>
            provider.Requests.LastOrDefault()?.Contract.Definition.DefinitionId.Value == "revoke" && crash.ShouldCrash(c));
        var context = OperationContext.Create(timeProvider: new Clock(start.Receipt.AcceptedAtUtc));
        var original = Worker(store, bindings, provider, "original");
        var interrupted = await original.RunRequestsAsync(context, plan, start.Receipt);
        Assert.Single(crash.Crashes);
        Assert.Equal(ProcessDurableRuntimeDisposition.CommitOutcomeUnknown, interrupted.Disposition);
        var replacement = Worker(store, bindings, provider, "replacement");
        var held = await replacement.RunRequestsAsync(context, plan, start.Receipt);
        Assert.Equal(ProcessDurableRuntimeDisposition.LeaseHeld, held.Disposition);
        var before = Effect(held.Snapshot!.Checkpoint.InspectCompensation(plan), "authorize");
        Assert.Equal(ProcessCorrectionStatus.Compensating, before.Status);
        Assert.Equal(DurableOperationStatus.Dispatched, before.Correction!.Operation);

        context = OperationContext.Create(timeProvider: new Clock(context.UtcNow.AddMinutes(2)));
        var expired = await replacement.RunRequestsAsync(context, plan, start.Receipt);
        var pending = expired.Snapshot!.Checkpoint.InspectCompensation(plan);
        var unresolved = Effect(pending, "authorize");
        Assert.Equal(ExecutionTerminalOutcomeKind.None, pending.Terminal);
        Assert.Equal(ProcessCorrectionStatus.Unresolved, unresolved.Status);
        Assert.Equal(DurableOperationStatus.ReconciliationRequired, unresolved.Correction!.Operation);
        Assert.Equal(before.Correction.Emission, unresolved.Correction.Emission);
        Assert.Null(Effect(pending, "reserve").Correction);

        var recovered = await replacement.RunRequestsAsync(context, plan, start.Receipt);
        var report = recovered.Snapshot!.Checkpoint.InspectCompensation(plan);
        var reversal = Effect(report, "authorize").Correction!;
        Assert.Equal(before.Correction.Emission, reversal.Emission);
        Assert.Equal(1, reversal.Reconciliations);
        Assert.Equal(provider.Requests.Count, provider.Deliveries.Count);
        if (providerCanConfirm)
        {
            Check(Incident.NoCarrier, start, report, provider.Requests);
            return;
        }
        Assert.True(report.RequiresIntervention);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, report.Terminal);
        Assert.Equal(DurableOperationStatus.EscalationRequired, reversal.Operation);
        Assert.Null(reversal.Reply);
        Assert.Null(Effect(report, "reserve").Correction);
        Assert.Equal("revoke", provider.Requests.Last().Contract.Definition.DefinitionId.Value);
    }

    static ProcessDurableRuntime Worker(InMemoryProcessDurableStore store, DurableRequestBindingCatalog bindings,
        Provider provider, string id) => new(store, RejectingHost.Instance,
            new(id, TimeSpan.FromMinutes(1), maxAmbiguousStoreMutationAttempts: 1), bindings,
            operationAdapterResolver: new DurableOperationAdapterCatalog([provider]));

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
