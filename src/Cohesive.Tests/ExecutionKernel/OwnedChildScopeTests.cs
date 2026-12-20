using Cohesive.Tests.Postgres;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Model.Authoring;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;
using Cohesive.Storage.Processes;
using static Cohesive.Tests.ExecutionKernel.DurableTaskSequentialProcessInterpreterTests;

namespace Cohesive.Tests.ExecutionKernel;

[Collection(nameof(DurableTaskSequentialProcessInterpreterTests))]
public sealed class OwnedChildScopeTests
{
    static readonly ValueContract Text = new(new ScalarTypeRef(ScalarTypeKind.String));
    static readonly ValueContract Checks = new(Text.Type!, cardinality: FieldCardinality.Many);

    enum StopAt { None, ChildSettlement, ParentFinalization }

    sealed record Fixture(CompiledProcessPlan Plan, CompiledProcessPlan Child, CompiledProcessPlan Finalizer,
        DurableRequestBinding CheckBinding, DurableRequestBinding FinalizerBinding,
        CompiledProcessPlan? ChildClose, DurableRequestBinding? ChildCloseBinding, DurableRequestBinding? Gate)
    {
        public DurableTaskSequentialProcessStart NewStart() => Start(Plan, PortableValue.Concrete(Checks,
            ObservationValue.FromImmutableArray([ObservationValue.FromString("insurance"),
                ObservationValue.FromString("permit"), ObservationValue.FromString("vehicle")])),
            $"carrier/{Guid.NewGuid():N}");
    }

    internal static CompiledProcessPlan ParentPlan() => Create().Plan;

