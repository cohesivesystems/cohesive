using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using Cohesive.Storage.Processes;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;

namespace Cohesive.Tests.ExecutionKernel;

public sealed partial class DurableTaskSequentialProcessInterpreterTests
{
    sealed record Decisions(RequestProtocolOutcome<string> Committed, RequestProtocolOutcome<string> Refused);

    static RequestProtocol<string, Decisions> Protocol(string id) =>
        InteractionContractAuthoring.CreateRequestProtocol<string, Decisions>(
            new(id), new("1"), new($"{id}/input"),
            outcomes => new(outcomes.Result<string>(new("committed"), new($"{id}/receipt")),
                outcomes.Failure<string>(new("refused"), new($"{id}/reason"))),
            Policy(), Provenance());

    static RequestProtocolResponsePolicy Policy() =>
        new(RequestOptionalTerminalSemantics.Unsupported, RequestOptionalTerminalSemantics.Unsupported,
                RequestResultDisposition.Observe, RequestResultDisposition.Reject,
                RequestResultDisposition.ReusePriorDisposition, RequestRetrySemantics.ReconcileBeforeRetry,
                RequestResolutionSemantics.Reconcile, RequestResolutionSemantics.Escalate, TimeSpan.FromDays(30));

    static DurableRequestBinding BindSagaRequest<T>(RequestProtocol<T, Decisions> protocol,
        DurableOperationIdempotencyEvidence evidence = DurableOperationIdempotencyEvidence.TargetDeduplication) =>
        protocol.BindDurably(3, TimeSpan.FromMinutes(1), evidence,
            reconciliationTarget: new(DurableOperationTestFixture.DefinitionReference("reconcile", 'a'), new("lookup")),
            escalationTarget: new(DurableOperationTestFixture.DefinitionReference("intervention", 'b'), new("review")));

    static ProcessAuthoringMetadata SagaMetadata() =>
        new(new("shipping"), new("1"), ProcessRecoveryPolicy.ContinueAttempt, Provenance());

