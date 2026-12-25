using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage.Processes;
using CanonicalProcessDefinition = Cohesive.Processes.IR.ProcessDefinition;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ProcessChildDurableOperationAdapterTests
{
    static readonly DateTimeOffset ObservedAtUtc =
        new(2026, 7, 31, 18, 0, 0, TimeSpan.Zero);

    static readonly InteractionAuthorityScope Authority =
        new("authority/process-child-adapter-tests", "tenant/cohesive");

    [Fact]
    public async Task Execute_InitializesExactChildDrivesWorkerRequestAndReturnsTruthfulTerminalOrigin()
    {
        var fixture = CreateFixture();
        var adapter = fixture.ChildAdapter();
        var invocation = Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1);

        var observation = await adapter.ExecuteAsync(fixture.Context, invocation);

        var completed = Assert.IsType<DurableOperationOutcomeObservation>(observation);
        var outcome = Assert.IsType<RequestResultOutcome>(completed.Outcome);
        Assert.Equal(new RequestTerminalOutcomeId("result"), outcome.Id);
        Assert.Equal(fixture.ParentRequest.Payload, outcome.Value);
        var origin = Assert.IsType<ProcessInteractionOrigin>(completed.ReplyOrigin);
        Assert.Equal(fixture.ChildPlan.DefinitionReference, origin.Definition);
        Assert.Equal(fixture.ChildTarget.Continuation, origin.Continuation);
        Assert.Equal(1, fixture.WorkerAdapter.ExecutionCalls);
        Assert.NotEqual(
            fixture.ParentRequest.Context.Provenance,
            fixture.ChildPlan.Document.Metadata.Provenance);

        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        var checkpoint = Assert.IsType<ProcessDurableStoreSnapshot>(inspected.Snapshot).Checkpoint;
        Assert.Equal(ExecutionTerminalOutcomeKind.Completed, checkpoint.Continuation.Terminal.Kind);
        Assert.All(checkpoint.Activations, receipt => Assert.Equal(
            fixture.ChildPlan.Document.Metadata.Provenance,
            receipt.Activation.Context.Provenance));
        var terminalReceipt = checkpoint.Activations[^1];
        var terminalTrace = terminalReceipt.Evidence.Trace[^1];
        Assert.Equal(terminalReceipt.Activation.Id, origin.Activation);
        Assert.Equal(terminalTrace.Token, origin.Token);
        Assert.Equal(terminalTrace.Node, origin.Node);
        Assert.Equal(terminalTrace.Node, origin.Outcome);
    }

    [Fact]
    public async Task Execute_RetryLoadsTerminalChildWithoutAnotherStartActivationOrWorkerDispatch()
    {
        var fixture = CreateFixture();
        var adapter = fixture.ChildAdapter();

        var first = await adapter.ExecuteAsync(
            fixture.Context,
            Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1));
        var before = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        var beforeCheckpoint = Assert.IsType<ProcessDurableStoreSnapshot>(before.Snapshot).Checkpoint;

        var replay = await adapter.ExecuteAsync(
            fixture.Context,
            Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 2));
        var after = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        var afterCheckpoint = Assert.IsType<ProcessDurableStoreSnapshot>(after.Snapshot).Checkpoint;

        Assert.Equal(first, replay);
        Assert.Equal(beforeCheckpoint.Start, afterCheckpoint.Start);
        Assert.Equal(beforeCheckpoint.Continuation.CompletedActivationCount, afterCheckpoint.Continuation.CompletedActivationCount);
        Assert.Equal(beforeCheckpoint.DurableOperations, afterCheckpoint.DurableOperations);
        Assert.Equal(1, fixture.WorkerAdapter.ExecutionCalls);
    }

    [Fact]
    public async Task Reconcile_DrivesSamePartiallyCompletedChildAndNeverRedispatchesWorkerRequest()
    {
        var fixture = CreateFixture();
        var bounded = fixture.ChildAdapter(new(
            maximumActivations: 1,
            maximumOperationAdvances: 1));
        var first = await bounded.ExecuteAsync(
            fixture.Context,
            Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1));

        var boundedFailure = Assert.IsType<DurableOperationFailureObservation>(first);
        Assert.Equal(
            ProcessChildDurableOperationDiagnosticCodes.DriveLimitExceeded,
            boundedFailure.Failure.Code);
        var partial = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        var partialCheckpoint = Assert.IsType<ProcessDurableStoreSnapshot>(partial.Snapshot).Checkpoint;
        Assert.Equal(1, partialCheckpoint.Continuation.CompletedActivationCount);
        Assert.Equal(DurableOperationStatus.Dispositioned, Assert.Single(partialCheckpoint.DurableOperations).Status);

        var reconciliation = await DurableOperationReferenceExecutor.ReconcileAsync(
            fixture.Context,
            ReconciliationState(fixture),
            fixture.ChildAdapter());

        var completed = Assert.IsType<DurableOperationReconciledOutcome>(reconciliation);
        Assert.Equal(new RequestTerminalOutcomeId("result"), completed.Outcome.Id);
        Assert.Equal(fixture.ChildTarget.Continuation, Assert.IsType<ProcessInteractionOrigin>(completed.ReplyOrigin).Continuation);
        Assert.Equal(1, fixture.WorkerAdapter.ExecutionCalls);
        var terminal = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(
            ExecutionTerminalOutcomeKind.Completed,
            Assert.IsType<ProcessDurableStoreSnapshot>(terminal.Snapshot).Checkpoint.Continuation.Terminal.Kind);
    }

    [Fact]
    public async Task Reconcile_AbsentChildProvesNotExecutedWithoutInitializingIt()
    {
        var fixture = CreateFixture();

        var reconciliation = await DurableOperationReferenceExecutor.ReconcileAsync(
            fixture.Context,
            ReconciliationState(fixture),
            fixture.ChildAdapter());

        Assert.IsType<DurableOperationConfirmedNotExecuted>(reconciliation);
        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(ProcessDurableRuntimeDisposition.NotFound, inspected.Disposition);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
    }

    [Fact]
    public async Task PreventChildStart_DoesNotConstructAnUnacquiredActivationHost()
    {
        var fixture = CreateFixture();
        var runtime = new ProcessDurableRuntime(new InMemoryProcessDurableStore(),
            activationHostFactory: _ => throw new InvalidOperationException("No worker was acquired."),
            options: new("worker/fenced-prevention", TimeSpan.FromMinutes(5)));
        var result = await runtime.PreventChildStartAsync(fixture.Context, fixture.ChildPlan,
            fixture.ParentRequest, PreventionContext(fixture), new("tests-parent-attempt-closed"));
        Assert.Equal(ProcessChildStartPreventionDisposition.Prevented, result.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, result.Snapshot!.Checkpoint.Continuation.Terminal.Kind);
        Assert.Empty(result.Snapshot.Checkpoint.Operations);
    }

    [Fact]
    public async Task PreventChildStart_AtomicallyPublishesReplayableCancelledCheckpoint()
    {
        var fixture = CreateFixture();
        var cancellation = PreventionContext(fixture);

        var prevented = await fixture.ChildRuntime.PreventChildStartAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ParentRequest,
            cancellation,
            new("tests-parent-attempt-closed"));
        var replayContext = OperationContext.Create(
            timeProvider: new FixedTimeProvider(ObservedAtUtc.AddMinutes(1)));
        var replayed = await fixture.ChildRuntime.PreventChildStartAsync(
            replayContext,
            fixture.ChildPlan,
            fixture.ParentRequest,
            cancellation,
            new("tests-parent-attempt-closed"));

        Assert.True(
            prevented.Disposition == ProcessChildStartPreventionDisposition.Prevented,
            string.Join(Environment.NewLine, prevented.Diagnostics.Select(static diagnostic =>
                $"{diagnostic.Code}: {diagnostic.Message} ({diagnostic.Location})")));
        Assert.Equal(ProcessChildStartPreventionDisposition.Replayed, replayed.Disposition);
        var checkpoint = Assert.IsType<ProcessDurableStoreSnapshot>(replayed.Snapshot).Checkpoint;
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, checkpoint.Continuation.Terminal.Kind);
        var cancellationReceipt = Assert.Single(checkpoint.Activations);
        Assert.Equal(ProcessActivationDisposition.Cancelled, cancellationReceipt.Disposition);
        Assert.Equal(cancellation.CommandId, Assert.Single(checkpoint.Control.Receipts).Command.Context.CommandId);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);

        var delayed = Assert.IsType<DurableOperationOutcomeObservation>(
            await fixture.ChildAdapter().ExecuteAsync(
                fixture.Context,
                Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1)));
        Assert.Equal(new RequestTerminalOutcomeId("child-cancelled"), delayed.Outcome.Id);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
    }

    [Fact]
    public async Task CancellationCapability_CancelsExactStartedChildAndReturnsAttributableClosure()
    {
        var fixture = CreateFixture();
        var exactStart = ProcessChildStartSemantics.Create(
            fixture.ParentRequest,
            fixture.ChildTarget,
            ObservedAtUtc);
        var initialized = await fixture.ChildRuntime.InitializeAsync(
            fixture.Context,
            fixture.ChildPlan,
            exactStart);
        Assert.Equal(ProcessDurableRuntimeDisposition.Applied, initialized.Disposition);

        var requestedAtUtc = ObservedAtUtc.AddMinutes(1);
        var cancellationContext = OperationContext.Create(
            timeProvider: new FixedTimeProvider(requestedAtUtc));
        var origin = Assert.IsType<ProcessInteractionOrigin>(fixture.ParentRequest.Context.Origin);
        var responseTarget = Assert.IsType<ProcessTokenInteractionTarget>(fixture.ParentRequest.ResponseTarget);
        var intent = new ProcessChildCancellationIntent(
            "child-cancellation/process-child-adapter-tests/started",
            origin.Definition,
            origin.Continuation,
            fixture.ChildTarget.OwnerToken,
            responseTarget.Token,
            origin.Node,
            "child/process-child-adapter-tests/started",
            fixture.ParentRequest.Context.EmissionId,
            fixture.ChildTarget.Definition,
            fixture.ChildTarget.Continuation,
            ProcessChildPurpose.Work);

        var closure = await fixture.ChildAdapter().CancelChildAsync(
            cancellationContext,
            fixture.ParentRequest,
            intent,
            new(
                "tests.process-child-adapter.lifecycle",
                fixture.ParentRequest.Context.AuthorityScope,
                "tests/parent-cancellation"),
            requestedAtUtc);

        Assert.Equal(intent.IntentId, closure.IntentId);
        Assert.Equal(fixture.ChildTarget.Continuation, closure.ChildContinuation);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, closure.Outcome);
        Assert.Equal(requestedAtUtc, closure.ObservedAtUtc);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
        var inspected = await fixture.ChildRuntime.InspectAsync(
            cancellationContext,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(
            ExecutionTerminalOutcomeKind.Cancelled,
            Assert.IsType<ProcessDurableStoreSnapshot>(inspected.Snapshot).Checkpoint.Continuation.Terminal.Kind);
    }

    [Fact]
    public async Task PreventChildStart_ExactOrdinaryInitializationWinningRaceIsReportedAsStarted()
    {
        var fixture = CreateFixture();
        var exactStart = ProcessChildStartSemantics.Create(
            fixture.ParentRequest,
            fixture.ChildTarget,
            ObservedAtUtc);
        var initialized = await fixture.ChildRuntime.InitializeAsync(
            fixture.Context,
            fixture.ChildPlan,
            exactStart);

        var prevention = await fixture.ChildRuntime.PreventChildStartAsync(
            OperationContext.Create(
                timeProvider: new FixedTimeProvider(ObservedAtUtc.AddMinutes(1))),
            fixture.ChildPlan,
            fixture.ParentRequest,
            PreventionContext(fixture),
            new("tests-parent-attempt-closed"));

        Assert.Equal(ProcessDurableRuntimeDisposition.Applied, initialized.Disposition);
        Assert.Equal(ProcessChildStartPreventionDisposition.ChildAlreadyStarted, prevention.Disposition);
        Assert.Equal(
            ExecutionTerminalOutcomeKind.None,
            Assert.IsType<ProcessDurableStoreSnapshot>(prevention.Snapshot).Checkpoint.Continuation.Terminal.Kind);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
    }

    [Fact]
    public async Task PreventChildStart_OrdinaryInitializationCancelledBeforeFirstActivationIsConclusiveReplay()
    {
        var fixture = CreateFixture();
        var exactStart = ProcessChildStartSemantics.Create(
            fixture.ParentRequest,
            fixture.ChildTarget,
            ObservedAtUtc);
        var initialized = await fixture.ChildRuntime.InitializeAsync(
            fixture.Context,
            fixture.ChildPlan,
            exactStart);
        var initial = Assert.IsType<ProcessDurableStoreSnapshot>(initialized.Snapshot);
        var cancellationContext = PreventionContext(fixture);
        var reason = new ProcessControlReason("tests-parent-attempt-closed");
        var cancel = new CancelProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            cancellationContext,
            new(initial.Checkpoint.ContinuationIdentity, initial.Checkpoint.Control.Revision),
            reason);
        var cancelledAtUtc = ObservedAtUtc.AddMinutes(1);
        var cancelled = await fixture.ChildRuntime.CancelAsync(
            OperationContext.Create(timeProvider: new FixedTimeProvider(cancelledAtUtc)),
            fixture.ChildPlan,
            cancel,
            new(
                fixture.ParentRequest.Context.AuthorityScope,
                fixture.ParentRequest.Context.CorrelationId,
                fixture.ParentRequest.Context.Delivery,
                fixture.ChildPlan.Document.Metadata.Provenance,
                causationId: fixture.ParentRequest.Context.EmissionId,
                ordering: fixture.ParentRequest.Context.Ordering));

        var replay = await fixture.ChildRuntime.PreventChildStartAsync(
            OperationContext.Create(
                timeProvider: new FixedTimeProvider(cancelledAtUtc.AddMinutes(1))),
            fixture.ChildPlan,
            fixture.ParentRequest,
            cancellationContext,
            reason);

        Assert.Equal(ProcessDurableRuntimeDisposition.Applied, cancelled.Disposition);
        Assert.Equal(ProcessChildStartPreventionDisposition.Replayed, replay.Disposition);
        var checkpoint = Assert.IsType<ProcessDurableStoreSnapshot>(replay.Snapshot).Checkpoint;
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, checkpoint.Continuation.Terminal.Kind);
        Assert.Single(checkpoint.Activations);
        Assert.Empty(checkpoint.DurableOperations);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
    }

    [Fact]
    public async Task PreventChildStart_AmbiguousCommittedPreventionReplaysAtLaterObservation()
    {
        var crash = new CrashOnce(
            ProcessStoreMutationKind.Initialize,
            ProcessStoreCrashPhase.AfterAtomicCommitBeforeReturn);
        var fixture = CreateFixture(
            store: new InMemoryProcessDurableStore(crash.ShouldCrash),
            maximumAmbiguousStoreMutationAttempts: 1);
        var cancellation = PreventionContext(fixture);

        var interrupted = await fixture.ChildRuntime.PreventChildStartAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ParentRequest,
            cancellation,
            new("tests-parent-attempt-closed"));
        var recovered = await fixture.ChildRuntime.PreventChildStartAsync(
            OperationContext.Create(
                timeProvider: new FixedTimeProvider(ObservedAtUtc.AddMinutes(1))),
            fixture.ChildPlan,
            fixture.ParentRequest,
            cancellation,
            new("tests-parent-attempt-closed"));

        Assert.Equal(ProcessChildStartPreventionDisposition.CommitOutcomeUnknown, interrupted.Disposition);
        Assert.Equal(ProcessChildStartPreventionDisposition.Replayed, recovered.Disposition);
        Assert.Equal(
            ExecutionTerminalOutcomeKind.Cancelled,
            Assert.IsType<ProcessDurableStoreSnapshot>(recovered.Snapshot).Checkpoint.Continuation.Terminal.Kind);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
        Assert.Equal(1, crash.CrashCount);
    }

    [Fact]
    public async Task PreventChildStart_DelayedExecuteWithStaleAbsentReadCannotInitializeOrRunChild()
    {
        var store = new PausedAbsentLoadStore(new InMemoryProcessDurableStore());
        var fixture = CreateFixture(store: store);
        var execute = fixture.ChildAdapter().ExecuteAsync(
            fixture.Context,
            Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1)).AsTask();
        await store.AbsentReadObserved;

        var prevented = await fixture.ChildRuntime.PreventChildStartAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ParentRequest,
            PreventionContext(fixture),
            new("tests-parent-attempt-closed"));
        store.ReleaseAbsentRead();
        var delayed = await execute;

        Assert.True(
            prevented.Disposition == ProcessChildStartPreventionDisposition.Prevented,
            string.Join(Environment.NewLine, prevented.Diagnostics.Select(static diagnostic =>
                $"{diagnostic.Code}: {diagnostic.Message} ({diagnostic.Location})")));
        var completed = Assert.IsType<DurableOperationOutcomeObservation>(delayed);
        Assert.Equal(new RequestTerminalOutcomeId("child-cancelled"), completed.Outcome.Id);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(
            ExecutionTerminalOutcomeKind.Cancelled,
            Assert.IsType<ProcessDurableStoreSnapshot>(inspected.Snapshot).Checkpoint.Continuation.Terminal.Kind);
    }

    [Fact]
    public async Task PreventChildStart_RejectsForeignAuthorityWithoutCreatingTombstone()
    {
        var fixture = CreateFixture();
        var exact = PreventionContext(fixture);
        var foreign = new ProcessControlCommandContext(
            exact.CommandId,
            exact.IdempotencyKey,
            exact.ProcessInstanceId,
            new(
                exact.Authorization.Actor,
                new("authority/foreign", "tenant/foreign"),
                exact.Authorization.EvidenceReference),
            exact.IssuedAtUtc,
            exact.Provenance);

        var rejected = await fixture.ChildRuntime.PreventChildStartAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ParentRequest,
            foreign,
            new("tests-parent-attempt-closed"));

        Assert.Equal(ProcessChildStartPreventionDisposition.Incompatible, rejected.Disposition);
        Assert.Contains(
            rejected.Diagnostics,
            static diagnostic => diagnostic.Code == ProcessChildDurableOperationDiagnosticCodes.ChildIncompatible);
        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(ProcessDurableRuntimeDisposition.NotFound, inspected.Disposition);
    }

    [Fact]
    public async Task Execute_UnknownCommittedInitializationIsAmbiguousAndReconciliationDrivesExactChild()
    {
        var crash = new CrashOnce(
            ProcessStoreMutationKind.Initialize,
            ProcessStoreCrashPhase.AfterAtomicCommitBeforeReturn);
        var fixture = CreateFixture(
            store: new InMemoryProcessDurableStore(crash.ShouldCrash),
            maximumAmbiguousStoreMutationAttempts: 1);
        var adapter = fixture.ChildAdapter();

        var interrupted = Assert.IsType<DurableOperationFailureObservation>(
            await adapter.ExecuteAsync(
                fixture.Context,
                Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1)));
        var committed = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);

        Assert.Equal(DurableOperationFailurePhase.PostCommitPreAcknowledgement, interrupted.Failure.Phase);
        Assert.Equal(DurableOperationEffectEvidence.Ambiguous, interrupted.Failure.EffectEvidence);
        Assert.Equal(DurableOperationFailureDisposition.Retryable, interrupted.Failure.Disposition);
        Assert.Equal(ProcessChildDurableOperationDiagnosticCodes.ChildRuntimeRejected, interrupted.Failure.Code);
        Assert.Equal(ProcessDurableRuntimeDisposition.Replayed, committed.Disposition);
        Assert.Empty(Assert.IsType<ProcessDurableStoreSnapshot>(committed.Snapshot).Checkpoint.Activations);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);

        var reconciled = Assert.IsType<DurableOperationReconciledOutcome>(
            await DurableOperationReferenceExecutor.ReconcileAsync(
                fixture.Context,
                ReconciliationState(fixture, interrupted),
                adapter));
        var origin = Assert.IsType<ProcessInteractionOrigin>(reconciled.ReplyOrigin);
        var terminal = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);

        Assert.Equal(new RequestTerminalOutcomeId("result"), reconciled.Outcome.Id);
        Assert.Equal(fixture.ChildTarget.Continuation, origin.Continuation);
        Assert.Equal(ExecutionTerminalOutcomeKind.Completed, Assert.IsType<ProcessDurableStoreSnapshot>(
            terminal.Snapshot).Checkpoint.Continuation.Terminal.Kind);
        Assert.Equal(1, fixture.WorkerAdapter.ExecutionCalls);
        Assert.Equal(1, crash.CrashCount);
    }

    [Fact]
    public async Task Execute_PreExistingIncompatibleChildReturnsTerminalNotExecutedEvidence()
    {
        var fixture = CreateFixture();
        var incompatibleStart = new ProcessStartReceipt(
            new ProcessStartRequest(
                ProcessStartRequest.CurrentSchemaVersion,
                fixture.ChildPlan.DefinitionReference,
                new(
                    new("process-child-start/pre-existing"),
                    new("process-child-start/pre-existing"),
                    fixture.ChildTarget.Continuation.ProcessInstanceId,
                    new(
                        "tests.process-child-adapter",
                        Authority,
                        "tests/process-child-adapter/pre-existing"),
                    ObservedAtUtc,
                    Provenance("pre-existing")),
                fixture.ChildTarget.Continuation,
                DurableOperationTestFixture.StringValue("different-input")),
            ObservedAtUtc);
        var initialized = await fixture.ChildRuntime.InitializeAsync(
            fixture.Context,
            fixture.ChildPlan,
            incompatibleStart);
        Assert.Equal(ProcessDurableRuntimeDisposition.Applied, initialized.Disposition);
        var before = Assert.IsType<ProcessDurableStoreSnapshot>(initialized.Snapshot);

        var observation = await fixture.ChildAdapter().ExecuteAsync(
            fixture.Context,
            Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1));

        var failure = Assert.IsType<DurableOperationFailureObservation>(observation).Failure;
        Assert.Equal(ProcessChildDurableOperationDiagnosticCodes.ChildIncompatible, failure.Code);
        Assert.Equal(DurableOperationFailurePhase.PreCall, failure.Phase);
        Assert.Equal(DurableOperationEffectEvidence.NotExecuted, failure.EffectEvidence);
        Assert.Equal(DurableOperationFailureDisposition.Terminal, failure.Disposition);
        var after = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(before, Assert.IsType<ProcessDurableStoreSnapshot>(after.Snapshot));
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
    }

    [Fact]
    public async Task Execute_UnresolvedChildOperationIsReconciledOnceAndDoesNotStarveLaterOperation()
    {
        var workerContracts = DurableOperationTestFixture.Create(
            retry: RequestRetrySemantics.ReconcileBeforeRetry,
            unresolvedOutcome: RequestResolutionSemantics.Reconcile);
        var workerAdapter = new FirstUnresolvedThenEchoWorkerAdapter(workerContracts.RequestContract);
        var fixture = CreateFixture(
            workerContracts: workerContracts,
            workerAdapter: workerAdapter,
            parallelWorkerRequests: true);
        var adapter = fixture.ChildAdapter(new(
            maximumActivations: 8,
            maximumOperationAdvances: 8));

        var observation = await adapter.ExecuteAsync(
            fixture.Context,
            Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1));

        var failure = Assert.IsType<DurableOperationFailureObservation>(observation).Failure;
        Assert.Equal(ProcessChildDurableOperationDiagnosticCodes.ChildBlocked, failure.Code);
        Assert.Equal(2, workerAdapter.ExecutionCalls);
        Assert.Equal(1, workerAdapter.ReconciliationCalls);
        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        var operations = Assert.IsType<ProcessDurableStoreSnapshot>(inspected.Snapshot)
            .Checkpoint.DurableOperations;
        Assert.Equal(2, operations.Length);
        Assert.Contains(operations, static operation =>
            operation.Status == DurableOperationStatus.ReconciliationRequired);
        Assert.Contains(operations, static operation =>
            operation.Status == DurableOperationStatus.Dispositioned);
    }

    [Fact]
    public void RegistrationRejectsUnprojectableFailureSchema()
    {
        var fixture = CreateFixture();
        // Valid portable IR can still require a custom adapter. Neither the child's
        // string result nor a lifecycle enum supplies this boolean cancellation payload.
        var contracts = DurableOperationTestFixture.Create(retry: RequestRetrySemantics.ReconcileBeforeRetry,
            supportsChildOutcomes: true, childCancellationContract: new(new ScalarTypeRef(ScalarTypeKind.Bool)));
        var (parent, _) = ParentRequest(contracts, fixture.ChildPlan);
        var error = Assert.Throws<ArgumentException>(() => new ProcessChildDurableOperationAdapter(
            fixture.ChildRuntime, new FixedPlanResolver(fixture.ChildPlan), parent));
        Assert.Contains("partition", error.Message);
        Assert.Contains("schemas", error.Message);
    }

    [Fact]
    public async Task RegistrationRejectsInexactPlanBeforeCreatingChild()
    {
        var fixture = CreateFixture();
        var wrongPlan = CompileWorkerPlan(
            fixture.WorkerContracts,
            definitionId: "process/worker/wrong-plan");
        var error = Assert.Throws<ArgumentException>(() => new ProcessChildDurableOperationAdapter(
            fixture.ChildRuntime, new FixedPlanResolver(wrongPlan), fixture.ParentPlan));
        Assert.Contains("partition", error.Message);
        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(ProcessDurableRuntimeDisposition.NotFound, inspected.Disposition);
    }

    [Fact]
    public async Task Execute_CausalCancellationPropagatesWithoutCreatingChild()
    {
        var fixture = CreateFixture();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var cancelledContext = fixture.Context.WithCancellationToken(cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fixture.ChildAdapter().ExecuteAsync(
                cancelledContext,
                Invocation(fixture.ParentRequest, fixture.ParentContracts.Binding, ordinal: 1)));

        var inspected = await fixture.ChildRuntime.InspectAsync(
            fixture.Context,
            fixture.ChildPlan,
            fixture.ChildTarget.Continuation);
        Assert.Equal(ProcessDurableRuntimeDisposition.NotFound, inspected.Disposition);
        Assert.Equal(0, fixture.WorkerAdapter.ExecutionCalls);
    }

    static Fixture CreateFixture(
        IProcessDurableStore? store = null,
        int maximumAmbiguousStoreMutationAttempts = 3,
        DurableOperationTestFixture? workerContracts = null,
        ICountingWorkerAdapter? workerAdapter = null,
        bool parallelWorkerRequests = false)
    {
        workerContracts ??= DurableOperationTestFixture.Create();
        var parentContracts = DurableOperationTestFixture.Create(
            retry: RequestRetrySemantics.ReconcileBeforeRetry,
            supportsChildOutcomes: true);
        var childPlan = parallelWorkerRequests
            ? CompileParallelWorkerPlan(workerContracts, "process/worker/index-shards")
            : CompileWorkerPlan(workerContracts, "process/worker/index-shard");
        var (parent, parentRequest) = ParentRequest(parentContracts, childPlan);
        var childTarget = Assert.IsType<ProcessChildRequestTarget>(parentRequest.ChildTarget);
        store ??= new InMemoryProcessDurableStore();
        workerAdapter ??= new EchoWorkerAdapter(workerContracts.RequestContract);
        var runtime = new ProcessDurableRuntime(
            store,
            RejectingHost.Instance,
            new(
                workerId: "worker/process-child-adapter-tests",
                workerLease: TimeSpan.FromMinutes(5),
                maxAmbiguousStoreMutationAttempts: maximumAmbiguousStoreMutationAttempts),
            bindingResolver: new ExactBindingResolver(workerContracts.Binding),
            operationAdapterResolver: new ExactAdapterResolver(workerAdapter));
        return new(
            workerContracts,
            parentContracts,
            parent,
            childPlan,
            childTarget,
            parentRequest,
            runtime,
            workerAdapter,
            Context());
    }

    static CompiledProcessPlan CompileWorkerPlan(
        DurableOperationTestFixture workerContracts,
        string definitionId)
    {
        ValueBindingId result = new("worker.result");
        ValueBindingId failure = new("worker.failure");
        CanonicalProcessDefinition definition = new(
            DurableOperationTestFixture.StringContract,
            DurableOperationTestFixture.StringContract,
            new("work"),
            [
                new RequestProcessNode(
                    new("work"),
                    workerContracts.RequestContract,
                    Expr.BoundValue(ProcessBindingIds.Input),
                    [
                        new(
                            new("worker/result"),
                            new("result"),
                            new(
                                new(new("edge/worker-result"), new("return")),
                                new(result, DurableOperationTestFixture.StringContract))),
                        new(
                            new("worker/failure"),
                            new("failure"),
                            new(
                                new(new("edge/worker-failure"), new("fail")),
                                new(failure, DurableOperationTestFixture.StringContract)))
                    ]),
                new ReturnProcessNode(new("return"), Expr.BoundValue(result)),
                new FailProcessNode(new("fail"), Expr.BoundValue(failure))
            ],
            ProcessRecoveryPolicy.ContinueAttempt);
        var document = ProcessDefinitionDocuments.Create(
            new(definitionId),
            new("revision/1"),
            definition,
            Provenance("child"));
        var compilation = ProcessStaticCompiler.Compile(
            document,
            new ProcessDefinitionValidationContext(interactionContracts: workerContracts.Catalog));
        Assert.True(
            compilation.IsSuccessful,
            DurableOperationTestFixture.FormatDiagnostics(compilation.Validation));
        return Assert.IsType<CompiledProcessPlan>(compilation.Plan);
    }

    static CompiledProcessPlan CompileParallelWorkerPlan(
        DurableOperationTestFixture workerContracts,
        string definitionId)
    {
        CanonicalProcessDefinition definition = new(
            DurableOperationTestFixture.StringContract,
            DurableOperationTestFixture.StringContract,
            new("fork"),
            [
                new ForkProcessNode(
                    new("fork"),
                    [
                        new(new("branch/a"), new(new("edge/fork-a"), new("work/a"))),
                        new(new("branch/b"), new(new("edge/fork-b"), new("work/b")))
                    ],
                    new("join")),
                WorkerRequest(nodeId: "work/a", payload: "a"),
                WorkerRequest(nodeId: "work/b", payload: "b"),
                new JoinProcessNode(
                    new("join"),
                    new("fork"),
                    new(
                        ProcessJoinMode.All,
                        requiredCount: 0,
                        ProcessJoinFailurePolicy.FailFast,
                        ProcessJoinCancellationPolicy.AwaitRemaining,
                        ProcessJoinCompletionOrder.Unobservable,
                        ProcessJoinTieBreak.BranchIdentity),
                    new(new("edge/join-return"), new("return"))),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ],
            ProcessRecoveryPolicy.ContinueAttempt);
        var document = ProcessDefinitionDocuments.Create(
            new(definitionId),
            new("revision/1"),
            definition,
            Provenance("child"));
        var compilation = ProcessStaticCompiler.Compile(
            document,
            new ProcessDefinitionValidationContext(interactionContracts: workerContracts.Catalog));
        Assert.True(
            compilation.IsSuccessful,
            DurableOperationTestFixture.FormatDiagnostics(compilation.Validation));
        return Assert.IsType<CompiledProcessPlan>(compilation.Plan);

        RequestProcessNode WorkerRequest(string nodeId, string payload) => new(
            new(nodeId),
            workerContracts.RequestContract,
            Expr.Const(payload),
            [
                new(
                    new($"{nodeId}/result"),
                    new("result"),
                    new(
                        new(new($"edge/{nodeId}-result"), new("join")),
                        new(new($"{nodeId}.result"), DurableOperationTestFixture.StringContract))),
                new(
                    new($"{nodeId}/failure"),
                    new("failure"),
                    new(
                        new(new($"edge/{nodeId}-failure"), new("join")),
                        new(new($"{nodeId}.failure"), DurableOperationTestFixture.StringContract)))
            ]);
    }

    // Obtain the actual request and wait identity instead of inventing a parent envelope.
    static (CompiledProcessPlan Parent, RequestEnvelope Request) ParentRequest(
        DurableOperationTestFixture contracts, CompiledProcessPlan child)
    {
        ProcessChildOutcomeMapping mapping = new(new("result"), new("failure"), new("child-cancelled"), new("child-terminated"));
        var text = DurableOperationTestFixture.StringContract;
        CanonicalProcessDefinition definition = new(text, text, new("partition"),
        [
            new InvokeProcessProcessNode(new("partition"), child.DefinitionReference, contracts.RequestContract,
                mapping, Expr.BoundValue(ProcessBindingIds.Input), ProcessChildPurpose.Work,
                ProcessChildCancellationPolicy.Propagate,
                [Branch(mapping.Completed, "done"), Branch(mapping.Failed, "fail"),
                    Branch(mapping.Cancelled, "fail"), Branch(mapping.Terminated, "fail")]),
            new ReturnProcessNode(new("done"), Expr.Const("done")),
            new FailProcessNode(new("fail"), Expr.Const("failed"))
        ], ProcessRecoveryPolicy.ContinueAttempt);
        var document = ProcessDefinitionDocuments.Create(new("process/coordinator"), new("revision/1"), definition, Provenance("parent"));
        var compiled = ProcessStaticCompiler.Compile(document,
            new ProcessDefinitionValidationContext(definitions: [child.DefinitionLink], interactionContracts: contracts.Catalog));
        Assert.True(compiled.IsSuccessful, DurableOperationTestFixture.FormatDiagnostics(compiled.Validation));
        var parent = compiled.Plan!;
        var initial = ProcessReferenceInterpreter.Create(parent,
            new ProcessContinuationIdentity(new("process-instance/coordinator"), new("process-attempt/coordinator/1")),
            DurableOperationTestFixture.StringValue("partition/a"));
        var started = ProcessReferenceInterpreter.Activate(parent, initial,
            new ProcessActivation(new("activation/coordinator/1"), ProcessActivationCause.Start, ObservedAtUtc,
                new(Authority, new("correlation/process-child-adapter-tests"),
                    new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit),
                    Provenance("parent"))), RejectingHost.Instance);
        return (parent, Assert.IsType<RequestEnvelope>(Assert.Single(started.Emissions)));

        static ProcessRequestOutcomeBranch Branch(RequestTerminalOutcomeId id, string target) =>
            new(new("branch/" + id.Value), id, new(new(new("edge/" + id.Value), new(target))));
    }

    static DurableOperationInvocation Invocation(
        RequestEnvelope request,
        DurableRequestBinding binding,
        int ordinal)
    {
        var fixture = DurableOperationTestFixture.Create(
            retry: RequestRetrySemantics.ReconcileBeforeRetry,
            supportsChildOutcomes: true);
        var validation = fixture.Executor.TryCreate(
            request,
            binding,
            ObservedAtUtc,
            out var created);
        Assert.True(validation.IsValid, DurableOperationTestFixture.FormatDiagnostics(validation));
        var claimed = fixture.Executor.Claim(
            Assert.IsType<DurableOperationState>(created),
            new($"operation-attempt/parent/{ordinal}"),
            "worker/parent",
            ObservedAtUtc);
        var claim = Assert.IsType<DurableOperationClaim>(claimed.Claim);
        var dispatched = fixture.Executor.BeginDispatch(
            claimed.State,
            claim.AttemptId,
            claim.Fence,
            ObservedAtUtc);
        return Assert.IsType<DurableOperationInvocation>(dispatched.Invocation);
    }

    static DurableOperationState ReconciliationState(
        Fixture fixture,
        DurableOperationFailureObservation? observation = null)
    {
        var validation = fixture.ParentContracts.Executor.TryCreate(
            fixture.ParentRequest,
            fixture.ParentContracts.Binding,
            ObservedAtUtc,
            out var created);
        Assert.True(validation.IsValid, DurableOperationTestFixture.FormatDiagnostics(validation));
        var claimed = fixture.ParentContracts.Executor.Claim(
            Assert.IsType<DurableOperationState>(created),
            new("operation-attempt/parent/failed"),
            "worker/parent",
            ObservedAtUtc);
        var claim = Assert.IsType<DurableOperationClaim>(claimed.Claim);
        var dispatched = fixture.ParentContracts.Executor.BeginDispatch(
            claimed.State,
            claim.AttemptId,
            claim.Fence,
            ObservedAtUtc);
        var failed = fixture.ParentContracts.Executor.RecordObservation(
            dispatched.State,
            claim.AttemptId,
            claim.Fence,
            observation ?? new DurableOperationFailureObservation(new(
                DurableOperationFailurePhase.InCall,
                DurableOperationEffectEvidence.Ambiguous,
                DurableOperationFailureDisposition.Retryable,
                "tests.parent-outcome-ambiguous")),
            ObservedAtUtc);
        Assert.Equal(DurableOperationRecoveryRequirement.Reconcile, failed.State.RecoveryRequirement);
        return failed.State;
    }

    static OperationContext Context() =>
        OperationContext.Create(timeProvider: new FixedTimeProvider(ObservedAtUtc));

    static ProcessControlCommandContext PreventionContext(Fixture fixture) =>
        new(
            new("control/process-child-adapter-tests/prevent-start"),
            new("idempotency/process-child-adapter-tests/prevent-start"),
            fixture.ChildTarget.Continuation.ProcessInstanceId,
            new(
                "tests.process-child-adapter.lifecycle",
                fixture.ParentRequest.Context.AuthorityScope,
                "tests/parent-attempt-closed"),
            ObservedAtUtc,
            fixture.ParentRequest.Context.Provenance);

    static ExecutionProvenance Provenance(string role) =>
        new(
            new("process-child-adapter-tests", "1"),
            new($"tests/execution-kernel/process-child-adapter/{role}"),
            DocumentOrigin.Generated);

    sealed record Fixture(
        DurableOperationTestFixture WorkerContracts,
        DurableOperationTestFixture ParentContracts,
        CompiledProcessPlan ParentPlan,
        CompiledProcessPlan ChildPlan,
        ProcessChildRequestTarget ChildTarget,
        RequestEnvelope ParentRequest,
        ProcessDurableRuntime ChildRuntime,
        ICountingWorkerAdapter WorkerAdapter,
        OperationContext Context)
    {
        internal ProcessChildDurableOperationAdapter ChildAdapter(
            ProcessChildDurableOperationAdapterOptions? options = null) =>
            new(
                ChildRuntime,
                new FixedPlanResolver(ChildPlan),
                ParentPlan,
                options);
    }

    sealed class FixedPlanResolver(CompiledProcessPlan plan) : IProcessChildPlanResolver
    {
        public bool TryResolve(
            ExecutionDefinitionReference definition,
            out CompiledProcessPlan? resolved)
        {
            resolved = plan;
            return true;
        }
    }

    sealed class ExactBindingResolver(DurableRequestBinding binding) : IDurableRequestBindingResolver
    {
        public bool TryResolve(RequestEnvelope request, out DurableRequestBinding? resolved)
        {
            resolved = request.Contract == binding.Request ? binding : null;
            return resolved is not null;
        }
    }

    sealed class ExactAdapterResolver(IDurableOperationAdapter adapter) : IDurableOperationAdapterResolver
    {
        public bool TryResolve(RequestEnvelope request, out IDurableOperationAdapter? resolved)
        {
            resolved = adapter.Capabilities.Supports(request.Contract) ? adapter : null;
            return resolved is not null;
        }
    }

    sealed class PausedAbsentLoadStore(IProcessDurableStore inner) : IProcessDurableStore
    {
        readonly TaskCompletionSource absentReadObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource releaseAbsentRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int pauseNextAbsentRead = 1;

        internal Task AbsentReadObserved => absentReadObserved.Task;

        public ProcessDurableStoreCapabilities Capabilities => inner.Capabilities;

        internal void ReleaseAbsentRead() => releaseAbsentRead.TrySetResult();

        public async Task<ProcessDurableStoreSnapshot?> LoadAsync(
            OperationContext context,
            ProcessInstanceId instanceId)
        {
            var snapshot = await inner.LoadAsync(context, instanceId);
            if (snapshot is null && Interlocked.Exchange(ref pauseNextAbsentRead, 0) == 1)
            {
                absentReadObserved.TrySetResult();
                await releaseAbsentRead.Task.WaitAsync(context.CancellationToken);
            }
            return snapshot;
        }

        public Task<ProcessStoreMutationResult> InitializeAsync(
            OperationContext context,
            ProcessCommitId commitId,
            ProcessDurableCheckpoint checkpoint) =>
            inner.InitializeAsync(context, commitId, checkpoint);

        public Task<ProcessStoreMutationResult> AdmitInputAsync(
            OperationContext context,
            ProcessInstanceId instanceId,
            ProcessActivationInput input,
            DateTimeOffset admittedAtUtc) =>
            inner.AdmitInputAsync(context, instanceId, input, admittedAtUtc);

        public Task<ProcessStoreMutationResult> AcquireWorkerAsync(
            OperationContext context,
            ProcessInstanceId instanceId,
            ProcessStorageRevision expectedRevision,
            string owner,
            TimeSpan leaseDuration,
            DateTimeOffset observedAtUtc) =>
            inner.AcquireWorkerAsync(
                context,
                instanceId,
                expectedRevision,
                owner,
                leaseDuration,
                observedAtUtc);

        public Task<ProcessStoreMutationResult> RenewWorkerAsync(
            OperationContext context,
            ProcessInstanceId instanceId,
            string owner,
            ProcessWorkerFence fence,
            TimeSpan leaseDuration,
            DateTimeOffset observedAtUtc) =>
            inner.RenewWorkerAsync(
                context,
                instanceId,
                owner,
                fence,
                leaseDuration,
                observedAtUtc);

        public Task<ProcessStoreMutationResult> CommitAsync(
            OperationContext context,
            ProcessDurableCommit commit) =>
            inner.CommitAsync(context, commit);
    }

    internal interface ICountingWorkerAdapter : IDurableOperationAdapter
    {
        int ExecutionCalls { get; }

        int ReconciliationCalls { get; }
    }

    internal sealed class EchoWorkerAdapter(RequestContractReference request) : ICountingWorkerAdapter
    {
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            DurableOperationReconciliationCapability.Supported,
            [request]);

        public int ExecutionCalls { get; private set; }

        public int ReconciliationCalls { get; private set; }

        public ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation)
        {
            context.ThrowIfCancellationRequested();
            ExecutionCalls++;
            return ValueTask.FromResult<DurableOperationAttemptObservation>(
                new DurableOperationOutcomeObservation(
                    new RequestResultOutcome(new("result"), invocation.Request.Payload)));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request)
        {
            context.ThrowIfCancellationRequested();
            ReconciliationCalls++;
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(new DurableOperationUnresolved());
        }
    }

    sealed class FirstUnresolvedThenEchoWorkerAdapter(RequestContractReference request)
        : ICountingWorkerAdapter
    {
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            DurableOperationReconciliationCapability.Supported,
            [request]);

        public int ExecutionCalls { get; private set; }

        public int ReconciliationCalls { get; private set; }

        public ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation)
        {
            context.ThrowIfCancellationRequested();
            ExecutionCalls++;
            return ValueTask.FromResult<DurableOperationAttemptObservation>(ExecutionCalls == 1
                ? new DurableOperationFailureObservation(new(
                    DurableOperationFailurePhase.PostCommitPreAcknowledgement,
                    DurableOperationEffectEvidence.Ambiguous,
                    DurableOperationFailureDisposition.Retryable,
                    "tests.worker.first-outcome-ambiguous"))
                : new DurableOperationOutcomeObservation(
                    new RequestResultOutcome(new("result"), invocation.Request.Payload)));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request)
        {
            context.ThrowIfCancellationRequested();
            ReconciliationCalls++;
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(
                new DurableOperationUnresolved());
        }
    }

    sealed class RejectingHost : IProcessReferenceHost
    {
        internal static RejectingHost Instance { get; } = new();

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            throw new InvalidOperationException($"Unexpected Transition invocation at '{invocation.Node.Value}'.");

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            throw new InvalidOperationException($"Unexpected Relation evaluation at '{evaluation.Node.Value}'.");

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException($"Unexpected Signal resolution at '{resolution.Node.Value}'.");
    }

    sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    sealed class CrashOnce(
        ProcessStoreMutationKind mutation,
        ProcessStoreCrashPhase phase)
    {
        bool crashed;

        internal int CrashCount { get; private set; }

        internal bool ShouldCrash(ProcessStoreCrashContext context)
        {
            if (crashed || context.MutationKind != mutation || context.Phase != phase)
            {
                return false;
            }

            crashed = true;
            CrashCount++;
            return true;
        }
    }
}