    static Fixture Create(bool pause = false, bool reject = false, bool wrongAttempt = false, StopAt stop = StopAt.None)
    {
        var provenance = ProcessControlTestFixture.Provenance();
        var policy = ProcessInvocationResponsePolicy.ReconciledJoin(TimeSpan.FromDays(30));
        var gate = stop == StopAt.None ? null : DurableOperationTestFixture.Create();
        var childClose = stop == StopAt.ChildSettlement ? Finalizer<string>("check-withdraw", Text, gate) : null;
        var close = Finalizer<string[]>("withdraw", Checks, stop == StopAt.ParentFinalization ? gate : null);

        // The extra request lets the test stop the worker on an actual durable activity.
        // Its position determines whether the parent still owes closure or only its own acknowledgement.
        ProcessInvocationProtocol<ProcessCancellationFinalizationInput<T>, ProcessCancellationAcknowledgement>
            Finalizer<T>(string name, ValueContract input, DurableOperationTestFixture? barrier)
        {
            var id = "carrier/" + name;
            var entry = barrier is null ? "ack" : "confirm";
            return ProcessAuthoring.Create<ProcessCancellationFinalizationInput<T>, ProcessCancellationAcknowledgement>(
                new(new(id), new("1"), new(entry), ProcessRecoveryPolicy.ContinueAttempt, provenance),
                ProcessCancellationFinalizationContracts.Input(input), ProcessCancellationFinalizationContracts.Acknowledgement,
                p =>
                {
                    if (barrier != null)
                    {
                        p.Request(new("confirm"), barrier.RequestContract, p.Constant(name), [
                            new(new("confirmed"), new("result"), new(p.Edge(new("confirm"), "success", new("ack")))),
                            new(new("denied"), new("failure"), new(p.Edge(new("confirm"), "failure", new("reject"))))
                        ]);
                    }
                    var ack = p.CanonicalValue<ProcessCancellationAcknowledgement>(
                        new CallExpr(ExprFunctionNames.Object,
                            [Expr.Const("attemptId"), wrongAttempt ? Expr.Const("another-attempt")
                                : Expr.Field(ProcessBindingIds.Input, "cancellation.attemptId")],
                            ProcessCancellationFinalizationContracts.Acknowledgement.Type),
                        ProcessCancellationFinalizationContracts.Acknowledgement);
                    p.Return(new("ack"), ack);
                    if (barrier != null)
                        p.Fail(new("reject"), ack);
                })
                .InvocationProtocol(new(id + "/request"), new("1"), policy, provenance);
        }

        var check = ProcessAuthoring.Create<string, string>(
            new(new("carrier/check"), new("1"), new("result"), ProcessRecoveryPolicy.ContinueAttempt, provenance),
            p =>
            {
                if (childClose != null)
                    p.OnCancellation(new("close-check"), childClose);
                if (pause)
                {
                    p.Timer(new("result"), p.CanonicalValue<DateTimeOffset>(
                        Expr.Const(ObservationValue.FromDateTimeOffset(new(2126, 1, 1, 0, 0, 0, TimeSpan.Zero))),
                        new(new ScalarTypeRef(ScalarTypeKind.Instant))),
                        p.Edge(new("result"), "elapsed", new("done")));
                    p.Return(new("done"), p.Input.Value);
                }
                else if (reject)
                    p.Fail(new("result"), p.Constant("denied"));
                else
                    p.Return(new("result"), p.Input.Value);
            })
            .InvocationProtocol(new("carrier/check/request"), new("1"), policy, provenance);
        var parent = ProcessAuthoring.Create<string[], string>(
            new(new("carrier/checks"), new("1"), new("checks"), ProcessRecoveryPolicy.ContinueAttempt, provenance),
            Checks, Text, p =>
            {
                p.OnCancellation(new("withdraw"), close);
                var item = p.Output<string>(new ValueBindingId("check"), Text);
                p.ForEachPartition(new("checks"), p.Input.Value, item, item.Value,
                    check.Process.Reference, check.Request, check.OutcomeMapping, item.Value,
                    new ProcessWorkLimits(3, 2, 2), ProcessPartitionFailurePolicy.AwaitAll, null, [],
                    ProcessChildCancellationPolicy.Propagate,
                    p.Edge(new("checks"), "completed", new("approved")),
                    p.Edge(new("checks"), "failed", new("denied")));
                p.Return(new("approved"), p.Constant("approved"));
                p.Fail(new("denied"), p.Constant("denied"));
            });
        List<ExecutionDefinitionDocument> documents = [.. check.Documents, .. close.Documents];
        if (childClose != null)
            documents.AddRange(childClose.Documents);
        if (gate != null)
            documents.AddRange([gate.RequestDocument, gate.ResultReplyDocument, gate.FailureReplyDocument]);
        var valid = InteractionContractCatalog.TryCreate([.. documents], out var catalog);
        Assert.True(valid.IsValid, Format(valid.Diagnostics));
        var compiledClose = childClose?.Process.Compile(new ProcessDefinitionValidationContext(interactionContracts: catalog));
        if (compiledClose != null)
            Assert.True(compiledClose.IsSuccessful, Format(compiledClose.Validation.Diagnostics));
        var childFinalizer = compiledClose?.Plan;
        var childContext = new ProcessDefinitionValidationContext(
            definitions: childFinalizer == null ? [] : [childFinalizer.DefinitionLink], interactionContracts: catalog);
        var child = check.Process.Compile(childContext);
        var finalizer = close.Process.Compile(childContext);
        Assert.True(child.IsSuccessful, Format(child.Validation.Diagnostics));
        Assert.True(finalizer.IsSuccessful, Format(finalizer.Validation.Diagnostics));
        var compiled = parent.Compile(new ProcessDefinitionValidationContext(
            definitions: [child.Plan!.DefinitionLink, finalizer.Plan!.DefinitionLink,
                .. childFinalizer == null ? [] : new[] { childFinalizer.DefinitionLink }], interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        return new(compiled.Plan!, child.Plan, finalizer.Plan, Bind(check, "result"),
            Bind(close, stop == StopAt.ParentFinalization ? "confirm" : "ack"), childFinalizer,
            childClose == null ? null : Bind(childClose, "confirm"), gate?.Binding);

        static DurableRequestBinding Bind<T, R>(ProcessInvocationProtocol<T, R> protocol, string entry) =>
            protocol.BindDurably(3, TimeSpan.FromMinutes(1), DurableOperationIdempotencyEvidence.TargetDeduplication,
                reconciliationTarget: new(protocol.Process.Reference, new(entry)));
    }

    [Fact]
    public async Task NativeRestartClosesBothChildrenBeforeAcknowledgement()
    {
        var store = new InMemoryProcessDurableStore();
        await Recover(() => store);
    }

    [Fact]
    public Task SqliteReopensBetweenEachClosure() => ProcessCancellationCompensationTests.WithSqliteStore(Recover);

    [PostgresProcessDurableStoreTests.PostgresFact]
    public Task PostgresReopensBetweenEachClosure() => ProcessCancellationCompensationTests.WithPostgresStore(Recover);

    static async Task Recover(Func<IProcessDurableStore> open)
    {
        var f = Create();
        var start = f.NewStart();
        var context = OperationContext.Create();
        ProcessDurableRuntime Worker() => NewWorker(f, open());

        var running = await Worker().RunRequestsAsync(context, f.Plan, start.Receipt, maximumCycles: 1);
        var before = running.Snapshot!.Checkpoint;
        Assert.Equal(2, before.Continuation.OutstandingRequests.Length);
        var cancel = ProcessCancellationCompensationTests.Withdraw(start,
            new(before.ContinuationIdentity, before.Control.Revision), context.UtcNow);
        var accepted = await Worker().CancelAsync(context, f.Plan, cancel, start.ActivationContext);
        Assert.Equal(ProcessControlMode.Cancelling, accepted.Snapshot!.Checkpoint.Control.Mode);
        var state = accepted.Snapshot.Checkpoint.Continuation;
        var intents = ProcessChildCancellationIntents.Project(state);
        Assert.Equal(2, intents.Length);
        var committed = Assert.Single(before.DurableOperations, op => op.Status == DurableOperationStatus.Dispositioned);
        var winner = intents.Single(i => i.RequestEmission == committed.OperationId);
        var other = intents.Single(i => i != winner);
        Assert.Throws<InvalidOperationException>(() => other.ObserveClosure(committed, context.UtcNow));
        var replay = await Worker().CancelAsync(context, f.Plan, cancel, start.ActivationContext);
        Assert.Equal(ProcessDurableRuntimeDisposition.Replayed, replay.Disposition);
        Assert.Equal(intents.ToArray(), ProcessChildCancellationIntents.Project(replay.Snapshot!.Checkpoint.Continuation).ToArray());

        // Discard every worker after one durable step, including between the two closures.
        var counts = new HashSet<int>();
        for (var i = 0; i < 10 && state.Terminal.Kind == ExecutionTerminalOutcomeKind.None; i++)
        {
            counts.Add(ProcessChildCancellationIntents.Project(state).Length);
            var step = await Worker().RunRequestsAsync(context, f.Plan, start.Receipt, maximumCycles: 1);
            var checkpoint = step.Snapshot!.Checkpoint;
            state = checkpoint.Continuation;
            Assert.All(ProcessChildCancellationIntents.Project(state), intent => Assert.Contains(intent, intents));
            if (state.Terminal.Kind == ExecutionTerminalOutcomeKind.None)
                Assert.Equal(ProcessControlMode.Cancelling, checkpoint.Control.Mode);
            else
                Assert.Equal(ProcessControlMode.Cancelled, checkpoint.Control.Mode);
        }
        Assert.Equal([0, 1, 2], counts.Order());
        var restored = await open().LoadAsync(context, before.ContinuationIdentity.ProcessInstanceId);
        Assert.NotNull(restored);
        VerifyTrace(restored.Checkpoint.Activations.Select(a => a.Evidence));
        VerifyInspection(f.Plan, restored.Checkpoint, "acknowledged");
        await VerifyLateReplay(open(), context, before, restored.Checkpoint);
        VerifyCancellationPayload(restored.Checkpoint.DurableOperations.Single(op => op.OperationId == other.RequestEmission));
        VerifyWithdrawal(state, ExecutionTerminalOutcomeKind.Completed);
        var closures = state.Children.Where(c => c.CancellationClosure != null)
            .ToDictionary(c => c.CancellationClosure!.IntentId, c => c.CancellationClosure!.Outcome);
        Assert.Equal(ExecutionTerminalOutcomeKind.Completed, closures[winner.IntentId]);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, closures[other.IntentId]);
    }

    static ProcessDurableRuntime NewWorker(Fixture f, IProcessDurableStore store)
    {
        var bindings = new DurableRequestBindingCatalog([f.CheckBinding, f.FinalizerBinding]);
        var plans = new ProcessChildPlanCatalog([f.Child, f.Finalizer]);
        var runtime = new ProcessDurableRuntime(store, RejectingHost.Instance, new("checks", TimeSpan.FromMinutes(1)));
        var adapter = new ProcessChildDurableOperationAdapter(runtime, plans, f.Plan);
        return new(store, RejectingHost.Instance, new("parent", TimeSpan.FromMinutes(1)), bindings,
            operationAdapterResolver: new DurableOperationAdapterCatalog([adapter]));
    }

    [Theory]
    [InlineData(false, ExecutionTerminalOutcomeKind.Completed, ProcessChildDisposition.Completed)]
    [InlineData(true, ExecutionTerminalOutcomeKind.Failed, ProcessChildDisposition.Failed)]
    public async Task AwaitAllSettlesAllChecksBeforeReportingTheAggregate(bool reject,
        ExecutionTerminalOutcomeKind outcome, ProcessChildDisposition child)
    {
        var f = Create(reject: reject);
        var worker = NewWorker(f, new InMemoryProcessDurableStore());
        var result = await worker.RunRequestsAsync(OperationContext.Create(), f.Plan, f.NewStart().Receipt);
        var state = result.Snapshot!.Checkpoint.Continuation;
        Assert.Equal(outcome, state.Terminal.Kind);
        Assert.Equal(3, state.Children.Length);
        Assert.All(state.Children, c =>
        {
            Assert.Equal(child, c.Disposition);
            if (reject)
                Assert.Equal(Payload(new ProcessChildFailure(new("result"), [])), c.Result);
        });
        Assert.Null(state.CancellationFinalization);
    }

    [Fact]
    public async Task OneCycleConsumesEveryReadyClosure()
    {
        var f = Create();
        var store = new InMemoryProcessDurableStore();
        var context = OperationContext.Create();
        var start = f.NewStart();
        var worker = NewWorker(f, store);
        var running = await worker.RunRequestsAsync(context, f.Plan, start.Receipt, maximumCycles: 1);
        var before = running.Snapshot!.Checkpoint;
        // Deliver both child replies before the parent can consume either business result.
        var second = Assert.Single(before.DurableOperations, op => op.Status == DurableOperationStatus.Pending);
        var advanced = await worker.AdvanceOperationAsync(context, f.Plan,
            before.ContinuationIdentity.ProcessInstanceId, second.OperationId);
        var ready = advanced.Snapshot!.Checkpoint;
        Assert.Equal(2, ready.DurableOperations.Count(op => op.Status == DurableOperationStatus.Dispositioned));
        var cancel = ProcessCancellationCompensationTests.Withdraw(start,
            new(ready.ContinuationIdentity, ready.Control.Revision), context.UtcNow);
        var accepted = await worker.CancelAsync(context, f.Plan, cancel, start.ActivationContext);
        Assert.Equal(2, ProcessChildCancellationIntents.Project(accepted.Snapshot!.Checkpoint.Continuation).Length);
        var step = await NewWorker(f, store).RunRequestsAsync(context, f.Plan, start.Receipt, maximumCycles: 1);
        var after = step.Snapshot!.Checkpoint.Continuation;
        Assert.Equal(2, after.Children.Count(c => c.CancellationClosure?.Outcome == ExecutionTerminalOutcomeKind.Completed));
        Assert.Equal(ProcessCancellationFinalizationPhase.FinalizerActive, after.CancellationFinalization?.Phase);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, after.Terminal.Kind);
    }