    static (CompiledProcessPlan Plan, DurableRequestBindingCatalog Bindings) ShippingSaga()
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var authorize = Protocol("authorize");
        var revoke = Protocol("revoke");
        var book = Protocol("book");
        var protocols = new[] { reserve, release, authorize, revoke, book };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindSagaRequest(p)));
        var process = new SequentialSaga<string>(SagaMetadata(), bindings)
            .Then(new("reserve"), reserve, release)
            .Then(new("authorize"), authorize, revoke)
            .CompleteWith(new("book"), book);
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var result = process.Compile(new(interactionContracts: catalog));
        Assert.True(result.IsSuccessful, Format(result.Validation.Diagnostics));
        return (result.Plan!, bindings);
    }

    [Fact]
    public void SagaChecksReceiptTypeAndRequiresReconciliationEvenForDeduplicatingProviders()
    {
        var reserve = Protocol("reserve");
        var release = InteractionContractAuthoring.CreateRequestProtocol<int, Decisions>(
            new("release"), new("1"), new("release/input"),
            outcomes => new(outcomes.Result<string>(new("committed"), new("release/receipt")),
                outcomes.Failure<string>(new("refused"), new("release/reason"))),
            Policy(), Provenance());
        var bindings = new DurableRequestBindingCatalog([BindSagaRequest(reserve), BindSagaRequest(release)]);
        var saga = new SequentialSaga<string>(SagaMetadata(), bindings);
        var mismatch = Assert.Throws<ArgumentException>(() => saga.Then(new("reserve"), reserve, release));
        Assert.Contains("receipt", mismatch.Message);

        var missingLookup = reserve.BindDurably(3, TimeSpan.FromMinutes(1),
            DurableOperationIdempotencyEvidence.TargetDeduplication);
        var unsafeSaga = new SequentialSaga<string>(SagaMetadata(), new([missingLookup]));
        var missing = Assert.Throws<ArgumentException>(() => unsafeSaga.Then(new("reserve"), reserve, reserve));
        Assert.Contains("Invalid binding", missing.Message);
    }

    [Fact]
    public void SagaRejectsMissingOrUnsafeBindingsBeforeExecution()
    {
        var request = Protocol("reserve");
        var none = new SequentialSaga<string>(SagaMetadata(), new([]));
        Assert.Throws<ArgumentException>(() => none.Then(new("reserve"), request, request));
        var unsafeBinding = BindSagaRequest(request, DurableOperationIdempotencyEvidence.None);
        var unsafeSaga = new SequentialSaga<string>(SagaMetadata(), new([unsafeBinding]));
        Assert.Throws<ArgumentException>(() => unsafeSaga.Then(new("reserve"), request, request));
    }

    [Theory]
    [InlineData("", "", SagaOutcome.Completed, "reserve authorize book")]
    [InlineData("reserve", "", SagaOutcome.Rejected, "reserve")]
    [InlineData("authorize", "", SagaOutcome.Compensated, "reserve authorize release")]
    [InlineData("book", "", SagaOutcome.Compensated, "reserve authorize book revoke release")]
    [InlineData("book", "revoke", SagaOutcome.InterventionRequired, "reserve authorize book revoke")]
    [InlineData("book", "release", SagaOutcome.InterventionRequired, "reserve authorize book revoke release")]
    public async Task SagaUsesOnlyConfirmedReceiptsAndReplaysStableIdentities(
        string refuse, string refuseUndo, SagaOutcome terminal, string sequence)
    {
        var (plan, bindings) = ShippingSaga();
        var start = Start(plan, "order-1");
        var calls = new List<(string Name, DurableOperationDeduplicationKey Key)>();
        var reconciled = new List<string>();
        async Task Run()
        {
            var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
                plan, start, bindings, UnexpectedOperation, Attempt, UnexpectedChildProcess,
                Reconcile, UnexpectedInteraction, TestDurableTimer, () => StartedAtUtc);
            Assert.Equal(terminal == SagaOutcome.Completed ? ProcessActivationDisposition.Completed :
                ProcessActivationDisposition.Failed, result.Disposition);
            Assert.Equal(ObservationValue.FromObject(terminal), result.State.Terminal.Detail?.Value?.Value);
            Assert.Equal(sequence, string.Join(" ", calls.Select(c => c.Name)));
            Assert.Equal(calls.Count, calls.Select(c => c.Key).Distinct().Count());
            Assert.Equal(calls.Where(c => c.Name is "authorize" or "revoke").Select(c => c.Name), reconciled);
        }

        await Run();
        var first = calls.ToArray();
        calls.Clear();
        reconciled.Clear();
        await Run();
        Assert.Equal(first, calls);

        RequestTerminalOutcome Decision(string name) => name == refuse || name == refuseUndo
            ? new RequestFailureOutcome(new("refused"), StringValue("declined"))
            : new RequestResultOutcome(new("committed"), StringValue($"receipt/{name}"));

        Task<DurableTaskDurableOperationAttemptResult> Attempt(DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            calls.Add((name, invocation.DeduplicationKey));
            Assert.Equal(StringValue(name switch
            {
                "release" => "receipt/reserve",
                "revoke" => "receipt/authorize",
                _ => "order-1"
            }), invocation.Request.Payload);
            // Lose acknowledgements on both the forward and corrective paths.
            return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                name is "authorize" or "revoke"
                    ? new DurableOperationFailureObservation(new(DurableOperationFailurePhase.InCall,
                        DurableOperationEffectEvidence.Ambiguous, DurableOperationFailureDisposition.Retryable,
                        "lost-reply"))
                    : new DurableOperationOutcomeObservation(Decision(name)), deadlineElapsed: false));
        }

        Task<DurableTaskDurableOperationReconciliationResult> Reconcile(DurableOperationState state)
        {
            var name = state.Request.Contract.Definition.DefinitionId.Value;
            Assert.Equal(calls[^1].Name, name);
            reconciled.Add(name);
            return Task.FromResult(new DurableTaskDurableOperationReconciliationResult(
                new DurableOperationReconciledOutcome(Decision(name)), deadlineElapsed: false));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SagaResumesInNativeRuntimeWithOnlyDurableEvidence(bool resolved)
    {
        var (plan, bindings) = ShippingSaga();
        var start = Start(plan, "order-1").Receipt;
        var store = new InMemoryProcessDurableStore();
        var provider = new ShippingProvider(plan, resolved);
        var adapters = new DurableOperationAdapterCatalog([provider]);
        // Recreate the worker between dispatch and consumption. Never let a test-side
        // cursor decide which correction runs or supply its receipt.
        async Task<ProcessDurableActivationResult> Resume(int cycles)
        {
            var runtime = new ProcessDurableRuntime(store, RejectingHost.Instance,
                new("shipping", TimeSpan.FromMinutes(1)), bindings, operationAdapterResolver: adapters);
            return await runtime.RunRequestsAsync(OperationContext.Create(), plan, start, cycles);
        }

        for (int i = 0; i < 12; i++)
        {
            var checkpoint = (await Resume(1)).Snapshot!.Checkpoint;
            if (checkpoint.Continuation.Terminal.Kind != ExecutionTerminalOutcomeKind.None ||
                checkpoint.DurableOperations.Any(op => op.Status == DurableOperationStatus.EscalationRequired))
                break;
        }
        var final = (await Resume(64)).Snapshot!.Checkpoint;
        var terminal = final.Continuation.Terminal;
        Assert.Equal(1, provider.Lookups);
        if (resolved)
        {
            Assert.Equal(ExecutionTerminalOutcomeKind.Failed, terminal.Kind);
            Assert.Equal(ObservationValue.FromObject(SagaOutcome.Compensated), terminal.Detail?.Value?.Value);
            Assert.Equal(["reserve", "authorize", "book", "revoke", "release"], provider.Calls);
            Assert.All(final.Inbox, item => Assert.NotNull(item.Receipt));
        }
        else
        {
            Assert.Equal(ExecutionTerminalOutcomeKind.None, terminal.Kind);
            Assert.Contains(final.DurableOperations, op => op.Status == DurableOperationStatus.EscalationRequired);
            Assert.Equal(["reserve", "authorize", "book", "revoke"], provider.Calls);
        }
    }

    sealed class ShippingProvider(CompiledProcessPlan plan, bool resolved) : IDurableOperationAdapter
    {
        public List<string> Calls { get; } = [];
        public int Lookups { get; private set; }
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication, DurableOperationReconciliationCapability.Supported,
            [.. plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract)]);

        public ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context, DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            Calls.Add(name);
            if (name == "revoke")
            {
                Assert.Equal(StringValue("receipt/authorize"), invocation.Request.Payload);
                return ValueTask.FromResult<DurableOperationAttemptObservation>(new DurableOperationFailureObservation(
                    new(DurableOperationFailurePhase.InCall, DurableOperationEffectEvidence.Ambiguous,
                        DurableOperationFailureDisposition.Retryable, "lost-reply")));
            }
            if (name == "release")
                Assert.Equal(StringValue("receipt/reserve"), invocation.Request.Payload);
            return ValueTask.FromResult<DurableOperationAttemptObservation>(new DurableOperationOutcomeObservation(
                name == "book" ? new RequestFailureOutcome(new("refused"), StringValue("no carrier"))
                    : new RequestResultOutcome(new("committed"), StringValue($"receipt/{name}"))));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request)
        {
            Assert.Equal("revoke", request.Request.Contract.Definition.DefinitionId.Value);
            Lookups++;
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(resolved
                ? new DurableOperationReconciledOutcome(new RequestResultOutcome(new("committed"), StringValue("reversed")))
                : new DurableOperationUnresolved());
        }
    }

    [Fact]
    public void SagaReferenceExecutionAssociatesRepeatedRequestsWithTheirOwnReceipts()
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var book = Protocol("book");
        var protocols = new[] { reserve, release, book };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindSagaRequest(p)));
        var process = new SequentialSaga<string>(SagaMetadata(), bindings)
            .Then(new("first"), reserve, release)
            .Then(new("second"), reserve, release)
            .CompleteWith(new("book"), book);
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        var plan = compiled.Plan!;
        var start = Start(plan, "order-1");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var decision = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        HashSet<EmissionId> emissions = [];
        foreach (var (name, input, output) in new[]
        {
            ("reserve", "order-1", "receipt/a"),
            ("reserve", "order-1", "receipt/b"),
            ("book", "order-1", "refused"),
            ("release", "receipt/b", "released/b"),
            ("release", "receipt/a", "released/a")
        })
        {
            var explain = ProcessExecutionExplainProjector.Project(compiled, decision);
            Assert.True(explain.IsSuccessful);
            Assert.NotNull(explain.Artifact!.Trace);
            var request = Assert.IsType<RequestEnvelope>(Assert.Single(decision.Emissions));
            Assert.Equal(name, request.Contract.Definition.DefinitionId.Value);
            Assert.Equal(StringValue(input), request.Payload);
            Assert.True(emissions.Add(request.Context.EmissionId));
            Assert.Contains(decision.Evidence.Trace, trace => trace.Kind == ProcessTraceEventKind.InteractionEmitted
                && trace.Emission == request.Context.EmissionId);
            Assert.True(bindings.TryResolve(request.Contract, out var binding));
            RequestTerminalOutcome outcome = name == "book"
                ? new RequestFailureOutcome(new("refused"), StringValue(output))
                : new RequestResultOutcome(new("committed"), StringValue(output));
            var target = Assert.IsType<ProcessTokenInteractionTarget>(request.ResponseTarget);
            var reply = new ReplyEnvelope(InteractionEnvelope.CurrentSchemaVersion,
                IncomingContext(plan, target.Continuation, target.Token, $"reply/{emissions.Count}", request.Context.EmissionId),
                binding!.FindReply(outcome.Id)!.Reply, request.Context.EmissionId, outcome);
            var state = decision.State;
            decision = ProcessReferenceInterpreter.Activate(plan, state,
                Activation(state, ProcessActivationCause.Interaction, start, inputs: [new(target, reply)]),
                RejectingHost.Instance);
        }
        Assert.Equal(ProcessActivationDisposition.Failed, decision.Disposition);
        Assert.Equal(ObservationValue.FromObject(SagaOutcome.Compensated), decision.State.Terminal.Detail?.Value?.Value);
        Assert.Empty(decision.Emissions);
    }

    [Fact]
    public void SagaForbidsAtomicScopesRestartAndDuplicateIdentities()
    {
        var protocol = Protocol("reserve");
        var catalog = new DurableRequestBindingCatalog([BindSagaRequest(protocol)]);
        Assert.Throws<ArgumentException>(() =>
            new SequentialSaga<string>(SagaMetadata().RequireAtomicity(ProcessIsolation.ReadCommitted), catalog));
        var restart = new ProcessAuthoringMetadata(new("shipping"), new("1"),
            ProcessRecoveryPolicy.RestartAttempt, Provenance());
        Assert.Throws<ArgumentException>(() => new SequentialSaga<string>(restart, catalog));
        var saga = new SequentialSaga<string>(SagaMetadata(), catalog);
        Assert.Throws<InvalidOperationException>(() => saga.CompleteWith(new("book"), protocol));
        saga.Then(new("reserve"), protocol, protocol);
        Assert.Throws<ArgumentException>(() => saga.Then(new("reserve"), protocol, protocol));
        Assert.Throws<ArgumentException>(() => saga.CompleteWith(new("reserve"), protocol));
        Assert.Throws<ArgumentException>(() => saga.Then(new("saga/rejected"), protocol, protocol));
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_SagaRecoversLostReversalBeforeReleasingInventory()
    {
        var (plan, bindings) = ShippingSaga();
        var adapter = new ShippingProvider(plan, true);
        var catalog = new DurableTaskSequentialProcessPlanCatalog([Physical(plan)],
            plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node =>
                bindings.TryResolve(node.Contract, out var binding) ? binding! : throw new InvalidOperationException()),
            operationAdapterCapabilities: new DurableOperationAdapterCatalog([adapter]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var worker = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            catalog, RejectingHost.Instance, adapter);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var start = Start(plan, "order-1", $"shipping/{Guid.NewGuid():N}");
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, timeout.Token);
        var completed = await client.WaitForInstanceCompletionAsync(scheduled.InstanceId,
            getInputsAndOutputs: true, timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(["reserve", "authorize", "book", "revoke", "release"], adapter.Calls);
        Assert.Equal(1, adapter.Lookups);
        Assert.Equal(OrchestrationRuntimeStatus.Failed, completed.RuntimeStatus);
        Assert.Contains(nameof(DurableTaskProcessFailedException), completed.FailureDetails?.ErrorType);
    }
}
