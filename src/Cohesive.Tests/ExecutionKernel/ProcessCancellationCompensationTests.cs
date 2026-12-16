using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.SQLite;
using Cohesive.Tests.Postgres;
using Npgsql;
using static Cohesive.Tests.ExecutionKernel.DurableTaskSequentialProcessInterpreterTests;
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

// Both fixtures start workers in the same emulator task hub.
[Collection(nameof(DurableTaskSequentialProcessInterpreterTests))]
public sealed class ProcessCancellationCompensationTests
{
    internal static (CompiledProcessPlan Plan, DurableRequestBindingCatalog Bindings) CancellableShippingPlan(bool outside = false)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var authorize = Protocol("authorize");
        var revoke = Protocol("revoke");
        var book = Protocol("book");
        var unbook = Protocol("unbook");
        var protocols = new[] { reserve, release, authorize, revoke, book, unbook };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = outside
            ? new ShippingWithFollowUp(bindings, reserve, release, book.Request).Definition.Compile(new(interactionContracts: catalog))
            : new CancellableShipping(bindings, reserve, release, authorize, revoke, book, unbook).Definition.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        return (compiled.Plan!, bindings);
    }

    [Fact]
    public void CompensationScopeCancellationBeforeFirstEmissionNeedsNoCorrection()
    {
        var (plan, _) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var state = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var decision = Cancel(plan, state, start, "cancel/order");
        Assert.Equal(ProcessActivationDisposition.Cancelled, decision.Disposition);
        Assert.Empty(decision.Emissions);
    }

    [Theory]
    [InlineData("notify", ProcessWaitKind.Request)]
    [InlineData("pause", ProcessWaitKind.Timer)]
    public void CancellationAfterCompleteClosesOutsideWaitWithoutUndo(string order, ProcessWaitKind wait)
    {
        var (plan, bindings) = CancellableShippingPlan(outside: true);
        var request = new FollowUpOrder(order, DateTimeOffset.MaxValue);
        var start = Start(plan, PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(request)), "outside");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var first = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        var reserve = Assert.IsType<RequestEnvelope>(Assert.Single(first.Emissions));
        Assert.Equal("reserve", reserve.Contract.Definition.DefinitionId.Value);
        var input = Reply(plan, bindings, reserve, new RequestResultOutcome(new("committed"), StringValue("stock")), 1);
        var outside = ProcessReferenceInterpreter.Activate(plan, first.State,
            Activation(first.State, ProcessActivationCause.Interaction, start, inputs: [input]), RejectingHost.Instance);
        Assert.Equal(wait, Assert.Single(outside.State.Waits, w => w.Active).Kind);
        var retained = Assert.Single(plan.InspectCompensation(outside.State).Effects);
        Assert.Equal(ProcessReceiptStatus.Confirmed, retained.Forward.Status);
        Assert.Equal(ProcessCorrectionStatus.NotEligible, retained.Status);
        if (wait == ProcessWaitKind.Request)
        {
            var pending = Assert.Single(outside.State.OutstandingRequests);
            Assert.Equal("book", pending.Contract.Definition.DefinitionId.Value);
            var node = Assert.IsType<RequestProcessNode>(plan.GetNode(pending.Node));
            Assert.All(node.Outcomes, branch => Assert.Null(branch.OnCancellation));
        }

        var cancelled = Cancel(plan, outside.State, start, "cancel/order");
        Assert.Equal(ProcessActivationDisposition.Cancelled, cancelled.Disposition);
        Assert.Empty(cancelled.Emissions);
        Assert.Empty(cancelled.State.OutstandingRequests);
        Assert.DoesNotContain(cancelled.State.Waits, w => w.Active);
        Assert.Null(cancelled.State.Terminal.Detail);
        var resumed = ProcessReferenceInterpreter.Activate(plan, cancelled.State,
            Activation(cancelled.State, ProcessActivationCause.Recovery, start), RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Cancelled, resumed.Disposition);
        Assert.Empty(resumed.Emissions);
    }

    [Fact]
    public void RepeatedCancellationPreservesTheWaitAndRejectsAnotherCommand()
    {
        var (plan, _) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var waiting = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        var first = Cancel(plan, waiting.State, start, "cancel/order");
        var retry = Cancel(plan, first.State, start, "cancel/order");
        Assert.Equal(ProcessActivationDisposition.Quiescent, retry.Disposition);
        Assert.Empty(retry.Emissions);
        var conflict = Cancel(plan, retry.State, start, "cancel/other");
        Assert.Equal(ProcessActivationDisposition.Rejected, conflict.Disposition);
        Assert.Equal(ProcessExecutionDiagnosticCodes.ActivationInvalid, Assert.Single(conflict.Diagnostics).Code);
        Assert.Empty(conflict.Emissions);
        Assert.Equal(first.State.CancellationFinalization, conflict.State.CancellationFinalization);
        Assert.Equal(Assert.Single(waiting.State.OutstandingRequests).Emission,
            Assert.Single(conflict.State.OutstandingRequests).Emission);
    }

    internal static ProcessActivationDecision Cancel(CompiledProcessPlan plan, ProcessContinuationState state,
        DurableTaskSequentialProcessStart start, string command) =>
        ProcessReferenceInterpreter.Activate(plan, state,
            new ProcessActivation(DurableTaskSequentialProcessIdentities.Activation(state), ProcessActivationCause.Control,
                start.Receipt.AcceptedAtUtc, start.ActivationContext,
                cancellation: new(state.Continuation.ProcessAttemptId, new("customer.cancel"), new(command))),
            RejectingHost.Instance);

    internal static ProcessActivationInput Reply(CompiledProcessPlan plan, DurableRequestBindingCatalog bindings,
        RequestEnvelope request, RequestTerminalOutcome outcome, int index)
    {
        Assert.True(bindings.TryResolve(request.Contract, out var binding));
        var target = Assert.IsType<ProcessTokenInteractionTarget>(request.ResponseTarget);
        var reply = new ReplyEnvelope(InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(plan, target.Continuation, target.Token, $"reply/{index}", request.Context.EmissionId),
            binding!.FindReply(outcome.Id)!.Reply, request.Context.EmissionId, outcome);
        return new(target, reply);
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
        Assert.Contains(validation.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.ReceiptCancellationInvalid);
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
            var input = Reply(plan, bindings, request, outcome, calls.Count);
            var state = decision.State;
            var activation = name == cancelAt
                ? new ProcessActivation(new("cancel"), ProcessActivationCause.Control, start.Receipt.AcceptedAtUtc,
                    start.ActivationContext, [input],
                    new(state.Continuation.ProcessAttemptId, new("customer.cancel"), new("cancel/order")))
                : Activation(state, ProcessActivationCause.Interaction, start, inputs: [input]);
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

    public enum Scenario { Committed, Queued, Refused, Lost, UndoRefused, Unresolved, Blocked, BlockedRefusal }

    [Theory]
    [InlineData(Scenario.Committed, "reserve authorize revoke(payment) release(stock)", ProcessControlMode.Cancelled)]
    [InlineData(Scenario.Queued, "reserve authorize revoke(payment) release(stock)", ProcessControlMode.Cancelled)]
    [InlineData(Scenario.Refused, "reserve authorize release(stock)", ProcessControlMode.Cancelled)]
    [InlineData(Scenario.Lost, "reserve authorize lookup(authorize) revoke(payment) release(stock)", ProcessControlMode.Cancelled)]
    [InlineData(Scenario.UndoRefused, "reserve authorize revoke(payment)", ProcessControlMode.CancellationFailed)]
    [InlineData(Scenario.Unresolved, "reserve authorize lookup(authorize)", ProcessControlMode.Cancelling)]
    public async Task CompensationScopeCancelResumesWithOnlyConfirmedReceipts(
        Scenario scenario, string expected, ProcessControlMode mode)
    {
        var store = new InMemoryProcessDurableStore();
        await Recover(() => store, scenario, expected, mode);
    }

    [Fact]
    public Task SqliteReopensCompensatingCheckpointAndSettlesLostReply() => WithSqliteStore(RecoverLostReply);

    internal static async Task WithSqliteStore(Func<Func<IProcessDurableStore>, Task> run)
    {
        var directory = Directory.CreateTempSubdirectory("cohesive-cancel-");
        try
        {
            var path = Path.Combine(directory.FullName, "process.db");
            SqliteDatabase Database() => new(new(path, durability: SqliteDurability.Full));
            SqliteProcessDurableStore.Schema.Apply(Database());
            await run(() => new SqliteProcessDurableStore(Database(), "shipping"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [PostgresProcessDurableStoreTests.PostgresFact]
    public Task PostgresReopensCompensatingCheckpointAndSettlesLostReply() => WithPostgresStore(RecoverLostReply);

    internal static async Task WithPostgresStore(Func<Func<IProcessDurableStore>, Task> run)
    {
        await using var source = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var options = new PostgresProcessDurableStoreOptions(authorityId: "authority/shipping", schema: $"cancel_{Guid.NewGuid():N}");
        PostgresProcessDurableStore Open() => new(source, options);
        try
        {
            await Open().EnsureCreatedAsync(OperationContext.Create());
            await run(Open);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {options.QualifiedSchema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    static async Task RecoverLostReply(Func<IProcessDurableStore> open)
    {
        await Recover(open, Scenario.Lost, "reserve authorize lookup(authorize) revoke(payment) release(stock)", ProcessControlMode.Cancelled);
        await ParallelCompensationTests.RecoverParallel(open, ParallelCompensationTests.Scenario.LostSibling,
            ProcessControlMode.Cancelled);
    }

    static async Task Recover(Func<IProcessDurableStore> open, Scenario scenario, string expected, ProcessControlMode mode)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var start = Start(plan, "order");
        var provider = new CancellableProvider(plan, scenario);
        ProcessDurableRuntime Worker() => new(open(), RejectingHost.Instance,
            new("shipping", TimeSpan.FromMinutes(1)), bindings,
            operationAdapterResolver: new DurableOperationAdapterCatalog([provider]));
        var context = OperationContext.Create();
        // Consume the reservation reply. Cancel with the next request outstanding, with or without its reply in the inbox.
        var waiting = await Worker().RunRequestsAsync(context, plan, start.Receipt, scenario == Scenario.Queued ? 3 : 2);
        var before = waiting.Snapshot!.Checkpoint;
        Assert.Equal("authorize", Assert.Single(before.Continuation.OutstandingRequests).Contract.Definition.DefinitionId.Value);
        var command = ProcessControlTestFixture.Create().Cancel(before.Control, issuedAtUtc: context.UtcNow);
        var accepted = await Worker().CancelAsync(context, plan, command, start.ActivationContext);
        Assert.Equal(ProcessControlMode.Cancelling, accepted.Snapshot!.Checkpoint.Control.Mode);
        var restored = await open().LoadAsync(context, before.ContinuationIdentity.ProcessInstanceId);
        Assert.NotNull(restored);
        Assert.Equal(ProcessCancellationFinalizationPhase.Compensating,
            restored.Checkpoint.Continuation.CancellationFinalization?.Phase);
        var pending = Assert.Single(restored.Checkpoint.Continuation.OutstandingRequests);
        Assert.Equal(Assert.Single(accepted.Snapshot.Checkpoint.Continuation.OutstandingRequests).Emission, pending.Emission);
        if (scenario == Scenario.Queued)
            Assert.Equal("revoke", pending.Contract.Definition.DefinitionId.Value);
        else
            Assert.Equal(Assert.Single(before.Continuation.OutstandingRequests).Emission, pending.Emission);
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
    public Task SchedulerEmulator_CompensationScopeSettlesLostReplyBeforeCancellation() =>
        CancelDuringAuthorization(Scenario.Blocked, "reserve authorize lookup(authorize) revoke(payment) release(stock)");

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_CompensationScopeSkipsLateRefusal() =>
        CancelDuringAuthorization(Scenario.BlockedRefusal, "reserve authorize release(stock)");

    static async Task CancelDuringAuthorization(Scenario scenario, string expected)
    {
        var (plan, bindings) = CancellableShippingPlan();
        var provider = new CancellableProvider(plan, scenario);
        var (_, completed, _) = await RunScheduledShipping(plan, bindings, provider,
            (provider.AuthorizationStarted.Task, provider.Resume));
        Assert.Equal(expected, string.Join(" ", provider.Calls));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(completed.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Cancelled, result.Disposition);
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
    }

    internal static CancelProcessCommand Withdraw(DurableTaskSequentialProcessStart start,
        ProcessControlExpectation expectation, DateTimeOffset now) =>
        new(ProcessControlCommand.CurrentSchemaVersion, ControlContext(start, "cancel-shipping", now),
            expectation, new("customer.cancel"));

    internal static async Task<(DurableTaskSequentialProcessStart Start, OrchestrationMetadata Completed,
        ProcessCompensationEvidence Evidence)> RunScheduledShipping(CompiledProcessPlan plan,
        DurableRequestBindingCatalog bindings, IDurableOperationAdapter provider,
        (Task Started, TaskCompletionSource Resume)? interrupt)
    {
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
        if (interrupt is { } gate)
        {
            try
            {
                await gate.Started.WaitAsync(timeout.Token);
                var waiting = await WaitForActiveWait(client, scheduled.InstanceId, ProcessWaitKind.Request, timeout.Token);
                var cancel = Withdraw(start, Expectation(waiting), DateTimeOffset.UtcNow);
                await client.RaiseCohesiveProcessControlAsync(start, cancel, timeout.Token);
                await WaitForControlStatus(client, scheduled.InstanceId,
                    status => status.ControlMode == ProcessControlMode.Cancelling, timeout.Token);
            }
            finally
            {
                gate.Resume.TrySetResult();
            }
        }
        var completed = await client.WaitForInstanceCompletionAsync(scheduled.InstanceId,
            getInputsAndOutputs: true, timeout.Token);
        var repository = new DurableTaskProcessExecutionRepository(client);
        var retained = await repository.GetCompensationAsync(OperationContext.Create(), scheduled.InstanceId, plan);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(ProcessExecutionTraceReadState.Available, retained.State);
        Assert.NotNull(retained.Evidence);
        return (start, completed, retained.Evidence);
    }

    sealed class CancellableProvider(CompiledProcessPlan plan, Scenario scenario) : IDurableOperationAdapter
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
            if (name == "authorize" && scenario is Scenario.Blocked or Scenario.BlockedRefusal)
            {
                AuthorizationStarted.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(45));
            }
            if (name == "authorize" && scenario is Scenario.Lost or Scenario.Unresolved or Scenario.Blocked)
            {
                return new DurableOperationFailureObservation(new(DurableOperationFailurePhase.InCall,
                    DurableOperationEffectEvidence.Ambiguous, DurableOperationFailureDisposition.Retryable, "lost-reply"));
            }
            if ((name == "authorize" && scenario is Scenario.Refused or Scenario.BlockedRefusal) || (name == "revoke" && scenario == Scenario.UndoRefused))
                return new DurableOperationOutcomeObservation(new RequestFailureOutcome(new("refused"), StringValue("declined")));
            return new DurableOperationOutcomeObservation(new RequestResultOutcome(new("committed"),
                StringValue(name switch { "reserve" => "stock", "authorize" => "payment", _ => "ok" })));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request)
        {
            Calls.Add($"lookup({request.Request.Contract.Definition.DefinitionId.Value})");
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(scenario == Scenario.Unresolved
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

internal sealed record FollowUpOrder(string Id, DateTimeOffset DueAt);

[Process("shipping/follow-up", revision: "1")]
internal sealed partial class ShippingWithFollowUp(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestContractReference notify) : ProcessModel<FollowUpOrder, string>
{
    static RequestTerminalOutcomeId Committed => new("committed");
    static RequestTerminalOutcomeId Refused => new("refused");

    protected override async ProcessTask<string> Execute(ProcessContext process, FollowUpOrder order)
    {
        var shipping = process.Scope("shipping", bindings, "review").CompensateOnCancellation("cancelled");
        var stock = await shipping.Effect(reserve, order.Id, release, "unavailable");
        await shipping.Complete();
        if (order.Id == "pause")
        {
            await process.Timer(order.DueAt);
            return "paused";
        }

        async ProcessTask Sent(string receipt) { }
        async ProcessTask Declined(string reason) { }
        await process.Effect(notify, order.Id, [
            process.Outcome<string>(Committed, Sent),
            process.Outcome<string>(Refused, Declined)]);
        return "open";
    }
}