    [Fact]
    public async Task NoClosureFromUncertainChildUntilReconciled()
    {
        var f = Create(pause: true);
        var store = new InMemoryProcessDurableStore();
        var context = OperationContext.Create();
        var start = f.NewStart();
        var running = await NewWorker(f, store).RunRequestsAsync(context, f.Plan, start.Receipt, maximumCycles: 1);
        var before = running.Snapshot!.Checkpoint;
        var unresolved = Assert.Single(before.DurableOperations, op => op.Status == DurableOperationStatus.ReconciliationRequired);
        var cancel = ProcessCancellationCompensationTests.Withdraw(start,
            new(before.ContinuationIdentity, before.Control.Revision), context.UtcNow);
        var accepted = await NewWorker(f, store).CancelAsync(context, f.Plan, cancel, start.ActivationContext);
        var waiting = accepted.Snapshot!.Checkpoint;
        var intent = ProcessChildCancellationIntents.Project(waiting.Continuation).Single(i => i.RequestEmission == unresolved.OperationId);
        Assert.Throws<InvalidOperationException>(() => intent.ObserveClosure(unresolved, context.UtcNow));
        Assert.Equal(ProcessControlMode.Cancelling, waiting.Control.Mode);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, waiting.Continuation.Terminal.Kind);
        var retained = Assert.Single(waiting.DurableOperations, op => op.OperationId == intent.RequestEmission);
        Assert.Equal(DurableOperationStatus.ReconciliationRequired, retained.Status);
        Assert.Null(retained.Acknowledgement);
        VerifyInspection(f.Plan, waiting, null);
        var settled = await NewWorker(f, store).RunRequestsAsync(context, f.Plan, start.Receipt);
        var after = settled.Snapshot!.Checkpoint;
        VerifyWithdrawal(after.Continuation, ExecutionTerminalOutcomeKind.Cancelled);
        VerifyInspection(f.Plan, after, "acknowledged");
        Assert.NotNull(after.DurableOperations.Single(op => op.OperationId == unresolved.OperationId).Acknowledgement);
    }

    [Fact]
    public async Task ClosingBothChildrenCannotMaskAWrongFinalizerAcknowledgement()
    {
        var f = Create(wrongAttempt: true);
        var store = new InMemoryProcessDurableStore();
        var context = OperationContext.Create();
        var start = f.NewStart();
        var running = await NewWorker(f, store).RunRequestsAsync(context, f.Plan, start.Receipt, maximumCycles: 1);
        var cancel = ProcessCancellationCompensationTests.Withdraw(start,
            new(running.Snapshot!.Checkpoint.ContinuationIdentity, running.Snapshot.Checkpoint.Control.Revision), context.UtcNow);
        await NewWorker(f, store).CancelAsync(context, f.Plan, cancel, start.ActivationContext);
        var settled = await NewWorker(f, store).RunRequestsAsync(context, f.Plan, start.Receipt);
        var checkpoint = settled.Snapshot!.Checkpoint;
        Assert.Equal(2, checkpoint.Continuation.Children.Count(c => c.Disposition == ProcessChildDisposition.CancellationSettled));
        Assert.Equal(ProcessControlMode.CancellationFailed, checkpoint.Control.Mode);
        Assert.Equal(ProcessCancellationFinalizationPhase.Failed, checkpoint.Continuation.CancellationFinalization?.Phase);
        VerifyInspection(f.Plan, checkpoint, "failed");
        await VerifyLateReplay(store, context, running.Snapshot.Checkpoint, checkpoint);
    }

    static async Task VerifyLateReplay(IProcessDurableStore store, OperationContext context,
        ProcessDurableCheckpoint before, ProcessDurableCheckpoint terminal)
    {
        // The committed child replied before cancellation, but the parent had not consumed the reply.
        var input = Assert.Single(before.Inbox).Input;
        var late = Assert.Single(terminal.Inbox, item => item.Receipt?.Reason == ProcessInputAdmissionReason.Late);
        Assert.Equal(input, late.Input);
        var id = before.ContinuationIdentity.ProcessInstanceId;
        var replay = await store.AdmitInputAsync(context, id, input, context.UtcNow);
        Assert.Equal(ProcessStoreMutationDisposition.Replayed, replay.Disposition);
        var reloaded = await store.LoadAsync(context, id);
        Assert.NotNull(reloaded);
        Assert.Equal(terminal.Control.Mode, reloaded.Checkpoint.Control.Mode);
        Assert.Equal(terminal.Activations.Length, reloaded.Checkpoint.Activations.Length);
        Assert.Equal(terminal.Inbox.Length, reloaded.Checkpoint.Inbox.Length);
    }

    static void VerifyInspection(CompiledProcessPlan plan, ProcessDurableCheckpoint checkpoint, string? resolution)
    {
        var projections = ProcessDurableExecutionTraceProjector.Project(checkpoint);
        Assert.Equal(checkpoint.Activations.Length, projections.Length);
        foreach (var projection in projections)
        {
            Assert.True(projection.IsSuccessful, Format(projection.Validation.Diagnostics));
            var trace = projection.Trace!;
            var explain = ProcessExecutionExplainProjector.ProjectArtifacts(plan, trace);
            Assert.True(explain.Validation.IsValid, Format(explain.Validation.Diagnostics));
            Assert.Equal(ExecutionExplainTraceReference.From(trace), explain.Artifact!.Trace);
        }

        var events = projections.SelectMany(p => p.Trace!.Events).Where(e => e.Kind is
            "childCancellationRequested" or "childCancellationSettled" or
            "cancellationFinalizerStarted" or "cancellationFinalizerResolved").ToArray();
        string[] requested = ["childCancellationRequested", "childCancellationRequested"];
        if (resolution == null)
        {
            Assert.Equal(requested, events.Select(e => e.Kind));
            return;
        }
        Assert.Equal([.. requested, "childCancellationSettled", "childCancellationSettled",
            "cancellationFinalizerStarted", "cancellationFinalizerResolved"], events.Select(e => e.Kind));
        Assert.Equal(resolution, events[^1].Detail);
    }

    [Fact]
    public void MissingFinalizerCannotBeRegistered()
    {
        var f = Create();
        var runtime = new ProcessDurableRuntime(new InMemoryProcessDurableStore(), RejectingHost.Instance,
            new("checks", TimeSpan.FromMinutes(1)));
        var error = Assert.Throws<ArgumentException>(() =>
            new ProcessChildDurableOperationAdapter(runtime, new ProcessChildPlanCatalog([f.Child]), f.Plan));
        Assert.Contains("withdraw", error.Message);
    }

    [Fact]
    public void ReferenceRequiresTwoDistinctClosuresEvenAfterRecovery()
    {
        var f = Create();
        var start = f.NewStart();
        var initial = ProcessReferenceInterpreter.Create(f.Plan, start.Receipt);
        var active = ProcessReferenceInterpreter.Activate(f.Plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        Assert.Equal(2, active.Emissions.Length);
        var binding = new ProcessChildTerminal(f.Plan, new("checks"), f.Child);
        var foreign = new ProcessChildTerminal(f.Plan, new("withdraw"), f.Finalizer);
        Assert.All(active.Emissions, emission =>
        {
            var request = Assert.IsType<RequestEnvelope>(emission);
            Assert.True(binding.MatchesInvocation(request));
            Assert.False(foreign.MatchesInvocation(request));
        });
        var cancelled = ProcessCancellationCompensationTests.Cancel(f.Plan, active.State, start, "withdraw");
        var intents = ProcessChildCancellationIntents.Project(cancelled.State);
        Assert.Equal(2, intents.Length);
        var first = new ProcessChildCancellationClosure(intents[0].IntentId, intents[0].ChildContinuation,
            ExecutionTerminalOutcomeKind.Completed, start.Receipt.AcceptedAtUtc);
        var partial = Close(cancelled.State, first);
        Assert.Empty(partial.Emissions);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, partial.State.Terminal.Kind);
        Assert.Equal(ProcessCancellationFinalizationPhase.WaitingForPropagatedChildren,
            partial.State.CancellationFinalization?.Phase);
        var options = InteractionEnvelopeJsonSerializer.CreateOptions();
        var restored = JsonSerializer.Deserialize<ProcessContinuationState>(
            JsonSerializer.Serialize(partial.State, options), options)!;
        Assert.True(ProcessContinuationValidator.Validate(f.Plan, restored).IsValid);
        var duplicate = Close(restored, first);
        Assert.NotEqual(ProcessActivationDisposition.Rejected, duplicate.Disposition);
        Assert.Empty(duplicate.Emissions);
        Assert.Equal(intents[1], Assert.Single(ProcessChildCancellationIntents.Project(duplicate.State)));
        Assert.Equal(ProcessActivationDisposition.Rejected, Close(restored, new(intents[1].IntentId,
            intents[0].ChildContinuation, ExecutionTerminalOutcomeKind.Cancelled, start.Receipt.AcceptedAtUtc)).Disposition);
        Assert.Equal(ProcessActivationDisposition.Rejected, Close(restored, new(first.IntentId,
            first.ChildContinuation, ExecutionTerminalOutcomeKind.Failed, start.Receipt.AcceptedAtUtc)).Disposition);
        var finalizing = Close(duplicate.State, new(intents[1].IntentId, intents[1].ChildContinuation,
            ExecutionTerminalOutcomeKind.Cancelled, start.Receipt.AcceptedAtUtc));
        Assert.Single(finalizing.Emissions);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, finalizing.State.Terminal.Kind);
        Assert.Equal(ProcessCancellationFinalizationPhase.FinalizerActive, finalizing.State.CancellationFinalization?.Phase);

        ProcessActivationDecision Close(ProcessContinuationState state, ProcessChildCancellationClosure closure) =>
            ProcessReferenceInterpreter.Activate(f.Plan, state,
                new ProcessActivation(DurableTaskSequentialProcessIdentities.Activation(state), ProcessActivationCause.Control,
                    start.Receipt.AcceptedAtUtc, start.ActivationContext, [], null, [], [closure]), RejectingHost.Instance);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_OwnedChildScopeSettlesBothActiveChecksBeforeWithdrawal()
    {
        var f = Create(pause: true);
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(f.Plan), Physical(f.Child), Physical(f.Finalizer)], [f.CheckBinding, f.FinalizerBinding]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var worker = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            catalog, RejectingHost.Instance);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var start = f.NewStart();
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, timeout.Token);
        var waiting = await WaitForActiveWait(client, scheduled.InstanceId, ProcessWaitKind.PartitionBatch, timeout.Token);
        var cancel = ProcessCancellationCompensationTests.Withdraw(start, Expectation(waiting), DateTimeOffset.UtcNow);
        await client.RaiseCohesiveProcessControlAsync(start, cancel, timeout.Token);
        var done = await client.WaitForInstanceCompletionAsync(scheduled.InstanceId, getInputsAndOutputs: true, timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(done.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
        VerifyWithdrawal(result.State, ExecutionTerminalOutcomeKind.Cancelled);
        VerifyTrace(result.Evidence);
        foreach (var child in result.State.Children.Where(c => c.Disposition == ProcessChildDisposition.CancellationSettled))
            VerifyCancellationPayload(result.DurableOperations.Single(op => op.State.OperationId == child.RequestEmission).State);
    }

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_OwnedChildScopeRestartsDuringSettlement() => ReplaceWorker(StopAt.ChildSettlement);

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_OwnedChildScopeRestartsDuringFinalization() => ReplaceWorker(StopAt.ParentFinalization);

    static async Task ReplaceWorker(StopAt stop)
    {
        var f = Create(pause: true, stop: stop);
        var adapter = new WorkerStoppingDurableOperationAdapter(
            new ProcessChildDurableOperationAdapterTests.EchoWorkerAdapter(f.Gate!.Request));
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(f.Plan), Physical(f.Child), Physical(f.Finalizer),
                .. f.ChildClose == null ? [] : new[] { Physical(f.ChildClose) }],
            [f.CheckBinding, f.FinalizerBinding, f.Gate,
                .. f.ChildCloseBinding == null ? [] : new[] { f.ChildCloseBinding }],
            operationAdapterCapabilities: new DurableOperationAdapterCatalog([adapter]));
        var connection = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var start = f.NewStart();
        var gate = adapter.Arm();
        using var first = SchedulerHost(connection, catalog, RejectingHost.Instance, adapter);
        await first.StartAsync(token);
        var client = first.Services.GetRequiredService<DurableTaskClient>();
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, token);
        var waiting = await WaitForActiveWait(client, scheduled.InstanceId, ProcessWaitKind.PartitionBatch, token);
        var command = ProcessCancellationCompensationTests.Withdraw(start, Expectation(waiting), DateTimeOffset.UtcNow);
        await client.RaiseCohesiveProcessControlAsync(start, command, token);
        await gate.WaitUntilEntered(token);
        var interrupted = Assert.IsType<DurableOperationInvocation>(adapter.Interrupted);
        var owner = Assert.IsType<ProcessInteractionOrigin>(interrupted.Request.Context.Origin);
        Assert.Equal((f.ChildClose ?? f.Finalizer).DefinitionReference, owner.Definition);
        await WaitForControlStatus(client, scheduled.InstanceId, status => status.ControlMode == ProcessControlMode.Cancelling, token);
        var stopping = first.StopAsync(token);
        await gate.WaitUntilCancelled(token);
        await stopping;
        Assert.Equal(1, gate.CancellationCount);
        var firstWorkerCalls = adapter.Invocations.Count;

        using var second = SchedulerHost(connection, catalog, RejectingHost.Instance, adapter);
        await second.StartAsync(token);
        var replacement = second.Services.GetRequiredService<DurableTaskClient>();
        var done = await replacement.WaitForInstanceCompletionAsync(scheduled.InstanceId, getInputsAndOutputs: true, token);
        await second.StopAsync(token);
        Assert.True(done.RuntimeStatus == OrchestrationRuntimeStatus.Completed, done.FailureDetails?.ToString());
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(done.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(command.Context.CommandId, result.State.CancellationFinalization?.Intent.CommandId);
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
        Assert.Single(result.Control.Attempts);
        VerifyWithdrawal(result.State, ExecutionTerminalOutcomeKind.Cancelled);
        VerifyTrace(result.Evidence);
        var calls = adapter.Invocations;
        Assert.Equal(stop == StopAt.ChildSettlement ? 2 : 1, calls.Select(i => i.Request.Context.EmissionId).Distinct().Count());
        var retries = calls.Skip(firstWorkerCalls).Where(i => i.Request.Context.EmissionId == interrupted.Request.Context.EmissionId).ToArray();
        Assert.NotEmpty(retries);
        Assert.All(retries, retry => Assert.Equal(interrupted, retry));
    }

    static PortableValue Payload<T>(T value) => PortableValue.Concrete(
        new ValueContract(new DefaultClrTypeRefMapper().Map(typeof(T), null)), ObservationValue.FromObject(value!));

    static void VerifyCancellationPayload(DurableOperationState operation)
    {
        var failure = Assert.IsType<RequestFailureOutcome>(operation.Acknowledgement!.Outcome);
        Assert.Equal(operation.Request.ChildTarget!.OutcomeMapping.Cancelled, failure.Id);
        Assert.Equal(Payload(ExecutionTerminalOutcomeKind.Cancelled), failure.Value);
    }

    static void VerifyTrace(IEnumerable<ProcessExecutionEvidence> evidence)
    {
        var lifecycle = evidence.SelectMany(e => e.Trace).Select(t => t.Kind).Where(k => k is
            ProcessTraceEventKind.ChildCancellationRequested or ProcessTraceEventKind.ChildCancellationSettled or
            ProcessTraceEventKind.CancellationFinalizerStarted or ProcessTraceEventKind.CancellationFinalizerResolved);
        Assert.Equal([
            ProcessTraceEventKind.ChildCancellationRequested,
            ProcessTraceEventKind.ChildCancellationRequested,
            ProcessTraceEventKind.ChildCancellationSettled,
            ProcessTraceEventKind.ChildCancellationSettled,
            ProcessTraceEventKind.CancellationFinalizerStarted,
            ProcessTraceEventKind.CancellationFinalizerResolved
        ], lifecycle);
    }

    static void VerifyWithdrawal(ProcessContinuationState state, ExecutionTerminalOutcomeKind first)
    {
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, state.Terminal.Kind);
        Assert.Equal(ProcessCancellationFinalizationPhase.Acknowledged, state.CancellationFinalization?.Phase);
        Assert.Single(state.Children, c => c.Disposition == ProcessChildDisposition.CancelledBeforeStart);
        Assert.Single(state.Children, c => c.Node.Value == "withdraw" && c.Disposition == ProcessChildDisposition.Completed);
        var closed = state.Children.Where(c => c.Disposition == ProcessChildDisposition.CancellationSettled).ToArray();
        Assert.Equal(2, closed.Length);
        Assert.Equal(new[] { first, ExecutionTerminalOutcomeKind.Cancelled }.Order(),
            closed.Select(c => c.CancellationClosure!.Outcome).Order());
    }
}
