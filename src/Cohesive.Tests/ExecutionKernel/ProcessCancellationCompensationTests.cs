using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;
using Cohesive.Storage.Processes;

namespace Cohesive.Tests.ExecutionKernel;

public sealed partial class DurableTaskSequentialProcessInterpreterTests
{
    static (CompiledProcessPlan Plan, DurableRequestBindingCatalog Bindings) CancellableShippingPlan()
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var authorize = Protocol("authorize");
        var revoke = Protocol("revoke");
        var book = Protocol("book");
        var unbook = Protocol("unbook");
        var protocols = new[] { reserve, release, authorize, revoke, book, unbook };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var process = new CancellableShipping(bindings, reserve, release, authorize, revoke, book, unbook).Definition;
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        return (compiled.Plan!, bindings);
    }

    [Fact]
    public void CompensationScopeCancellationBeforeFirstEmissionNeedsNoCorrection()
    {
        var (plan, _) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var state = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var activation = new ProcessActivation(new("cancel"), ProcessActivationCause.Control, start.Receipt.AcceptedAtUtc,
            start.ActivationContext, cancellation: new(state.Continuation.ProcessAttemptId, new("customer.cancel"), new("cancel/order")));
        var decision = ProcessReferenceInterpreter.Activate(plan, state, activation, RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Cancelled, decision.Disposition);
        Assert.Empty(decision.Emissions);
    }

    [Fact]
    public void CompensationScopeRejectsIncompleteCancellationRoutes()
    {
        var (plan, _) = CancellableShippingPlan();
        var source = plan.Definition;
        var request = Assert.IsType<RequestProcessNode>(plan.GetNode(source.Entry));
        var branch = request.Outcomes[0];
        var incomplete = new RequestProcessNode(request.Id, request.Contract, request.Payload,
            request.Outcomes.SetItem(0, new(branch.Id, branch.Outcome, branch.Continuation)));
        var invalid = new Cohesive.Processes.IR.ProcessDefinition(source.Input, source.Result, source.Entry,
            source.Nodes.Replace(request, incomplete), source.RecoveryPolicy);
        var validation = ProcessDefinitionValidator.Validate(invalid, plan.ValidationContext);
        Assert.Contains(validation.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.CancellationFinalizerInvalid);
    }

    [Theory]
    [InlineData("", "reserve authorize book", ProcessActivationDisposition.Completed)]
    [InlineData("revoke", "reserve authorize book revoke(payment) release(stock)", ProcessActivationDisposition.Cancelled)]
    [InlineData("reserve", "reserve release(stock)", ProcessActivationDisposition.Cancelled)]
    [InlineData("authorize", "reserve authorize revoke(payment) release(stock)", ProcessActivationDisposition.Cancelled)]
    [InlineData("book", "reserve authorize book unbook(label) revoke(payment) release(stock)", ProcessActivationDisposition.Cancelled)]
    public void CompensationScopeCancellationAndReplyInSameActivation(
        string cancelAt, string expected, ProcessActivationDisposition disposition)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var decision = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        var calls = new List<string>();
        var emissions = new HashSet<EmissionId>();
        while (decision.Emissions.Length != 0)
        {
            var request = Assert.IsType<RequestEnvelope>(Assert.Single(decision.Emissions));
            var name = request.Contract.Definition.DefinitionId.Value;
            Assert.True(emissions.Add(request.Context.EmissionId));
            calls.Add(RecordShippingCall(name, request.Payload));
            Assert.True(bindings.TryResolve(request.Contract, out var binding));
            // A booking refusal starts an ordinary unwind. Cancelling during revoke must
            // finish the earlier release without issuing a second revoke.
            RequestTerminalOutcome outcome = cancelAt == "revoke" && name == "book"
                ? new RequestFailureOutcome(new("refused"), StringValue("declined"))
                : new RequestResultOutcome(new("committed"), StringValue(name switch
                {
                    "reserve" => "stock",
                    "authorize" => "payment",
                    "book" => "label",
                    _ => "ok"
                }));
            var target = Assert.IsType<ProcessTokenInteractionTarget>(request.ResponseTarget);
            var reply = new ReplyEnvelope(InteractionEnvelope.CurrentSchemaVersion,
                IncomingContext(plan, target.Continuation, target.Token, $"reply/{calls.Count}", request.Context.EmissionId),
                binding!.FindReply(outcome.Id)!.Reply, request.Context.EmissionId, outcome);
            var state = decision.State;
            var activation = name == cancelAt
                ? new ProcessActivation(new("cancel"), ProcessActivationCause.Control, start.Receipt.AcceptedAtUtc,
                    start.ActivationContext, [new(target, reply)],
                    new(state.Continuation.ProcessAttemptId, new("customer.cancel"), new("cancel/order")))
                : Activation(state, ProcessActivationCause.Interaction, start, inputs: [new(target, reply)]);
            decision = ProcessReferenceInterpreter.Activate(plan, state, activation, RejectingHost.Instance);
            var replay = ProcessReferenceInterpreter.Activate(plan, state, activation, RejectingHost.Instance);
            Assert.Equal(decision.Emissions.Select(item => item.Context.EmissionId),
                replay.Emissions.Select(item => item.Context.EmissionId));
        }
        Assert.Equal(expected, string.Join(" ", calls));
        Assert.Equal(disposition, decision.Disposition);
        var resumed = ProcessReferenceInterpreter.Activate(plan, decision.State,
            Activation(decision.State, ProcessActivationCause.Recovery, start), RejectingHost.Instance);
        Assert.Equal(disposition, resumed.Disposition);
        Assert.Empty(resumed.Emissions);
        Assert.Equal(ObservationValue.FromString(cancelAt == "" ? "shipped" : "cancelled"),
            decision.State.Terminal.Detail?.Value?.Value);
    }

    [Theory]
    [InlineData("committed", "reserve authorize revoke(payment) release(stock)", ProcessControlMode.Cancelled)]
    [InlineData("queued", "reserve authorize revoke(payment) release(stock)", ProcessControlMode.Cancelled)]
    [InlineData("refused", "reserve authorize release(stock)", ProcessControlMode.Cancelled)]
    [InlineData("lost", "reserve authorize lookup revoke(payment) release(stock)", ProcessControlMode.Cancelled)]
    [InlineData("declined-undo", "reserve authorize revoke(payment)", ProcessControlMode.CancellationFailed)]
    [InlineData("unresolved", "reserve authorize lookup", ProcessControlMode.Cancelling)]
    public async Task CompensationScopeCancelResumesWithOnlyConfirmedReceipts(
        string scenario, string expected, ProcessControlMode mode)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var store = new InMemoryProcessDurableStore();
        var provider = new CancellableProvider(plan, scenario);
        ProcessDurableRuntime Worker() => new(store, RejectingHost.Instance,
            new("shipping", TimeSpan.FromMinutes(1)), bindings,
            operationAdapterResolver: new DurableOperationAdapterCatalog([provider]));
        var context = OperationContext.Create();
        // Consume the reservation reply. Cancel with the next request outstanding, with or without its reply in the inbox.
        var waiting = await Worker().RunRequestsAsync(context, plan, start.Receipt, scenario == "queued" ? 3 : 2);
        var before = waiting.Snapshot!.Checkpoint;
        Assert.Equal("authorize", Assert.Single(before.Continuation.OutstandingRequests).Contract.Definition.DefinitionId.Value);
        var command = ProcessControlTestFixture.Create().Cancel(before.Control, issuedAtUtc: context.UtcNow);
        var accepted = await Worker().CancelAsync(context, plan, command, start.ActivationContext);
        Assert.Equal(ProcessControlMode.Cancelling, accepted.Snapshot!.Checkpoint.Control.Mode);
        var replay = await Worker().CancelAsync(context, plan, command, start.ActivationContext);
        Assert.Equal(ProcessDurableRuntimeDisposition.Replayed, replay.Disposition);
        var result = await Worker().RunRequestsAsync(context, plan, start.Receipt);
        var final = result.Snapshot!.Checkpoint;
        Assert.Equal(expected, string.Join(" ", provider.Calls));
        Assert.Equal(mode, final.Control.Mode);
        Assert.Equal(command.Context.CommandId, final.Continuation.CancellationFinalization?.Intent.CommandId);
        if (mode == ProcessControlMode.Cancelling)
        {
            Assert.Equal(ExecutionTerminalOutcomeKind.None, final.Continuation.Terminal.Kind);
            Assert.Contains(final.DurableOperations, op => op.Status == DurableOperationStatus.EscalationRequired);
            return;
        }
        var cancelled = mode == ProcessControlMode.Cancelled;
        Assert.Equal(cancelled ? ExecutionTerminalOutcomeKind.Cancelled : ExecutionTerminalOutcomeKind.Failed,
            final.Continuation.Terminal.Kind);
        Assert.Equal(ObservationValue.FromObject(cancelled ? "cancelled" : "review"),
            final.Continuation.Terminal.Detail?.Value?.Value);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_CompensationScopeSettlesLostReplyBeforeCancellation()
    {
        var (plan, bindings) = CancellableShippingPlan();
        var provider = new CancellableProvider(plan, "blocked");
        var catalog = new DurableTaskSequentialProcessPlanCatalog([Physical(plan)],
            plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract).Distinct().Select(contract =>
                bindings.TryResolve(contract, out var binding) ? binding! : throw new InvalidOperationException()),
            operationAdapterCapabilities: new DurableOperationAdapterCatalog([provider]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var worker = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            catalog, RejectingHost.Instance, provider);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var start = Start(plan, "order", $"shipping/{Guid.NewGuid():N}");
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, timeout.Token);
        try
        {
            await provider.AuthorizationStarted.Task.WaitAsync(timeout.Token);
            var waiting = await WaitForActiveWait(client, scheduled.InstanceId, ProcessWaitKind.Request, timeout.Token);
            var cancel = new CancelProcessCommand(ProcessControlCommand.CurrentSchemaVersion,
                ControlContext(start, "cancel-shipping", DateTimeOffset.UtcNow), Expectation(waiting), new("customer.cancel"));
            await client.RaiseCohesiveProcessControlAsync(start, cancel, timeout.Token);
            await WaitForControlStatus(client, scheduled.InstanceId,
                status => status.ControlMode == ProcessControlMode.Cancelling, timeout.Token);
        }
        finally
        {
            provider.Resume.TrySetResult();
        }
        var completed = await client.WaitForInstanceCompletionAsync(scheduled.InstanceId,
            getInputsAndOutputs: true, timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal("reserve authorize lookup revoke(payment) release(stock)", string.Join(" ", provider.Calls));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(completed.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Cancelled, result.Disposition);
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
    }

    sealed class CancellableProvider(CompiledProcessPlan plan, string scenario) : IDurableOperationAdapter
    {
        public List<string> Calls { get; } = [];
        public TaskCompletionSource AuthorizationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication, DurableOperationReconciliationCapability.Supported,
            [.. plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract).Distinct()]);

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context, DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            Calls.Add(RecordShippingCall(name, invocation.Request.Payload));
            if (name == "authorize" && scenario is "lost" or "unresolved" or "blocked")
            {
                if (scenario == "blocked")
                {
                    AuthorizationStarted.TrySetResult();
                    await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45));
                }
                return new DurableOperationFailureObservation(new(DurableOperationFailurePhase.InCall,
                    DurableOperationEffectEvidence.Ambiguous, DurableOperationFailureDisposition.Retryable, "lost-reply"));
            }
            if ((name == "authorize" && scenario == "refused") || (name == "revoke" && scenario == "declined-undo"))
                return new DurableOperationOutcomeObservation(new RequestFailureOutcome(new("refused"), StringValue("declined")));
            return new DurableOperationOutcomeObservation(new RequestResultOutcome(new("committed"),
                StringValue(name switch { "reserve" => "stock", "authorize" => "payment", _ => "ok" })));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request)
        {
            Assert.Equal("authorize", request.Request.Contract.Definition.DefinitionId.Value);
            Calls.Add("lookup");
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(scenario == "unresolved"
                ? new DurableOperationUnresolved()
                : new DurableOperationReconciledOutcome(new RequestResultOutcome(new("committed"), StringValue("payment"))));
        }
    }
}

[Process("shipping/cancellable", revision: "1")]
internal sealed partial class CancellableShipping(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> authorize,
    RequestProtocol<string, Decisions> revoke,
    RequestProtocol<string, Decisions> book,
    RequestProtocol<string, Decisions> unbook) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var shipping = process.Scope("shipping", bindings, "review")
            .CompensateOnFailure()
            .CompensateOnCancellation("cancelled");
        var stock = await shipping.Effect(reserve, order, release, "unavailable");
        var payment = shipping.Nested("payment");
        var authorization = await payment.Effect(authorize, order, revoke, "declined");
        await payment.Complete();
        var booking = await shipping.Effect(book, order, unbook, "no carrier");
        await shipping.Complete();
        return "shipped";
    }
}
