using System.Collections.Concurrent;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;
using Cohesive.Storage.Processes;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using static Cohesive.Tests.ExecutionKernel.DurableTaskSequentialProcessInterpreterTests;

namespace Cohesive.Tests.ExecutionKernel;

[Collection(nameof(DurableTaskSequentialProcessInterpreterTests))]
public sealed class ParallelCompensationTests
{
    internal static (CompiledProcessPlan Plan, DurableRequestBindingCatalog Bindings) Shipping(bool cancellable = false)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var authorize = Protocol("authorize");
        var revoke = Protocol("revoke");
        var hold = Protocol("hold");
        var drop = Protocol("drop");
        var book = Protocol("book");
        var unbook = Protocol("unbook");
        var protocols = new[] { reserve, release, authorize, revoke, hold, drop, book, unbook };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var process = cancellable
            ? new CancellableParallelShipping(bindings, reserve, release, authorize, revoke, hold, drop, book, unbook).Definition
            : new ParallelShipping(bindings, reserve, release, authorize, revoke, hold, drop, book, unbook).Definition;
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        return (compiled.Plan!, bindings);
    }

    public enum Scenario
    {
        Success, BookingRefused, PaymentRefused, BothRefused, LostUndo, Unresolved, UndoRefused,
        LostSibling, AmbiguousSibling, Withdraw
    }

    static RequestTerminalOutcome Outcome(string name, Scenario scenario)
    {
        if (name == "book" && scenario is not (Scenario.Success or Scenario.Withdraw) ||
            name == "authorize" && scenario is Scenario.PaymentRefused or Scenario.BothRefused or Scenario.LostSibling or Scenario.AmbiguousSibling ||
            name == "hold" && scenario == Scenario.BothRefused ||
            name == "revoke" && scenario == Scenario.UndoRefused)
            return new RequestFailureOutcome(new("refused"), StringValue("declined"));
        return new RequestResultOutcome(new("committed"), StringValue(name switch
        {
            "reserve" => "stock",
            "authorize" => "payment",
            "hold" => "slot",
            "book" => scenario == Scenario.Withdraw ? "withdraw" : "label",
            _ => "ok"
        }));
    }

    static string Call(RequestEnvelope request) =>
        $"{request.Contract.Definition.DefinitionId.Value}({request.Payload.Value.GetValueOrDefault().String})";

    [Theory]
    [InlineData(Scenario.Withdraw, "withdrawn", "book(order) unbook(withdraw) drop(slot) revoke(payment) release(stock)")]
    [InlineData(Scenario.Success, "shipped", "book(order)")]
    [InlineData(Scenario.BookingRefused, "no carrier", "book(order) drop(slot) revoke(payment) release(stock)")]
    [InlineData(Scenario.PaymentRefused, "declined", "drop(slot) release(stock)")]
    [InlineData(Scenario.BothRefused, "declined", "release(stock)")]
    [InlineData(Scenario.UndoRefused, "review", "book(order) drop(slot) revoke(payment)")]
    public void ReceiptOrderDoesNotChangeDependencies(Scenario scenario, string expected, string suffix)
    {
        var (plan, bindings) = Shipping();
        var start = Start(plan, "order");
        string[] Run(bool reverse)
        {
            var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
            var step = ProcessReferenceInterpreter.Activate(plan, initial,
                Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
            var ids = new List<string>();
            var calls = new List<string>();
            var waiting = new List<RequestEnvelope>();
            for (int i = 0; i < 40 && step.State.Terminal.Kind == ExecutionTerminalOutcomeKind.None; i++)
            {
                waiting.AddRange(step.Emissions.Cast<RequestEnvelope>());
                if (step.State.Tokens.Any(t => t.Disposition == ExecutionTokenDisposition.Ready))
                {
                    step = ProcessReferenceInterpreter.Activate(plan, step.State,
                        Activation(step.State, ProcessActivationCause.Continue, start), RejectingHost.Instance);
                    continue;
                }
                Assert.NotEmpty(waiting);
                var batch = waiting.OrderBy(Call, StringComparer.Ordinal).ToArray();
                waiting.Clear();
                if (batch.Any(r => Call(r) is "hold(stock)" or "authorize(stock)"))
                    Assert.Equal(["authorize(stock)", "hold(stock)"], batch.Select(Call));
                if (scenario is Scenario.BookingRefused or Scenario.UndoRefused or Scenario.Withdraw && batch.Any(r => Call(r) == "drop(slot)"))
                    Assert.Equal(["drop(slot)", "revoke(payment)"], batch.Select(Call));
                ids.AddRange(batch.Select(r => r.Context.EmissionId.Value));
                calls.AddRange(batch.Select(Call));
                var outstanding = batch.Length;
                foreach (var request in reverse ? batch.Reverse() : batch)
                {
                    var outcome = Outcome(request.Contract.Definition.DefinitionId.Value, scenario);
                    var reply = ProcessCancellationCompensationTests.Reply(plan, bindings, request, outcome, calls.IndexOf(Call(request)));
                    step = ProcessReferenceInterpreter.Activate(plan, step.State,
                        Activation(step.State, ProcessActivationCause.Interaction, start, inputs: [reply]), RejectingHost.Instance);
                    if (--outstanding != 0)
                    {
                        Assert.Empty(step.Emissions);
                        Assert.Equal(outstanding, step.State.OutstandingRequests.Length);
                        Assert.Equal(ExecutionTerminalOutcomeKind.None, step.State.Terminal.Kind);
                    }
                }
            }
            Assert.Equal("reserve(order) authorize(stock) hold(stock) " + suffix, string.Join(" ", calls));
            Assert.Equal(ObservationValue.FromString(expected), step.State.Terminal.Detail?.Value?.Value);
            var evidence = plan.InspectCompensation(step.State);
            Assert.Equal(scenario == Scenario.UndoRefused, evidence.RequiresIntervention);
            Assert.Equal(ids.Order(), evidence.Effects.SelectMany(e => e.Correction == null
                ? new[] { e.Forward.Emission.Value } : [e.Forward.Emission.Value, e.Correction.Emission.Value]).Order());
            Assert.Equal(ids.Count, ids.Distinct().Count());
            return ids.ToArray();
        }
        var first = Run(false);
        Assert.Equal(first, Run(false));
        Assert.Equal(first, Run(true));
    }

    [Theory]
    [InlineData(Scenario.LostUndo)]
    [InlineData(Scenario.LostSibling)]
    [InlineData(Scenario.AmbiguousSibling)]
    [InlineData(Scenario.UndoRefused)]
    [InlineData(Scenario.Unresolved)]
    [InlineData(Scenario.PaymentRefused)]
    public async Task ResumeAfterEachNativeCycle(Scenario scenario)
    {
        var (plan, bindings) = Shipping();
        var start = Start(plan, "order").Receipt;
        var store = new InMemoryProcessDurableStore();
        var provider = new Provider(plan, scenario);
        var adapters = new DurableOperationAdapterCatalog([provider]);
        bool sawForwardPair = false, sawReversalPair = false;
        for (int cycle = 0; cycle < 32; cycle++)
        {
            var runtime = new ProcessDurableRuntime(store, RejectingHost.Instance,
                new("shipping", TimeSpan.FromMinutes(1)), bindings, operationAdapterResolver: adapters);
            var result = await runtime.RunRequestsAsync(OperationContext.Create(), plan, start, maximumCycles: 1);
            var checkpoint = result.Snapshot!.Checkpoint;
            var pending = checkpoint.Continuation.OutstandingRequests
                .Select(r => r.Contract.Definition.DefinitionId.Value).Order().ToArray();
            sawForwardPair |= pending.SequenceEqual(["authorize", "hold"]);
            sawReversalPair |= pending.SequenceEqual(["drop", "revoke"]);
            if (checkpoint.DurableOperations.Any(op => op.Status == DurableOperationStatus.EscalationRequired))
            {
                Assert.True(scenario is Scenario.Unresolved or Scenario.AmbiguousSibling);
                Assert.Equal(ExecutionTerminalOutcomeKind.None, checkpoint.Continuation.Terminal.Kind);
                Assert.DoesNotContain("release(stock)", provider.Calls);
                Assert.Contains(scenario == Scenario.Unresolved ? "lookup(revoke)" : "lookup(hold)", provider.Calls);
                if (scenario == Scenario.AmbiguousSibling)
                {
                    Assert.DoesNotContain("book(order)", provider.Calls);
                    Assert.DoesNotContain("drop(slot)", provider.Calls);
                }
                return;
            }
            if (checkpoint.Continuation.Terminal.Kind == ExecutionTerminalOutcomeKind.None) continue;
            Assert.True(sawForwardPair);
            Assert.Equal(scenario is not (Scenario.PaymentRefused or Scenario.LostSibling), sawReversalPair);
            Assert.False(scenario is Scenario.Unresolved or Scenario.AmbiguousSibling);
            Assert.Equal(ExecutionTerminalOutcomeKind.Failed, checkpoint.Continuation.Terminal.Kind);
            var expected = scenario switch
            {
                Scenario.UndoRefused => "review",
                Scenario.PaymentRefused or Scenario.LostSibling => "declined",
                _ => "no carrier"
            };
            Assert.Equal(ObservationValue.FromString(expected), checkpoint.Continuation.Terminal.Detail?.Value?.Value);
            CheckRecovery(provider, scenario);
            return;
        }
        Assert.Fail($"Native recovery stalled after {string.Join(" ", provider.Calls)}");
    }

    static void CheckRecovery(Provider provider, Scenario scenario)
    {
        var calls = provider.Calls.ToArray();
        Assert.Equal("reserve(order)", calls[0]);
        if (scenario == Scenario.LostSibling)
        {
            Assert.Single(calls, c => c == "lookup(hold)");
            Assert.True(Array.IndexOf(calls, "lookup(hold)") > Array.IndexOf(calls, "hold(stock)"));
            Assert.True(Array.IndexOf(calls, "drop(slot)") > Array.IndexOf(calls, "lookup(hold)"));
            calls = calls.Where(c => c != "lookup(hold)").ToArray();
        }
        Assert.Equal(["authorize(stock)", "hold(stock)"], calls[1..3].Order(StringComparer.Ordinal));
        if (scenario is Scenario.PaymentRefused or Scenario.LostSibling)
        {
            Assert.Equal(["drop(slot)", "release(stock)"], calls[3..]);
            return;
        }
        Assert.Equal("book(order)", calls[3]);
        if (scenario == Scenario.UndoRefused)
        {
            Assert.Equal(["drop(slot)", "revoke(payment)"], calls[4..].Order(StringComparer.Ordinal));
            return;
        }
        Assert.Equal(["drop(slot)", "lookup(revoke)", "revoke(payment)"], calls[4..^1].Order(StringComparer.Ordinal));
        Assert.True(Array.IndexOf(calls, "lookup(revoke)") > Array.IndexOf(calls, "revoke(payment)"));
        Assert.Equal("release(stock)", calls[^1]);
    }

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_ParallelCompensationJoinsBothReversalsBeforeReleasingStock() =>
        RunScheduler(cancel: false);

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_ParallelCancellationSettlesBothCallsAndReconcilesLostUndo() =>
        RunScheduler(cancel: true);

    static async Task RunScheduler(bool cancel)
    {
        var (plan, bindings) = Shipping(cancellable: cancel);
        var provider = new Provider(plan, Scenario.LostUndo, requireOverlap: true, pauseForward: cancel);
        var catalog = new DurableTaskSequentialProcessPlanCatalog([Physical(plan)],
            plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract).Distinct().Select(contract =>
                bindings.TryResolve(contract, out var binding) ? binding! : throw new InvalidOperationException()),
            operationAdapterCapabilities: new DurableOperationAdapterCatalog([provider]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var worker = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            catalog, RejectingHost.Instance, provider);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var start = Start(plan, "order", $"parallel/{Guid.NewGuid():N}");
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, timeout.Token);
        var repository = new DurableTaskProcessExecutionRepository(client);
        var context = OperationContext.Create();
        if (cancel)
        {
            try
            {
                await provider.BothStarted.WaitAsync(timeout.Token);
                var active = await repository.GetCompensationAsync(context, scheduled.InstanceId, plan);
                Assert.Equal(ProcessExecutionTraceReadState.InProgress, active.State);
                Assert.Null(active.Evidence);
                var waiting = await WaitForActiveWait(client, scheduled.InstanceId, ProcessWaitKind.Request, timeout.Token);
                var command = new CancelProcessCommand(ProcessControlCommand.CurrentSchemaVersion,
                    ControlContext(start, "cancel-shipping", DateTimeOffset.UtcNow), Expectation(waiting), new("customer.cancel"));
                await client.RaiseCohesiveProcessControlAsync(start, command, timeout.Token);
                await WaitForControlStatus(client, scheduled.InstanceId,
                    status => status.ControlMode == ProcessControlMode.Cancelling, timeout.Token);
            }
            finally
            {
                provider.Resume.TrySetResult();
            }
        }
        var completed = await client.WaitForInstanceCompletionAsync(scheduled.InstanceId,
            getInputsAndOutputs: true, timeout.Token);
        var retained = await repository.GetCompensationAsync(context, scheduled.InstanceId, plan);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(ProcessExecutionTraceReadState.Available, retained.State);
        Assert.NotNull(retained.Evidence);
        if (cancel)
        {
            Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
            var result = Assert.IsType<DurableTaskSequentialProcessResult>(completed.ReadOutputAs<DurableTaskSequentialProcessResult>());
            Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
            var evidence = result.InspectCompensation(plan);
            Assert.Equal(evidence.Effects.ToArray(), retained.Evidence.Effects.ToArray());
            ProcessCompensationInspectionTests.CheckCancelledCheckout(evidence, durable: true);
            Assert.Equal(1, ProcessCompensationInspectionTests.Effect(evidence, "authorize").Correction!.Reconciliations);
            var calls = provider.Calls.ToArray();
            Assert.Equal("reserve(order)", calls[0]);
            Assert.Equal(["authorize(stock)", "hold(stock)"], calls[1..3].Order());
            Assert.Equal(["drop(slot)", "lookup(revoke)", "revoke(payment)"], calls[3..^1].Order());
            Assert.Equal("release(stock)", calls[^1]);
            return;
        }
        // Compensation preserves the booking failure. The SDK deliberately surfaces
        // the failed business outcome as an orchestration failure.
        Assert.Equal(OrchestrationRuntimeStatus.Failed, completed.RuntimeStatus);
        Assert.Contains(nameof(DurableTaskProcessFailedException), completed.FailureDetails?.ErrorType);
        CheckRecovery(provider, Scenario.LostUndo);
        Assert.Equal(ExecutionTerminalOutcomeKind.Failed, retained.Evidence.Terminal);
        Assert.Equal(ProcessReceiptStatus.Refused, ProcessCompensationInspectionTests.Effect(retained.Evidence, "book").Forward.Status);
        Assert.Equal(3, retained.Evidence.Effects.Count(e => e.Status == ProcessCorrectionStatus.Compensated
            && e.Trigger == ProcessCompensationTrigger.Refusal));
        Assert.Equal(1, ProcessCompensationInspectionTests.Effect(retained.Evidence, "authorize").Correction!.Reconciliations);
    }

    [Theory]
    [InlineData(Scenario.Success, ProcessControlMode.Cancelled)]
    [InlineData(Scenario.LostSibling, ProcessControlMode.Cancelled)]
    [InlineData(Scenario.AmbiguousSibling, ProcessControlMode.Cancelling)]
    [InlineData(Scenario.UndoRefused, ProcessControlMode.CancellationFailed)]
    [InlineData(Scenario.LostUndo, ProcessControlMode.Cancelled)]
    public Task ParallelCancellationSurvivesWorkerReplacement(Scenario scenario, ProcessControlMode expected)
    {
        var store = new InMemoryProcessDurableStore();
        return RecoverParallel(() => store, scenario, expected);
    }

    internal static async Task RecoverParallel(Func<IProcessDurableStore> open, Scenario scenario, ProcessControlMode expected)
    {
        var (plan, bindings) = Shipping(cancellable: true);
        var start = Start(plan, "order", $"parallel/{Guid.NewGuid():N}");
        var provider = new Provider(plan, scenario);
        var context = OperationContext.Create();
        ProcessDurableRuntime Worker() => new(open(), RejectingHost.Instance,
            new("shipping", TimeSpan.FromMinutes(1)), bindings,
            operationAdapterResolver: new DurableOperationAdapterCatalog([provider]));
        for (int i = 0; i < 8; i++)
        {
            var run = await Worker().RunRequestsAsync(context, plan, start.Receipt, maximumCycles: 1);
            var before = run.Snapshot!.Checkpoint;
            if (before.Continuation.OutstandingRequests.Length != 2) continue;
            var command = ProcessControlTestFixture.Create().Cancel(before.Control, issuedAtUtc: context.UtcNow);
            var accepted = await Worker().CancelAsync(context, plan, command, start.ActivationContext);
            Assert.Equal(ProcessControlMode.Cancelling, accepted.Snapshot!.Checkpoint.Control.Mode);
            var result = await Worker().RunRequestsAsync(context, plan, start.Receipt);
            var final = result.Snapshot!.Checkpoint;
            var calls = provider.Calls.ToArray();
            Assert.Equal(expected, final.Control.Mode);
            var evidence = final.InspectCompensation(plan);
            var foreign = ProcessReferenceInterpreter.Create(plan, Start(plan, "other-order", "other-instance").Receipt);
            Assert.Throws<ArgumentException>(() => plan.InspectCompensation(foreign, final.DurableOperations));
            var hold = ProcessCompensationInspectionTests.Effect(evidence, "hold");
            var payment = ProcessCompensationInspectionTests.Effect(evidence, "authorize");
            Assert.Equal(scenario is Scenario.UndoRefused or Scenario.AmbiguousSibling, evidence.RequiresIntervention);
            if (scenario is Scenario.LostUndo or Scenario.Success)
            {
                ProcessCompensationInspectionTests.CheckCancelledCheckout(evidence, durable: true);
                Assert.Equal(scenario == Scenario.LostUndo ? 1 : 0, payment.Correction!.Reconciliations);
            }
            if (scenario == Scenario.AmbiguousSibling)
            {
                Assert.Equal(ProcessReceiptStatus.Unresolved, hold.Forward.Status);
                Assert.All(evidence.Effects, e => Assert.Null(e.Correction));
            }
            if (scenario == Scenario.LostSibling)
            {
                Assert.Equal(ProcessReceiptStatus.Refused, payment.Forward.Status);
                Assert.Null(payment.Correction);
                Assert.Equal(1, hold.Forward.Reconciliations);
                Assert.Equal(ProcessCompensationTrigger.Cancellation, hold.Trigger);
                Assert.Equal(ProcessCorrectionStatus.Compensated, hold.Status);
            }
            if (scenario == Scenario.UndoRefused)
            {
                Assert.Equal(ProcessCorrectionStatus.InterventionRequired, payment.Status);
                Assert.Null(ProcessCompensationInspectionTests.Effect(evidence, "reserve").Correction);
            }
            Assert.Equal("reserve(order)", calls[0]);
            if (scenario is Scenario.LostSibling or Scenario.AmbiguousSibling)
            {
                // Native dispatch orders operations by durable identity. If the carrier
                // runs first, reconciliation can precede dispatch of the payment call.
                Assert.True(Array.IndexOf(calls, "lookup(hold)") > Array.IndexOf(calls, "hold(stock)"));
                if (scenario == Scenario.AmbiguousSibling)
                {
                    Assert.Contains(final.DurableOperations, op => op.Status == DurableOperationStatus.EscalationRequired);
                    Assert.Equal(["hold(stock)", "lookup(hold)"], calls[^2..]);
                    Assert.Contains(final.Continuation.OutstandingRequests, r => r.Contract.Definition.DefinitionId.Value == "hold");
                    if (calls.Length == 3)
                        Assert.Contains(final.Continuation.OutstandingRequests, r => r.Contract.Definition.DefinitionId.Value == "authorize");
                    else
                        Assert.Equal(["authorize(stock)"], calls[1..^2]);
                    return;
                }
                Assert.Equal(["authorize(stock)", "hold(stock)", "lookup(hold)"], calls[1..4].Order());
                Assert.Equal(["drop(slot)", "release(stock)"], calls[4..]);
            }
            else
            {
                Assert.Equal(["authorize(stock)", "hold(stock)"], calls[1..3].Order());
                if (scenario == Scenario.LostUndo)
                    Assert.True(Array.IndexOf(calls, "lookup(revoke)") > Array.IndexOf(calls, "revoke(payment)"));
                var end = expected == ProcessControlMode.Cancelled ? calls.Length - 1 : calls.Length;
                if (end < calls.Length) Assert.Equal("release(stock)", calls[^1]);
                string[] corrections = scenario == Scenario.LostUndo
                    ? ["drop(slot)", "lookup(revoke)", "revoke(payment)"] : ["drop(slot)", "revoke(payment)"];
                Assert.Equal(corrections, calls[3..end].Order());
            }
            return;
        }
        Assert.Fail("Did not reach the parallel request barrier.");
    }

    sealed class Provider(CompiledProcessPlan plan, Scenario scenario, bool requireOverlap = false, bool pauseForward = false) : IDurableOperationAdapter
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        readonly TaskCompletionSource forward = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task BothStarted => forward.Task;
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource reverse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication, DurableOperationReconciliationCapability.Supported,
            [.. plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract).Distinct()]);

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context, DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            Calls.Enqueue(Call(invocation.Request));
            // No reply can complete until both sibling calls are physically in flight.
            if (requireOverlap && name is "authorize" or "hold")
            {
                await Meet(forward, "authorize(stock)", "hold(stock)");
                if (pauseForward) await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45));
            }
            if (requireOverlap && name is "revoke" or "drop")
                await Meet(reverse, "revoke(payment)", "drop(slot)");
            if (name == "revoke" && scenario is Scenario.LostUndo or Scenario.Unresolved ||
                name == "hold" && scenario is Scenario.LostSibling or Scenario.AmbiguousSibling)
                return new DurableOperationFailureObservation(new(DurableOperationFailurePhase.InCall,
                    DurableOperationEffectEvidence.Ambiguous, DurableOperationFailureDisposition.Retryable, "reply-lost"));
            return new DurableOperationOutcomeObservation(Outcome(name, scenario));
        }

        async Task Meet(TaskCompletionSource gate, string first, string second)
        {
            if (Calls.Contains(first) && Calls.Contains(second)) gate.TrySetResult();
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(25));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request)
        {
            var name = request.Request.Contract.Definition.DefinitionId.Value;
            Calls.Enqueue($"lookup({name})");
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(scenario is Scenario.Unresolved or Scenario.AmbiguousSibling
                ? new DurableOperationUnresolved() : new DurableOperationReconciledOutcome(Outcome(name, scenario)));
        }
    }

    public enum CancelAt { FirstForward, FirstCorrection, Booking }

    [Theory]
    [InlineData(CancelAt.FirstForward)]
    [InlineData(CancelAt.FirstCorrection)]
    [InlineData(CancelAt.Booking)]
    public void ParallelCancellationRacingOneReplyPreservesOnlyOutstandingObligations(CancelAt point)
    {
        var (plan, bindings) = Shipping(cancellable: true);
        var start = Start(plan, "order");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var step = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        var calls = new List<string>();
        var scenario = point == CancelAt.FirstCorrection ? Scenario.BookingRefused : Scenario.Success;
        bool sent = false;
        while (step.State.Terminal.Kind == ExecutionTerminalOutcomeKind.None && calls.Count < 12)
        {
            // Feed each reply at the emission cut, before continuing any ready sibling.
            var request = Assert.IsType<RequestEnvelope>(Assert.Single(step.Emissions));
            calls.Add(Call(request));
            var name = request.Contract.Definition.DefinitionId.Value;
            var reply = ProcessCancellationCompensationTests.Reply(plan, bindings, request, Outcome(name, scenario), calls.Count);
            var cancel = !sent && (point switch
            {
                CancelAt.FirstForward => name is "hold" or "authorize",
                CancelAt.FirstCorrection => name is "drop" or "revoke",
                _ => name == "book"
            });
            var state = step.State;
            var activation = cancel
                ? new ProcessActivation(new("cancel"), ProcessActivationCause.Control, start.Receipt.AcceptedAtUtc,
                    start.ActivationContext, [reply],
                    new(state.Continuation.ProcessAttemptId, new("customer.cancel"), new("cancel/order")))
                : Activation(state, ProcessActivationCause.Interaction, start, inputs: [reply]);
            sent |= cancel;
            step = ProcessReferenceInterpreter.Activate(plan, state, activation, RejectingHost.Instance);
        }
        Assert.Equal(ProcessActivationDisposition.Cancelled, step.Disposition);
        Assert.Equal("reserve(order)", calls[0]);
        Assert.Equal("release(stock)", calls[^1]);
        if (point == CancelAt.FirstForward)
        {
            Assert.Equal(4, calls.Count);
            Assert.Contains(calls[1], new[] { "hold(stock)", "authorize(stock)" });
            Assert.Equal(calls[1] == "hold(stock)" ? "drop(slot)" : "revoke(payment)", calls[2]);
            return;
        }
        Assert.Equal(["authorize(stock)", "hold(stock)"], calls.Skip(1).Take(2).Order());
        Assert.Equal("book(order)", calls[3]);
        if (point == CancelAt.Booking) Assert.Equal("unbook(label)", calls[4]);
        Assert.Equal(["drop(slot)", "revoke(payment)"], calls.Skip(point == CancelAt.Booking ? 5 : 4).SkipLast(1).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParallelCancellationRejectsMissingJoinPolicyOrForwardResumption(bool resumeForward)
    {
        var (plan, _) = Shipping(cancellable: true);
        var source = plan.Definition;
        var join = source.Nodes.OfType<JoinProcessNode>().Single(j => j.OnCancellation?.Role == ProcessGroupRole.Forward);
        var malformed = new JoinProcessNode(join.Id, join.Fork, join.Policy, join.Next, join.Result,
            resumeForward ? new(ProcessGroupRole.Forward, new(join.OnCancellation!.Edge.Id, join.Fork)) : null);
        var definition = new Cohesive.Processes.IR.ProcessDefinition(source.Input, source.Result, source.Entry,
            source.Nodes.Replace(join, malformed), source.RecoveryPolicy);
        var validation = ProcessDefinitionValidator.Validate(definition, plan.ValidationContext);
        Assert.Contains(validation.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.ReceiptCancellationInvalid);
    }

    [Fact]
    public void ParallelCancellationRejectsDeferredAdmissionCuts()
    {
        var (plan, _) = Shipping(cancellable: true);
        var source = plan.Definition;
        var fork = source.Nodes.OfType<ForkProcessNode>().First();
        var deferred = new ForkProcessNode(fork.Id, fork.Branches, fork.Join, new(2, 1, 2), []);
        var definition = new Cohesive.Processes.IR.ProcessDefinition(source.Input, source.Result, source.Entry,
            source.Nodes.Replace(fork, deferred), source.RecoveryPolicy);
        var validation = ProcessDefinitionValidator.Validate(definition, plan.ValidationContext);
        Assert.Contains(validation.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.ReceiptCancellationInvalid);
    }

    [Fact]
    public void NonNullableSettlementIsRejectedAtCompilation()
    {
        var (plan, _) = Shipping();
        var source = plan.Definition;
        var request = source.Nodes.OfType<RequestProcessNode>().First(r => r.SettledResult != null);
        var malformed = new RequestProcessNode(request.Id, request.Contract, request.Payload, request.Outcomes,
            new(request.SettledResult!.Binding, source.Input));
        var definition = new Cohesive.Processes.IR.ProcessDefinition(source.Input, source.Result, source.Entry,
            source.Nodes.Replace(request, malformed), source.RecoveryPolicy);
        var validation = ProcessDefinitionValidator.Validate(definition, plan.ValidationContext);
        Assert.Contains(validation.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.OutputContractMismatch);
    }
}

[Process("shipping/parallel", revision: "1")]
internal sealed partial class ParallelShipping(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> authorize,
    RequestProtocol<string, Decisions> revoke,
    RequestProtocol<string, Decisions> hold,
    RequestProtocol<string, Decisions> drop,
    RequestProtocol<string, Decisions> book,
    RequestProtocol<string, Decisions> unbook) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var shipping = process.Scope("shipping", bindings, "review").CompensateOnFailure();
        var stock = await shipping.Effect(reserve, order, release, "unavailable");
        var checkout = shipping.Nested("checkout");
        await checkout.Parallel([
            checkout.Branch("payment", authorize, stock, revoke),
            checkout.Branch("carrier", hold, stock, drop)
        ], "declined", id: new("checkout"));
        await checkout.Complete();
        var label = await shipping.Effect(book, order, unbook, "no carrier");
        if (label == "withdraw") return process.Fail("withdrawn");
        await shipping.Complete();
        return "shipped";
    }
}

[Process("shipping/cancellable-parallel", revision: "1")]
internal sealed partial class CancellableParallelShipping(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> authorize,
    RequestProtocol<string, Decisions> revoke,
    RequestProtocol<string, Decisions> hold,
    RequestProtocol<string, Decisions> drop,
    RequestProtocol<string, Decisions> book,
    RequestProtocol<string, Decisions> unbook) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var shipping = process.Scope("shipping", bindings, "review").CompensateOnFailure().CompensateOnCancellation("cancelled");
        var stock = await shipping.Effect(reserve, order, release, "unavailable");
        var checkout = shipping.Nested("checkout");
        await checkout.Parallel([
            checkout.Branch("payment", authorize, stock, revoke),
            checkout.Branch("carrier", hold, stock, drop)
        ], "declined", id: new("checkout"));
        await checkout.Complete();
        var label = await shipping.Effect(book, order, unbook, "no carrier");
        if (label == "withdraw") return process.Fail("withdrawn");
        await shipping.Complete();
        return "shipped";
    }
}
