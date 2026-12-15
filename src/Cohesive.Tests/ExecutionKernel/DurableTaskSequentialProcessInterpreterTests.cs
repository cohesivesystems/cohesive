using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading.Channels;
using Cohesive.Api.Execution;
using Cohesive.Execution;
using Cohesive.Model.Authoring;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.AzureManaged;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using CanonicalProcessDefinition = Cohesive.Processes.IR.ProcessDefinition;

namespace Cohesive.Tests.ExecutionKernel;

[Collection(nameof(DurableTaskSequentialProcessInterpreterTests))]
public sealed partial class DurableTaskSequentialProcessInterpreterTests
{
    static readonly DateTimeOffset StartedAtUtc = new(2026, 8, 9, 12, 0, 0, TimeSpan.Zero);
    static readonly ValueContract StringContract = new(new ScalarTypeRef(ScalarTypeKind.String));
    static readonly ValueContract InstantContract = new(new ScalarTypeRef(ScalarTypeKind.Instant));
    static readonly ValueContract StringCollectionContract = new(
        new ScalarTypeRef(ScalarTypeKind.String),
        cardinality: FieldCardinality.Many);
    static readonly ProcessChildOutcomeMapping ChildOutcomeMapping = new(
        new("completed"),
        new("failed"),
        new("cancelled"),
        new("terminated"));

    [Fact]
    public async Task Durable_read_policy_is_realized_and_materializes_only_the_final_attempt()
    {
        var relation = DefinitionReference("relation/inventory/read", '2');
        var plan = Compile(Definition("read", [
            new EvaluateRelationProcessNode(new("read"), relation, Expr.BoundValue(ProcessBindingIds.Input),
                new(Edge("read-return", "return")), new(maxAttempts: 3,
                    retryableFailureCodes: ["busy"], progress: ProcessReadProgress.Durable)),
            new ReturnProcessNode(new("return"), Expr.Const("completed"))
        ]), definitions: [new(relation, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)]);
        var realization = ProcessInterpreterRealizationCompiler.Compile(plan,
            DurableTaskProcessTargetProfile.Executable, ProcessExecutionLifetime.Durable);
        Assert.DoesNotContain(realization.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(realization.Inventory.Requirements, r => r.Key == ProcessInterpreterGuarantees.DurableReadProgress);
        var calls = 0;
        var result = await Run(plan, Start(plan, "sku"), op => Task.FromResult(++calls < 3
            ? ProcessOperationResult.Failed(new("busy", DiagnosticSeverity.Error, "Unavailable."))
            : ProcessOperationResult.Completed(op.RelationQuery!.Input)));
        Assert.Equal(3, calls);
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Single(result.Evidence);
    }

    [Fact]
    public void AuthoredCancellationTimer_RegistersBeforeControlArrival()
    {
        var fixture = CancellationFinalizerDurabilityTestFixture.Create();
        var start = Start(fixture.Plan, "input", "instance/cancellation-timer-admission");
        var initial = ProcessReferenceInterpreter.Create(fixture.Plan, start.Receipt);
        var decision = ProcessReferenceInterpreter.Activate(fixture.Plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        Assert.Empty(decision.Diagnostics);
        Assert.Contains(decision.State.Waits, wait => wait.Active && wait.Kind == ProcessWaitKind.Timer);
    }

    [Fact]
    public void ControlInvocation_SchedulerSerializationPreservesExactDefinitionRestriction()
    {
        var definition = DefinitionReference("process/restricted", 'a');
        var invocation = ControlInvocation("pause", new("reviewer", new("authority", "tenant"), "test/grant"),
            Provenance(), StartedAtUtc, definition);
        var converter = DurableTaskProcessDataConverter.Create();
        var restored = Assert.IsType<ExecutionApiInvocationContext>(
            converter.Deserialize(converter.Serialize(invocation), typeof(ExecutionApiInvocationContext)));
        Assert.Equal(definition, restored.ExpectedProcessDefinition);
        Assert.True(restored.MatchesProcessDefinition(definition));
        Assert.False(restored.MatchesProcessDefinition(DefinitionReference("process/another", 'b')));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequentialHostOperations_AreDifferentiallyConformantAndReplayStable(bool retainReceipt)
    {
        var transition = DefinitionReference("transition/orders/approve", '1');
        var relation = DefinitionReference("relation/orders/summary", '2');
        var plan = Compile(
            Definition(
                "transition",
                [
                    new InvokeTransitionProcessNode(
                        new("transition"),
                        transition,
                        Expr.Const("order/42"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/transition-relation", "relation"))),
                    new EvaluateRelationProcessNode(
                        new("relation"),
                        relation,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/relation-return", "return"))),
                    new ReturnProcessNode(new("return"), Expr.Const("completed"))
                ]),
            definitions:
            [
                new(transition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract),
                new(relation, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)
            ]);
        var start = Start(plan, "command");
        List<DurableTaskProcessHostOperation> scheduled = [];

        var actual = await Run(plan, start, operation =>
        {
            scheduled.Add(operation);
            return Task.FromResult(operation.Kind switch
            {
                DurableTaskProcessHostOperationKind.Transition =>
                    EchoTransition(operation.Transition!.Input, retainReceipt),
                DurableTaskProcessHostOperationKind.RelationQuery =>
                    ProcessOperationResult.Completed(operation.RelationQuery!.Input),
                _ => throw new ArgumentOutOfRangeException()
            });
        });

        var query = Assert.Single(scheduled, operation => operation.Kind == DurableTaskProcessHostOperationKind.RelationQuery);
        Assert.Equal(start.Receipt.Request.Context, query.RelationQuery!.StartContext);

        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var expected = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation(initial, ProcessActivationCause.Start, start),
            new EchoHost(retainReceipt));

        Assert.Equal(ProcessActivationDisposition.Completed, actual.Disposition);
        Assert.Equal(
            [DurableTaskProcessHostOperationKind.Transition, DurableTaskProcessHostOperationKind.RelationQuery],
            scheduled.Select(static operation => operation.Kind));
        Assert.Equal(Serialize(expected.State), Serialize(actual.State));
        Assert.Equal(Serialize(expected.Evidence), Serialize(Assert.Single(actual.Evidence)));
        var receiptEvents = actual.Evidence.SelectMany(evidence => evidence.Trace)
            .Where(item => item.ReceiptReference is not null).ToArray();
        Assert.Equal(retainReceipt ? 1 : 0, receiptEvents.Length);
        if (retainReceipt)
            Assert.Equal("private/receipt-locator", Assert.Single(receiptEvents).ReceiptReference!.Value!.Value.GetString());
        Assert.DoesNotContain("private/receipt-locator", Serialize(actual.Traces));
        Assert.DoesNotContain("private/receipt-locator", Serialize(DurableTaskProcessStatus.Project(actual)));
        var expectedTrace = ProcessExecutionTraceProjector.Project(expected);
        Assert.True(expectedTrace.IsSuccessful);
        Assert.Equal(Serialize(expectedTrace.Trace), Serialize(Assert.Single(actual.Traces)));
        var converter = DurableTaskProcessDataConverter.Create();
        var restoredResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            converter.Deserialize(converter.Serialize(actual), typeof(DurableTaskSequentialProcessResult)));
        Assert.Equal(Serialize(actual), Serialize(restoredResult));
        foreach (var operation in scheduled)
        {
            var restored = Assert.IsType<DurableTaskProcessHostOperation>(
                converter.Deserialize(converter.Serialize(operation), typeof(DurableTaskProcessHostOperation)));
            Assert.Equal(Serialize(operation), Serialize(restored));
        }

        List<DurableTaskProcessHostOperation> replayed = [];
        var replay = await Run(plan, start, operation =>
        {
            replayed.Add(operation);
            return Task.FromResult(operation.Kind == DurableTaskProcessHostOperationKind.Transition
                ? EchoTransition(operation.Transition!.Input, retainReceipt)
                : ProcessOperationResult.Completed(operation.RelationQuery!.Input));
        });
        Assert.Equal(scheduled.Select(Serialize), replayed.Select(Serialize));
        Assert.Equal(Serialize(actual), Serialize(replay));
        Assert.Equal(
            Serialize(DurableTaskProcessStatus.Project(actual)),
            Serialize(DurableTaskProcessStatus.Project(replay)));
    }

    [Fact]
    public async Task HostOperationActivity_AwaitsNaturallyAsyncHostAndProjectsPhysicalContext()
    {
        var query = ProcessRelationHandlerCatalogTests.Query();
        var evaluation = ProcessRelationHandlerCatalogTests.Evaluation(
            query,
            new ProcessRelationHandlerCatalogTests.QueryInput("source/durable-task"));
        using var lifetime = new TestHostApplicationLifetime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<ProcessOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var projector = new RecordingAuthorityProjector();
        OperationContext? capturedContext = null;
        ProcessRelationEvaluation? capturedEvaluation = null;
        var host = new DelegateAsyncProcessHost(evaluateRelation: (context, invocation) =>
        {
            capturedContext = context;
            capturedEvaluation = invocation;
            entered.SetResult();
            return new(completion.Task);
        });
        var activity = new DurableTaskProcessHostOperationActivity(host, lifetime, projector);
        using var trace = new Activity("tests.durable-task.async-host").Start();

        var execution = activity.RunAsync(
            new TestTaskActivityContext("instance/async-host"),
            DurableTaskProcessHostOperation.For(evaluation));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(execution.IsCompleted);
        Assert.Equal(evaluation, capturedEvaluation);
        Assert.Equal(trace.Context, capturedContext?.TraceContext);
        Assert.Equal(lifetime.ApplicationStopping, capturedContext?.CancellationToken);
        AssertProjected(capturedContext, evaluation.Context.AuthorityScope);
        Assert.Equal([evaluation.Context.AuthorityScope], projector.AuthorityScopes);

        var result = ProcessOperationResult.Completed(evaluation.Input);
        completion.SetResult(result);

        Assert.Equal(result, await execution);
    }

    [Fact]
    public async Task HostOperationActivity_WorkerShutdownProjectsRetryablePhysicalFailureWithoutSemanticCancellation()
    {
        var query = ProcessRelationHandlerCatalogTests.Query();
        var evaluation = ProcessRelationHandlerCatalogTests.Evaluation(
            query,
            new ProcessRelationHandlerCatalogTests.QueryInput("source/cancelled-worker"));
        using var lifetime = new TestHostApplicationLifetime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationContext? capturedContext = null;
        var host = new DelegateAsyncProcessHost(evaluateRelation: (context, _) =>
        {
            capturedContext = context;
            entered.SetResult();
            return new(WaitForCancellation(context.CancellationToken));
        });
        var activity = new DurableTaskProcessHostOperationActivity(host, lifetime);
        var execution = activity.RunAsync(
            new TestTaskActivityContext("instance/cancelled-worker"),
            DurableTaskProcessHostOperation.For(evaluation));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lifetime.StopApplication();

        var failure = await Assert.ThrowsAsync<DurableTaskWorkerStoppingException>(() => execution);
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.True(DurableTaskActivityOperationContext.IsWorkerStoppingFailure(
            TaskFailureDetails.FromException(failure)));
        Assert.False(DurableTaskActivityOperationContext.IsWorkerStoppingFailure(
            TaskFailureDetails.FromException(new InvalidOperationException("semantic host failure"))));
        Assert.True(capturedContext?.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task HostOperationActivity_OrdinaryOperationCancellationIsNotWorkerStoppingFailure()
    {
        var query = ProcessRelationHandlerCatalogTests.Query();
        var evaluation = ProcessRelationHandlerCatalogTests.Evaluation(
            query,
            new ProcessRelationHandlerCatalogTests.QueryInput("source/operation-cancelled"));
        using var lifetime = new TestHostApplicationLifetime();
        var expected = new OperationCanceledException("The operation rejected its own work.");
        var host = new DelegateAsyncProcessHost(evaluateRelation: (_, _) =>
            ValueTask.FromException<ProcessOperationResult>(expected));
        var activity = new DurableTaskProcessHostOperationActivity(host, lifetime);

        var actual = await Assert.ThrowsAsync<OperationCanceledException>(() => activity.RunAsync(
            new TestTaskActivityContext("instance/operation-cancelled"),
            DurableTaskProcessHostOperation.For(evaluation)));

        Assert.Same(expected, actual);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.False(DurableTaskActivityOperationContext.IsWorkerStoppingFailure(
            TaskFailureDetails.FromException(actual)));
    }

    [Fact]
    public async Task SignalTargetActivity_AwaitsNaturallyAsyncResolutionWithoutChangingCanonicalPayload()
    {
        var query = ProcessRelationHandlerCatalogTests.Query();
        var evaluation = ProcessRelationHandlerCatalogTests.Evaluation(
            query,
            new ProcessRelationHandlerCatalogTests.QueryInput("route/durable-task"));
        var resolution = new ProcessSignalTargetResolution(
            evaluation.Input,
            evaluation.Continuation,
            evaluation.Activation,
            evaluation.Token,
            evaluation.Node,
            evaluation.Occurrence,
            evaluation.ObservedAtUtc,
            evaluation.Context);
        var target = new ProcessTokenInteractionTarget(evaluation.Continuation, evaluation.Token);
        using var lifetime = new TestHostApplicationLifetime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<ProcessSignalTargetResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var projector = new RecordingAuthorityProjector();
        OperationContext? capturedContext = null;
        ProcessSignalTargetResolution? capturedResolution = null;
        var host = new DelegateAsyncProcessHost(resolveSignalTarget: (context, invocation) =>
        {
            capturedContext = context;
            capturedResolution = invocation;
            entered.SetResult();
            return new(completion.Task);
        });
        var activity = new DurableTaskProcessSignalTargetActivity(host, lifetime, projector);

        var execution = activity.RunAsync(
            new TestTaskActivityContext("instance/async-signal"),
            resolution);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(execution.IsCompleted);
        Assert.Equal(resolution, capturedResolution);
        AssertProjected(capturedContext, resolution.Context.AuthorityScope);
        Assert.Equal([resolution.Context.AuthorityScope], projector.AuthorityScopes);

        var result = ProcessSignalTargetResult.Resolved(target);
        completion.SetResult(result);

        Assert.Equal(result, await execution);
    }

    [Fact]
    public async Task DurableRequestActivities_ProjectCanonicalAuthorityForExecutionAndReconciliation()
    {
        var (invocation, reconciliation) = await DurableRequestActivityInputs(
            "process/durable-task-authority-request",
            "authority/request",
            "instance/authority-request");

        var adapter = new ContextCapturingDurableOperationAdapter(invocation.Request.Contract);
        var resolver = new AdapterResolver(adapter);
        var projector = new RecordingAuthorityProjector();
        using var lifetime = new TestHostApplicationLifetime();
        var executionActivity = new DurableTaskDurableOperationActivity(
            resolver,
            ConservativeDurableOperationExceptionClassifier.Instance,
            lifetime,
            projector);
        var execution = await executionActivity.RunAsync(
            new TestTaskActivityContext("instance/authority-request-execution"),
            invocation);
        Assert.IsType<DurableOperationOutcomeObservation>(execution.Observation);
        AssertProjected(Assert.Single(adapter.ExecutionContexts), invocation.Request.Context.AuthorityScope);

        var reconciliationActivity = new DurableTaskDurableOperationReconciliationActivity(
            resolver,
            lifetime,
            projector);
        var reconciled = await reconciliationActivity.RunAsync(
            new TestTaskActivityContext("instance/authority-request-reconciliation"),
            reconciliation!);
        Assert.IsType<DurableOperationReconciledOutcome>(reconciled.Observation);
        AssertProjected(
            Assert.Single(adapter.ReconciliationContexts),
            reconciliation!.Request.Context.AuthorityScope);
        Assert.Equal(
            [invocation.Request.Context.AuthorityScope, reconciliation.Request.Context.AuthorityScope],
            projector.AuthorityScopes);
    }

    [Fact]
    public async Task DurableRequestActivities_WorkerShutdownProjectsRetryablePhysicalFailure()
    {
        var (invocation, reconciliation) = await DurableRequestActivityInputs(
            "process/durable-task-worker-stopping-request",
            "worker-stopping/request",
            "instance/worker-stopping-request");

        using var executionLifetime = new TestHostApplicationLifetime();
        var executionAdapter = new CancellationWaitingDurableOperationAdapter(invocation.Request.Contract);
        var executionActivity = new DurableTaskDurableOperationActivity(
            new AdapterResolver(executionAdapter),
            ConservativeDurableOperationExceptionClassifier.Instance,
            executionLifetime);
        var execution = executionActivity.RunAsync(
            new TestTaskActivityContext("instance/worker-stopping-execution"),
            invocation);
        await executionAdapter.ExecutionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        executionLifetime.StopApplication();

        var executionFailure = await Assert.ThrowsAsync<DurableTaskWorkerStoppingException>(() => execution);
        Assert.IsAssignableFrom<OperationCanceledException>(executionFailure.InnerException);
        Assert.True(DurableTaskActivityOperationContext.IsWorkerStoppingFailure(
            TaskFailureDetails.FromException(executionFailure)));
        Assert.True(Assert.Single(executionAdapter.ExecutionContexts).CancellationToken.IsCancellationRequested);

        using var reconciliationLifetime = new TestHostApplicationLifetime();
        var reconciliationAdapter = new CancellationWaitingDurableOperationAdapter(invocation.Request.Contract);
        var reconciliationActivity = new DurableTaskDurableOperationReconciliationActivity(
            new AdapterResolver(reconciliationAdapter),
            reconciliationLifetime);
        var reconciliationExecution = reconciliationActivity.RunAsync(
            new TestTaskActivityContext("instance/worker-stopping-reconciliation"),
            reconciliation);
        await reconciliationAdapter.ReconciliationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        reconciliationLifetime.StopApplication();

        var reconciliationFailure = await Assert.ThrowsAsync<DurableTaskWorkerStoppingException>(
            () => reconciliationExecution);
        Assert.IsAssignableFrom<OperationCanceledException>(reconciliationFailure.InnerException);
        Assert.True(DurableTaskActivityOperationContext.IsWorkerStoppingFailure(
            TaskFailureDetails.FromException(reconciliationFailure)));
        Assert.True(
            Assert.Single(reconciliationAdapter.ReconciliationContexts).CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task DurableRequestActivities_OrdinaryAdapterFailuresRemainSemanticObservations()
    {
        var (invocation, reconciliation) = await DurableRequestActivityInputs(
            "process/durable-task-ordinary-request-failure",
            "ordinary-failure/request",
            "instance/ordinary-failure-request");
        using var lifetime = new TestHostApplicationLifetime();
        var adapter = new ThrowingDurableOperationAdapter(invocation.Request.Contract);
        var resolver = new AdapterResolver(adapter);

        var execution = await new DurableTaskDurableOperationActivity(
            resolver,
            ConservativeDurableOperationExceptionClassifier.Instance,
            lifetime).RunAsync(
                new TestTaskActivityContext("instance/ordinary-execution-failure"),
                invocation);
        var failed = Assert.IsType<DurableOperationFailureObservation>(execution.Observation);
        Assert.Equal(DurableOperationFailurePhase.InCall, failed.Failure.Phase);
        Assert.Equal(DurableOperationEffectEvidence.Ambiguous, failed.Failure.EffectEvidence);

        var reconciled = await new DurableTaskDurableOperationReconciliationActivity(
            resolver,
            lifetime).RunAsync(
                new TestTaskActivityContext("instance/ordinary-reconciliation-failure"),
                reconciliation);
        Assert.IsType<DurableOperationUnresolved>(reconciled.Observation);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public async Task DomainEventPublicationActivity_ProjectsCanonicalAuthorityWithoutChangingEnvelope()
    {
        var eventDocument = InteractionDocument(
            "interaction/event/durable-task-authority-publication",
            new DomainEventContractDefinition(new(StringContract, new("authority-publication/v1"))));
        DomainEventContractReference eventContract = new(Reference(eventDocument));
        var plan = Compile(
            Definition(
                "emit",
                [
                    new EmitEventProcessNode(
                        new("emit"),
                        eventContract,
                        Expr.Const("event"),
                        Edge("edge/emit-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("done"))
                ]),
            Catalog(eventDocument),
            definitionId: "process/durable-task-authority-publication");
        DomainEventPublicationInvocation? invocation = null;
        _ = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            Start(plan, "publish", "instance/authority-publication"),
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc,
            publishDomainEvent: current =>
            {
                invocation = current;
                return Task.FromResult(DurableTaskDomainEventPublication.From(
                    current,
                    StartedAtUtc,
                    new DomainEventPublicationAcknowledgement()));
            });

        var publisher = new ContextCapturingDomainEventPublisher(eventContract);
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(plan)],
            domainEventPublisherResolver: new DomainEventPublisherResolver(publisher));
        var projector = new RecordingAuthorityProjector();
        var activity = new DurableTaskDomainEventPublicationActivity(catalog, projector);

        var publication = await activity.RunAsync(
            new TestTaskActivityContext("instance/authority-publication-activity"),
            invocation!);

        Assert.Equal(invocation!.DomainEvent.Context.EmissionId, publication.EmissionId);
        Assert.Same(invocation.DomainEvent, Assert.Single(publisher.Invocations).DomainEvent);
        AssertProjected(
            Assert.Single(publisher.Contexts),
            invocation.DomainEvent.Context.AuthorityScope);
        Assert.Equal([invocation.DomainEvent.Context.AuthorityScope], projector.AuthorityScopes);
    }

    [Fact]
    public void AuthorityProjection_RejectsChangesToPhysicalLifetimeEvidence()
    {
        var context = OperationContext.Create();
        var scope = new InteractionAuthorityScope("authority/tests", "tenant/cohesive");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            DurableTaskActivityOperationContext.Project(context, scope, new CancellationReplacingProjector()));

        Assert.Contains("changed physical time, trace, or cancellation evidence", exception.Message);
    }

    [Fact]
    public async Task DuplicateHostActivityDelivery_PreservesExactOccurrenceAndStructuredEvidence()
    {
        var query = ProcessRelationHandlerCatalogTests.Query();
        var evaluation = ProcessRelationHandlerCatalogTests.Evaluation(
            query,
            new ProcessRelationHandlerCatalogTests.QueryInput("source/duplicate-delivery"));
        var failure = ProcessOperationResult.Failed(new DocumentValidationDiagnostic(
            ProcessExecutionDiagnosticCodes.OperationFailed,
            DiagnosticSeverity.Error,
            "Synthetic durable activity failure.",
            "/operation"));
        using var lifetime = new TestHostApplicationLifetime();
        var relations = new ConcurrentQueue<ProcessRelationEvaluation>();
        var host = new DelegateAsyncProcessHost(evaluateRelation: (context, invocation) =>
        {
            context.ThrowIfCancellationRequested();
            relations.Enqueue(invocation);
            return ValueTask.FromResult(failure);
        });
        var activity = new DurableTaskProcessHostOperationActivity(host, lifetime);
        var request = DurableTaskProcessHostOperation.For(evaluation);
        var context = new TestTaskActivityContext("instance/duplicate-delivery");

        var first = await activity.RunAsync(context, request);
        var duplicate = await activity.RunAsync(context, request);

        Assert.Equal(failure, first);
        Assert.Equal(first, duplicate);
        Assert.Equal([evaluation, evaluation], relations);
    }

    [Fact]
    public async Task CustomStatusProjection_RetainsCanonicalRuntimeEvidenceWithoutProcessValues()
    {
        const string PrivateInput = "private-input-ari-314";
        const string PrivateOutput = "private-output-ari-314";
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = Compile(
            Definition(
                "timer",
                [
                    new TimerProcessNode(
                        new("timer"),
                        Expr.Const(ObservationValue.FromDateTimeOffset(dueAtUtc)),
                        Edge("edge/timer-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const(PrivateOutput))
                ]),
            definitionId: "process/durable-task-safe-custom-status");
        var start = Start(plan, PrivateInput, "instance/safe-custom-status");
        var now = StartedAtUtc;
        var timer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingResult = new TaskCompletionSource<DurableTaskSequentialProcessResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) => timer.Task,
            () => now,
            result =>
            {
                if (result.State.Waits.Any(static wait => wait.Active))
                {
                    waitingResult.TrySetResult(result);
                }
            });

        var waiting = await waitingResult.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var status = DurableTaskProcessStatus.Project(waiting);
        var wait = Assert.Single(status.Runtime.Waits);
        var token = Assert.Single(status.Runtime.Tokens);
        Assert.Equal(plan.DefinitionReference, status.Definition);
        Assert.Equal(start.Receipt.Request.InitialContinuation.ProcessInstanceId, status.ProcessInstanceId);
        Assert.Equal(waiting.Control.Revision, status.ControlRevision);
        Assert.Equal(ProcessControlMode.Running, status.ControlMode);
        Assert.Equal(token.TokenId, wait.TokenId);
        Assert.Equal(new ExecutionNodeId("timer"), wait.Node);
        Assert.Equal(dueAtUtc, wait.DeadlineUtc);
        Assert.Equal(waiting.State.CompletedActivationCount, status.Runtime.Progress?.Completed);

        var converter = DurableTaskProcessDataConverter.Create();
        var waitingJson = converter.Serialize(status)!;
        Assert.Contains(PrivateInput, Serialize(waiting));
        Assert.DoesNotContain(PrivateInput, waitingJson, StringComparison.Ordinal);
        Assert.DoesNotContain(NormalizedExecutionTrace.CurrentSchemaVersion.Value, waitingJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Receipts", waitingJson, StringComparison.Ordinal);
        Assert.DoesNotContain("BufferedInputs", waitingJson, StringComparison.Ordinal);
        var restored = Assert.IsType<ExecutionStatus>(
            converter.Deserialize(waitingJson, typeof(ExecutionStatus)));
        Assert.Equal(Serialize(status), Serialize(restored));

        now = dueAtUtc;
        timer.SetResult();
        var completed = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        var completedStatus = DurableTaskProcessStatus.Project(completed);
        var completedJson = converter.Serialize(completedStatus)!;
        Assert.Contains(PrivateOutput, Serialize(completed));
        Assert.Equal(ExecutionTerminalOutcomeKind.Completed, completedStatus.TerminalOutcome.Kind);
        Assert.Equal(ExecutionStatusDisclosure.Redacted, completedStatus.TerminalOutcome.Detail?.Disclosure);
        Assert.DoesNotContain(PrivateInput, completedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateOutput, completedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(NormalizedExecutionTrace.CurrentSchemaVersion.Value, completedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CustomStatusProjection_RedactsAuthoredFailureDetail()
    {
        const string PrivateFailure = "private-authored-failure-ari-314";
        var plan = Compile(
            Definition(
                "fail",
                [new FailProcessNode(new("fail"), Expr.Const(PrivateFailure))]),
            definitionId: "process/durable-task-safe-failure-status");

        var result = await Run(plan, Start(plan, "private-failure-input-ari-314"), UnexpectedOperation);
        var status = DurableTaskProcessStatus.Project(result);
        var serialized = DurableTaskProcessDataConverter.Create().Serialize(status)!;

        Assert.Equal(ProcessActivationDisposition.Failed, result.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Failed, status.TerminalOutcome.Kind);
        Assert.Equal(ExecutionHealthStatus.Unhealthy, status.Runtime.Health);
        Assert.Equal(ExecutionStatusDisclosure.Redacted, status.TerminalOutcome.Detail?.Disclosure);
        Assert.Contains(PrivateFailure, Serialize(result));
        Assert.DoesNotContain(PrivateFailure, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("private-failure-input-ari-314", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableCut_UsesTwoCanonicalActivationsWithoutChangingContinuationIdentity()
    {
        var plan = Compile(Definition(
            "cut",
            [
                new DurableCutProcessNode(new("cut"), Edge("edge/cut-return", "return")),
                new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))
            ]));
        var start = Start(plan, "input");
        var cuts = 0;

        var actual = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                cuts++;
                return Task.CompletedTask;
            },
            () => StartedAtUtc.AddMinutes(1));

        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var first = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation(initial, ProcessActivationCause.Start, start),
            RejectingHost.Instance);
        var second = ProcessReferenceInterpreter.Activate(
            plan,
            first.State,
            Activation(first.State, ProcessActivationCause.Continue, start, StartedAtUtc.AddMinutes(1)),
            RejectingHost.Instance);

        Assert.Equal(1, cuts);
        Assert.Equal(2, actual.State.CompletedActivationCount);
        Assert.Equal(start.Receipt.Request.InitialContinuation, actual.State.Continuation);
        Assert.Equal(Serialize(second.State), Serialize(actual.State));
        Assert.Equal(
            new[] { Serialize(first.Evidence), Serialize(second.Evidence) },
            actual.Evidence.Select(Serialize));
    }

    [Fact]
    public async Task Timer_UsesThePersistedCanonicalDeadlineAndResumesWhenTheDurableTimerFires()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = CompileTimerPlan(dueAtUtc, "process/durable-task-timer");
        var start = Start(plan, "timer", "instance/timer");
        var now = StartedAtUtc;
        var timer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<DurableTaskSequentialProcessResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                Assert.False(cancellationToken.IsCancellationRequested);
                scheduled.SetResult(delay);
                return timer.Task;
            },
            () => now,
            result => observed.TrySetResult(result));

        Assert.Equal(TimeSpan.FromMinutes(5), await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(execution.IsCompleted);
        var wait = Assert.Single((await observed.Task.WaitAsync(TimeSpan.FromSeconds(5))).State.Waits);
        Assert.Equal(ProcessWaitKind.Timer, wait.Kind);
        Assert.Equal(dueAtUtc, Assert.Single(wait.Timers).DueAtUtc);

        now = dueAtUtc;
        timer.SetResult();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var registered = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation(initial, ProcessActivationCause.Start, start),
            RejectingHost.Instance);
        var expected = ProcessReferenceInterpreter.Activate(
            plan,
            registered.State,
            Activation(registered.State, ProcessActivationCause.Timer, start, dueAtUtc),
            RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(Serialize(expected.State), Serialize(result.State));
        Assert.Equal(
            [Serialize(registered.Evidence), Serialize(expected.Evidence)],
            result.Evidence.Select(Serialize));
    }

    [Fact]
    public async Task Timer_EarlyPhysicalWakeRemainsQuiescentAndReschedulesTheSameCanonicalWait()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = CompileTimerPlan(dueAtUtc, "process/durable-task-timer-early");
        var now = StartedAtUtc;
        ConcurrentQueue<ScheduledTimer> scheduled = [];

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            Start(plan, "timer", "instance/timer-early"),
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scheduled.Enqueue(new(delay, cancellationToken, completion));
                return completion.Task;
            },
            () => now);

        await WaitUntilAsync(() => scheduled.Count == 1);
        Assert.True(scheduled.TryDequeue(out var early));
        Assert.Equal(TimeSpan.FromMinutes(5), early.Delay);
        early.Completion.SetResult();

        await WaitUntilAsync(() => scheduled.Count == 1);
        Assert.True(scheduled.TryDequeue(out var due));
        Assert.Equal(TimeSpan.FromMinutes(5), due.Delay);
        Assert.False(due.CancellationToken.IsCancellationRequested);
        Assert.False(execution.IsCompleted);

        now = dueAtUtc;
        due.Completion.SetResult();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(3, result.State.CompletedActivationCount);
        Assert.Equal(
            [
                ProcessActivationCause.Start,
                ProcessActivationCause.Timer,
                ProcessActivationCause.Timer
            ],
            result.Evidence.Select(static evidence => evidence.Cause));
        Assert.Single(
            result.Evidence.SelectMany(static evidence => evidence.Trace),
            static trace => trace.Kind == ProcessTraceEventKind.WaitResolved);
    }

    [Fact]
    public async Task LifecycleControl_PauseInspectReplayFenceAndContinueAreCanonicalAtTheDurableCut()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = CompileTimerPlan(dueAtUtc, "process/durable-task-control-pause");
        var start = Start(plan, "control", "instance/control-pause");
        var now = StartedAtUtc;
        var timer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timerScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                timerScheduled.TrySetResult();
                return timer.Task;
            },
            () => now,
            observations.Enqueue,
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        await timerScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var running = await WaitForObservationAsync(
            observations,
            static result => result.Control.Mode == ProcessControlMode.Running
                && result.Control.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint);

        now = now.AddSeconds(1);
        var pause = Pause(start, running.Control, "control/pause", now);
        await controls.Writer.WriteAsync(pause);
        var paused = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Receipt?.Command.Context.CommandId
                    == pause.Context.CommandId
                && result.Control.Mode == ProcessControlMode.Paused);
        var pausedStatus = DurableTaskProcessStatus.Project(paused);
        Assert.Equal(ProcessControlMode.Paused, pausedStatus.ControlMode);
        Assert.Single(pausedStatus.Runtime.Waits);

        now = now.AddSeconds(1);
        await controls.Writer.WriteAsync(pause);
        var replayed = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Disposition == ProcessControlDecisionDisposition.Replayed
                && result.LatestControlDecision.Receipt?.Command.Context.CommandId == pause.Context.CommandId);
        Assert.Equal(Serialize(paused.Control), Serialize(replayed.Control));

        now = now.AddSeconds(1);
        var staleContinue = Continue(
            start,
            paused.Control,
            "control/continue-stale",
            now,
            new(
                new(paused.Control.ProcessInstanceId, paused.Control.CurrentAttempt.AttemptId),
                running.Control.Revision));
        await controls.Writer.WriteAsync(staleContinue);
        var fenced = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Disposition
                == ProcessControlDecisionDisposition.StaleRevision);
        Assert.Equal(ProcessControlDiagnosticCodes.StaleRevision, Assert.Single(
            fenced.LatestControlDecision!.Diagnostics).Code);
        Assert.Equal(ProcessControlMode.Paused, fenced.Control.Mode);

        now = now.AddSeconds(1);
        var unauthorized = new ContinueProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            new(
                new("control/continue-unauthorized"),
                new("idempotency/control/continue-unauthorized"),
                paused.Control.ProcessInstanceId,
                new(
                    "test-runner",
                    new("authority/other", "tenant/cohesive"),
                    "authorization/other"),
                now,
                Provenance()),
            Expectation(paused.Control));
        await controls.Writer.WriteAsync(unauthorized);
        var unauthorizedResult = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Disposition
                == ProcessControlDecisionDisposition.Unauthorized);
        Assert.Equal(ProcessControlDiagnosticCodes.AuthorityMismatch, Assert.Single(
            unauthorizedResult.LatestControlDecision!.Diagnostics).Code);
        Assert.Equal(Serialize(paused.Control), Serialize(unauthorizedResult.Control));

        now = now.AddSeconds(1);
        var inspect = Inspect(start, paused.Control, "control/inspect", now);
        await controls.Writer.WriteAsync(inspect);
        var inspected = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Disposition
                == ProcessControlDecisionDisposition.Inspected);
        Assert.Equal(Serialize(paused.Control), Serialize(inspected.Control));

        timer.SetResult();
        await Task.Delay(25);
        Assert.False(execution.IsCompleted);

        now = dueAtUtc;
        var @continue = Continue(start, paused.Control, "control/continue", now);
        await controls.Writer.WriteAsync(@continue);
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(ProcessControlMode.Running, result.Control.Mode);
        Assert.Equal(start.Receipt.Request.InitialContinuation, result.State.Continuation);
    }

    [Theory]
    [InlineData("exact-acknowledgement")]
    [InlineData("wrong-acknowledgement")]
    [InlineData("failed-finalizer")]
    public async Task AuthoredCancellationFinalizer_UsesOrdinaryChildRequestAndClosesControlAfterAcknowledgement(
        string scenario)
    {
        var fixture = CancellationFinalizerDurabilityTestFixture.Create();
        var start = new DurableTaskSequentialProcessStart(
            fixture.Start,
            fixture.ActivationContext);
        var initialControl = fixture.Start.CreateInitialState();
        var cancelAtUtc = fixture.Start.AcceptedAtUtc.AddSeconds(1);
        var cancel = ProcessControlTestFixture.Create().Cancel(
            initialControl,
            id: "cancel/durable-task-authored-finalizer",
            issuedAtUtc: cancelAtUtc);
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        await controls.Writer.WriteAsync(cancel);
        var now = cancelAtUtc;

        var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Plan,
            start,
            new DurableRequestBindingCatalog([fixture.Binding]),
            UnexpectedOperation,
            UnexpectedDurableOperation,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                RequestTerminalOutcome outcome = scenario switch
                {
                    "exact-acknowledgement" or "wrong-acknowledgement" => new RequestResultOutcome(
                        target.OutcomeMapping.Completed,
                        fixture.Acknowledgement(scenario == "exact-acknowledgement"
                            ? initialControl.CurrentAttempt.AttemptId
                            : new("process-attempt/wrong"))),
                    "failed-finalizer" => new RequestFailureOutcome(
                        target.OutcomeMapping.Failed,
                        PortableValue.Concrete(
                            ProcessChildFailureContract(),
                            ObservationValue.FromObject(new ProcessChildFailure(
                                new("fail"),
                                [])))),
                    _ => throw new InvalidOperationException($"Unknown test scenario '{scenario}'.")
                };
                var observation = new DurableOperationOutcomeObservation(
                    outcome,
                    replyOrigin: new ProcessInteractionOrigin(
                        target.Definition,
                        scenario == "failed-finalizer" ? new("fail") : new("return"),
                        target.Continuation,
                        new("activation/durable-task-finalizer-child"),
                        new("token/durable-task-finalizer-child"),
                        outcome: scenario == "failed-finalizer" ? new("fail") : new("return")));
                now = now.AddTicks(1);
                return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                    observation,
                    deadlineElapsed: false));
            },
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => now,
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        var exactAcknowledgement = scenario == "exact-acknowledgement";
        var expectedOutcome = exactAcknowledgement
            ? ExecutionTerminalOutcomeKind.Cancelled
            : ExecutionTerminalOutcomeKind.Failed;
        Assert.Equal(
            exactAcknowledgement ? ProcessActivationDisposition.Cancelled : ProcessActivationDisposition.Failed,
            result.Disposition);
        Assert.Equal(
            exactAcknowledgement ? ProcessControlMode.Cancelled : ProcessControlMode.CancellationFailed,
            result.Control.Mode);
        Assert.Equal(expectedOutcome, result.State.Terminal.Kind);
        Assert.Equal(
            expectedOutcome,
            result.Control.CancellationFinalization?.Outcome);
        var status = DurableTaskProcessStatus.Project(result);
        Assert.Equal(result.Control.Mode, status.ControlMode);
        Assert.Equal(expectedOutcome, status.TerminalOutcome.Kind);
        Assert.Single(result.DurableOperations);
        Assert.Equal(DurableOperationStatus.Dispositioned, result.DurableOperations[0].State.Status);
        Assert.Equal(2, result.Evidence.Length);
        Assert.Equal(2, result.Control.CurrentAttempt.SafePoints.Length);
    }

    [Fact]
    public async Task AuthoredCancellationFinalizer_WaitsForPropagatedChildClosureBeforeStarting()
    {
        var finalizer = CancellationFinalizerDurabilityTestFixture.Create();
        var child = ProcessAuthoring.Create<string, string>(
            new(
                new("process/tests/durable-task-cancellable-child"),
                new("revision/1"),
                new("return"),
                ProcessRecoveryPolicy.ContinueAttempt,
                Provenance()),
            process => process.Return(new("return"), process.Input.Value));
        var childProtocol = child.InvocationProtocol(
            new("request/tests/durable-task-cancellable-child"),
            new("revision/1"),
            ProcessInvocationResponsePolicy.ReconciledJoin(TimeSpan.FromDays(30)),
            Provenance());
        var catalogValidation = InteractionContractCatalog.TryCreate(
            [.. childProtocol.Documents, .. finalizer.Protocol.Documents],
            out var catalog);
        Assert.True(catalogValidation.IsValid, Format(catalogValidation.Diagnostics));
        var parent = Compile(
            Definition(
                "child/run",
                [
                    new InvokeProcessProcessNode(
                        new("child/run"),
                        child.Reference,
                        childProtocol.Request,
                        childProtocol.OutcomeMapping,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        ProcessChildPurpose.Work,
                        ProcessChildCancellationPolicy.Propagate,
                        [
                            new(new("child/completed"), childProtocol.OutcomeMapping.Completed, new(Edge("edge/child-completed", "return"))),
                            new(new("child/failed"), childProtocol.OutcomeMapping.Failed, new(Edge("edge/child-failed", "fail"))),
                            new(new("child/cancelled"), childProtocol.OutcomeMapping.Cancelled, new(Edge("edge/child-cancelled", "fail"))),
                            new(new("child/terminated"), childProtocol.OutcomeMapping.Terminated, new(Edge("edge/child-terminated", "fail")))
                        ]),
                    new ReturnProcessNode(new("return"), Expr.Const("done")),
                    new FailProcessNode(new("fail"), Expr.Const("failed")),
                    new CancellationFinalizerProcessNode(
                        new("cancel/finalize"),
                        finalizer.Protocol.Process.Reference,
                        finalizer.Protocol.Request,
                        finalizer.Protocol.OutcomeMapping)
                ]),
            Assert.IsType<InteractionContractCatalog>(catalog),
            [
                new(
                    child.Reference,
                    ProcessDefinitionLinkKind.Process,
                    child.Definition.Input,
                    child.Definition.Result,
                    [],
                    child.Definition.RecoveryPolicy),
                new(
                    finalizer.Protocol.Process.Reference,
                    ProcessDefinitionLinkKind.Process,
                    finalizer.Protocol.Process.Definition.Input,
                    finalizer.Protocol.Process.Definition.Result,
                    [],
                    finalizer.Protocol.Process.Definition.RecoveryPolicy)
            ],
            "process/tests/durable-task-propagated-cancellation-parent");
        var start = Start(parent, "input", "instance/durable-task-propagated-cancellation");
        var now = StartedAtUtc;
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        var ordinaryResult = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var childScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];
        ProcessChildRequestTarget? ordinaryTarget = null;

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            parent,
            start,
            new DurableRequestBindingCatalog(
            [
                childProtocol.BindDurably(
                    3,
                    TimeSpan.FromMinutes(1),
                    DurableOperationIdempotencyEvidence.TargetDeduplication,
                    reconciliationTarget: new(child.Reference, new("return"))),
                finalizer.Binding
            ]),
            UnexpectedOperation,
            UnexpectedDurableOperation,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                if (target.Definition == child.Reference)
                {
                    ordinaryTarget = target;
                    childScheduled.TrySetResult();
                    return ordinaryResult.Task;
                }
                return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                    new DurableOperationOutcomeObservation(
                        new RequestResultOutcome(
                            target.OutcomeMapping.Completed,
                            finalizer.Acknowledgement(start.Receipt.Request.InitialContinuation.ProcessAttemptId)),
                        replyOrigin: new ProcessInteractionOrigin(
                            target.Definition,
                            new("return"),
                            target.Continuation,
                            new("activation/finalizer-after-child"),
                            new("token/finalizer-after-child"),
                            outcome: new("return"))),
                    deadlineElapsed: false));
            },
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => now,
            observations.Enqueue,
            dispatchChildCancellation: intent =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(ordinaryTarget);
                Assert.Equal(target.Continuation, intent.ChildContinuation);
                ordinaryResult.TrySetResult(CancelledTypedProcessChild(intent.RequestEmission, target));
                return Task.CompletedTask;
            },
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        await childScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var running = await WaitForObservationAsync(
            observations,
            static result => result.Control.Mode == ProcessControlMode.Running
                && result.State.Children.Any(static child => child.Disposition == ProcessChildDisposition.Active));
        now = now.AddSeconds(1);
        await controls.Writer.WriteAsync(new CancelProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(start, "cancel/propagated-child", now),
            Expectation(running.Control),
            new("operator.cancel")));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, result.State.Terminal.Kind);
        var ordinary = result.State.Children.Single(item => item.Node.Value == "child/run");
        Assert.Equal(ProcessChildDisposition.CancellationSettled, ordinary.Disposition);
        Assert.NotNull(ordinary.CancellationClosure);
        Assert.Equal(
            ProcessChildDisposition.Completed,
            result.State.Children.Single(item => item.Node.Value == "cancel/finalize").Disposition);
        Assert.Contains(
            result.Evidence.SelectMany(static item => item.Trace),
            static item => item.Kind == ProcessTraceEventKind.ChildCancellationSettled);
    }

    [Fact]
    public async Task TwoChildScope_WaitsForBothClosuresBeforeSchedulingFinalizer()
    {
        var (fixture, child) = CancellationFinalizerDurabilityTestFixture.CreateTwoChildScope();
        var start = new DurableTaskSequentialProcessStart(fixture.Start, fixture.ActivationContext);
        var now = fixture.Start.AcceptedAtUtc;
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        ConcurrentDictionary<EmissionId, PendingChild> pending = [];
        ConcurrentQueue<ProcessChildCancellationIntent> cancellations = [];
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];
        var finalizerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Plan, start,
            new DurableRequestBindingCatalog(
            [
                fixture.Binding,
                child.BindDurably(maxAttempts: 3, claimLease: TimeSpan.FromMinutes(1),
                    DurableOperationIdempotencyEvidence.TargetDeduplication,
                    reconciliationTarget: new(child.Process.Reference, new("return")))
            ]),
            UnexpectedOperation, UnexpectedDurableOperation,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                if (target.Definition == child.Process.Reference)
                {
                    var completion = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    Assert.True(pending.TryAdd(invocation.Request.Context.EmissionId, new(target, completion)));
                    return completion.Task;
                }
                Assert.Equal(fixture.Protocol.Process.Reference, target.Definition);
                Assert.All(pending.Values, item => Assert.True(item.Completion.Task.IsCompleted));
                Assert.True(finalizerStarted.TrySetResult());
                return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                    new DurableOperationOutcomeObservation(
                        new RequestResultOutcome(target.OutcomeMapping.Completed,
                            fixture.Acknowledgement(start.Receipt.Request.InitialContinuation.ProcessAttemptId)),
                        replyOrigin: new ProcessInteractionOrigin(target.Definition, new("return"), target.Continuation,
                            new("activation/scope-finalizer"), new("token/scope-finalizer"), outcome: new("return"))),
                    deadlineElapsed: false));
            },
            UnexpectedReconciliation, UnexpectedInteraction, TestDurableTimer, () => now,
            observations.Enqueue,
            dispatchChildCancellation: intent =>
            {
                cancellations.Enqueue(intent);
                return Task.CompletedTask;
            },
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        await WaitUntilAsync(() => pending.Count == 2);
        var running = await WaitForObservationAsync(observations,
            result => result.Control.Mode == ProcessControlMode.Running && result.State.Children.Length == 2);
        now = now.AddSeconds(1);
        await controls.Writer.WriteAsync(new CancelProcessCommand(ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(start, "cancel/two-child-scope", now), Expectation(running.Control), new("operator.cancel")));
        await WaitUntilAsync(() => cancellations.Count == 2);
        Assert.False(finalizerStarted.Task.IsCompleted);
        var ordered = pending.OrderBy(pair => pair.Key.Value, StringComparer.Ordinal).ToArray();
        ordered[0].Value.Completion.SetResult(CancelledTypedProcessChild(ordered[0].Key, ordered[0].Value.Target));
        Assert.False(execution.IsCompleted);
        Assert.False(finalizerStarted.Task.IsCompleted);
        now = now.AddSeconds(1);
        ordered[1].Value.Completion.SetResult(CancelledTypedProcessChild(ordered[1].Key, ordered[1].Value.Target));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(finalizerStarted.Task.IsCompleted);
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, result.State.Terminal.Kind);
        Assert.Equal(2, result.State.Children.Count(item => item.Disposition == ProcessChildDisposition.CancellationSettled));
        Assert.Equal(2, cancellations.Select(item => item.IntentId).Distinct().Count());
        Assert.All(result.State.Children.Where(item => item.Node.Value.StartsWith("child/", StringComparison.Ordinal)),
            item => Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, item.CancellationClosure?.Outcome));
    }

    [Fact]
    public async Task LifecycleControl_PauseDuringHostWorkDefersAndStopsAtTheExactSafePoint()
    {
        var transition = DefinitionReference("transition/control/active", '8');
        var plan = Compile(
            Definition(
                "transition",
                [
                    new InvokeTransitionProcessNode(
                        new("transition"),
                        transition,
                        Expr.Const("entity/1"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/transition-cut", "cut"))),
                    new DurableCutProcessNode(new("cut"), Edge("edge/cut-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))
                ]),
            definitions:
            [new(transition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract)],
            definitionId: "process/durable-task-control-active-pause");
        var start = Start(plan, "active", "instance/control-active-pause");
        var now = StartedAtUtc;
        var activity = new TaskCompletionSource<ProcessOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            _ => activity.Task,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) => Task.CompletedTask,
            () => now,
            observations.Enqueue,
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        var active = await WaitForObservationAsync(
            observations,
            static result => result.Control.CurrentAttempt.Phase == ProcessControlExecutionPhase.InActivation);
        var activeStatus = DurableTaskProcessStatus.Project(active);
        var activeActivation = Assert.IsType<ExecutionActivationStatus>(activeStatus.ActiveActivation);
        Assert.Equal(active.Control.CurrentAttempt.AttemptId, activeActivation.AttemptId);
        now = now.AddSeconds(1);
        var pause = Pause(start, active.Control, "control/pause-active", now);
        await controls.Writer.WriteAsync(pause);
        var deferred = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Receipt?.Command.Context.CommandId
                    == pause.Context.CommandId
                && result.LatestControlDecision.Disposition
                    == ProcessControlDecisionDisposition.DeferredToSafePoint);
        Assert.Equal(ProcessControlMode.PauseRequested, deferred.Control.Mode);
        Assert.False(execution.IsCompleted);

        now = now.AddSeconds(1);
        activity.SetResult(ProcessOperationResult.Completed(StringValue("active")));
        var paused = await WaitForObservationAsync(
            observations,
            static result => result.Control.Mode == ProcessControlMode.Paused
                && result.Control.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint);
        Assert.Equal(ProcessActivationDisposition.DurableCut, paused.Disposition);
        Assert.False(execution.IsCompleted);

        now = now.AddSeconds(1);
        await controls.Writer.WriteAsync(Continue(start, paused.Control, "control/continue-active", now));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(ProcessControlMode.Running, result.Control.Mode);
    }

    [Fact]
    public async Task LifecycleControl_RestartAttemptReplacesCanonicalLineageAndAbandonsOldTimer()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = Compile(
            Definition(
                "timer",
                [
                    new TimerProcessNode(
                        new("timer"),
                        Expr.Const(dueAtUtc),
                        Edge("edge/timer-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))
                ],
                ProcessRecoveryPolicy.RestartAttempt),
            definitionId: "process/durable-task-control-restart");
        var start = Start(plan, "restart", "instance/control-restart");
        var now = StartedAtUtc;
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        ConcurrentQueue<ScheduledTimer> timers = [];
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                timers.Enqueue(new(delay, cancellationToken, completion));
                return completion.Task;
            },
            () => now,
            observations.Enqueue,
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        await WaitUntilAsync(() => timers.Count == 1);
        var running = await WaitForObservationAsync(
            observations,
            static result => result.Control.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint);
        now = now.AddSeconds(1);
        var restart = Restart(start, running.Control, "control/restart", now, new("process-attempt/2"));
        await controls.Writer.WriteAsync(restart);

        var restarted = await WaitForObservationAsync(
            observations,
            result => result.LatestControlDecision?.Receipt?.Command.Context.CommandId
                == restart.Context.CommandId);
        Assert.Equal(ProcessControlDecisionDisposition.Applied, restarted.LatestControlDecision?.Disposition);
        Assert.Equal(new ProcessAttemptId("process-attempt/2"), restarted.Control.CurrentAttempt.AttemptId);

        await WaitUntilAsync(() => timers.Count == 2 || execution.IsCompleted);
        Assert.False(
            execution.IsCompleted,
            execution.Exception?.GetBaseException().ToString() ?? "Restart execution completed before scheduling the replacement timer.");
        Assert.True(timers.TryDequeue(out var abandoned));
        Assert.True(abandoned.CancellationToken.IsCancellationRequested);
        Assert.True(timers.TryDequeue(out var replacement));
        Assert.Equal(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1), replacement.Delay);
        now = dueAtUtc;
        replacement.Completion.SetResult();

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(new ProcessAttemptId("process-attempt/2"), result.State.Continuation.ProcessAttemptId);
        Assert.Equal(
            [ProcessControlAttemptDisposition.Abandoned, ProcessControlAttemptDisposition.Current],
            result.Control.Attempts.Select(static attempt => attempt.Disposition));
        Assert.Equal(restart.Context.CommandId, result.Control.Attempts[0].Closure?.CommandId);
        Assert.Equal(
            [
                start.Receipt.Request.InitialContinuation.ProcessAttemptId,
                new ProcessAttemptId("process-attempt/2"),
                new ProcessAttemptId("process-attempt/2")
            ],
            result.Traces.Select(static trace => trace.Continuation!.ProcessAttemptId));
    }

    [Fact]
    public async Task LifecycleControl_RestartAttemptClosesPropagatedChildBeforeStartingReplacement()
    {
        var fixture = CompileChildParentPlan(ProcessRecoveryPolicy.RestartAttempt);
        var start = Start(fixture.Parent, "restart-child", "instance/control-restart-child");
        var now = StartedAtUtc;
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        ConcurrentDictionary<EmissionId, PendingChild> pending = [];
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];
        var dispatched = new TaskCompletionSource<ProcessChildCancellationIntent>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Parent,
            start,
            new DurableRequestBindingCatalog([fixture.Binding]),
            UnexpectedOperation,
            UnexpectedDurableOperation,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                var completion = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Assert.True(pending.TryAdd(
                    invocation.Request.Context.EmissionId,
                    new(target, completion)));
                return completion.Task;
            },
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => now,
            observations.Enqueue,
            dispatchChildCancellation: intent =>
            {
                dispatched.TrySetResult(intent);
                return Task.CompletedTask;
            },
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        await WaitUntilAsync(() => pending.Count == 1);
        var abandoned = Assert.Single(pending);
        var running = await WaitForObservationAsync(
            observations,
            static result => result.Control.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint
                && result.State.Children.Length == 1);
        now = now.AddSeconds(1);
        var restart = Restart(start, running.Control, "control/restart-child", now, new("process-attempt/2"));
        await controls.Writer.WriteAsync(restart);

        var intent = await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(abandoned.Key, intent.RequestEmission);
        Assert.Equal(abandoned.Value.Target.Continuation, intent.ChildContinuation);
        Assert.Equal(start.Receipt.Request.InitialContinuation, intent.ParentContinuation);
        Assert.Single(pending);
        Assert.False(execution.IsCompleted);

        abandoned.Value.Completion.SetResult(CancelledChild(abandoned.Key, abandoned.Value.Target));
        await WaitUntilAsync(() => pending.Count == 2 || execution.IsCompleted);
        Assert.False(
            execution.IsCompleted,
            execution.Exception?.GetBaseException().ToString()
            ?? "Restart execution completed before scheduling the replacement child.");
        var replacement = Assert.Single(pending, candidate => candidate.Key != abandoned.Key);
        Assert.NotEqual(abandoned.Value.Target.Continuation, replacement.Value.Target.Continuation);
        Assert.NotEqual(abandoned.Key, replacement.Key);

        replacement.Value.Completion.SetResult(CompletedChild(replacement.Key, replacement.Value.Target));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(new ProcessAttemptId("process-attempt/2"), result.State.Continuation.ProcessAttemptId);
        Assert.Equal(ProcessChildDisposition.Completed, Assert.Single(result.State.Children).Disposition);
        Assert.Equal(
            [ProcessControlAttemptDisposition.Abandoned, ProcessControlAttemptDisposition.Current],
            result.Control.Attempts.Select(static attempt => attempt.Disposition));
        var abandonedOperation = result.DurableOperations.Single(operation =>
            operation.State.OperationId == abandoned.Key);
        Assert.Equal(
            DurableTaskDurableOperationDisposition.ResultDispositioned,
            abandonedOperation.Disposition);
        Assert.Equal(DurableOperationResultArrival.Stale, abandonedOperation.State.Admission?.Arrival);
        Assert.Equal(
            DurableOperationAdmissionDisposition.Rejected,
            abandonedOperation.State.Admission?.Disposition);
        Assert.Equal(
            [
                start.Receipt.Request.InitialContinuation.ProcessAttemptId,
                new ProcessAttemptId("process-attempt/2"),
                new ProcessAttemptId("process-attempt/2")
            ],
            result.Traces.Select(static trace => trace.Continuation!.ProcessAttemptId));
    }

    [Fact]
    public async Task LifecycleControl_CancelAndTerminateRemainDistinctFromTransportCancellation()
    {
        var cancelled = await RunTerminalControlAsync(terminate: false);
        Assert.Equal(ProcessControlMode.Cancelled, cancelled.Result.Control.Mode);
        Assert.Equal(ProcessActivationDisposition.Cancelled, cancelled.Result.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, cancelled.Result.State.Terminal.Kind);
        Assert.True(cancelled.TimerCancellation.IsCancellationRequested);
        var cancelledStatus = DurableTaskProcessStatus.Project(cancelled.Result);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, cancelledStatus.TerminalOutcome.Kind);
        Assert.Equal(ExecutionStatusDisclosure.Redacted, cancelledStatus.TerminalOutcome.Detail?.Disclosure);
        var cancelledStatusJson = DurableTaskProcessDataConverter.Create().Serialize(cancelledStatus)!;
        Assert.Contains("operator.cancel", Serialize(cancelled.Result));
        Assert.DoesNotContain("operator.cancel", cancelledStatusJson, StringComparison.Ordinal);
        Assert.DoesNotContain("control/cancel", cancelledStatusJson, StringComparison.Ordinal);
        Assert.Equal(2, cancelled.Result.Traces.Length);
        Assert.Equal(cancelled.Result.Evidence[^1].Activation, cancelled.Result.Traces[^1].Activation);
        Assert.Equal("cancelled", cancelled.Result.Traces[^1].Disposition);

        var terminated = await RunTerminalControlAsync(terminate: true);
        Assert.Equal(ProcessControlMode.Terminated, terminated.Result.Control.Mode);
        Assert.Equal(ProcessActivationDisposition.DurableCut, terminated.Result.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, terminated.Result.State.Terminal.Kind);
        Assert.True(terminated.TimerCancellation.IsCancellationRequested);
        var terminatedStatus = DurableTaskProcessStatus.Project(terminated.Result);
        Assert.Equal(ExecutionTerminalOutcomeKind.Terminated, terminatedStatus.TerminalOutcome.Kind);
        Assert.Equal(ExecutionStatusDisclosure.Redacted, terminatedStatus.TerminalOutcome.Detail?.Disclosure);
    }

    [Fact]
    public async Task Timer_ForkWinnerCancelsThePhysicalProjectionOfTheClosedCanonicalWait()
    {
        var firstDueAtUtc = StartedAtUtc.AddMinutes(1);
        var secondDueAtUtc = StartedAtUtc.AddMinutes(2);
        var plan = CompileForkTimerPlan(firstDueAtUtc, secondDueAtUtc);
        var start = Start(plan, "timer-fork", "instance/timer-fork");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var forked = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation(initial, ProcessActivationCause.Start, start),
            RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.DurableCut, forked.Disposition);
        var resumed = start.ContinueFrom(new(
            forked.Disposition,
            forked.State,
            ControlAfter(start, plan, initial, forked),
            null,
            forked.Emissions,
            forked.InputAdmissions,
            forked.Diagnostics,
            [forked.Evidence]));
        var now = StartedAtUtc;
        var continueAsNewCount = 0;
        ConcurrentQueue<ScheduledTimer> scheduled = [];

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            resumed,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                if (delay == TimeSpan.Zero)
                {
                    return Task.CompletedTask;
                }
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scheduled.Enqueue(new(delay, cancellationToken, completion));
                return completion.Task;
            },
            () => now,
            continueAsNew: next =>
            {
                Interlocked.Increment(ref continueAsNewCount);
                return Task.CompletedTask;
            });

        await WaitUntilAsync(() => scheduled.Count == 2);
        var timers = scheduled.OrderBy(static timer => timer.Delay).ToArray();
        Assert.Equal(
            [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)],
            timers.Select(static timer => timer.Delay));

        now = firstDueAtUtc;
        timers[0].Completion.SetResult();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(0, continueAsNewCount);
        Assert.False(timers[0].CancellationToken.IsCancellationRequested);
        Assert.True(timers[1].CancellationToken.IsCancellationRequested);
        var timerWaits = result.State.Waits.Where(static wait => wait.Kind == ProcessWaitKind.Timer).ToArray();
        Assert.Equal(2, timerWaits.Length);
        Assert.All(timerWaits, static wait => Assert.False(wait.Active));
        Assert.Single(
            result.Evidence.SelectMany(static evidence => evidence.Trace),
            static trace => trace.Kind == ProcessTraceEventKind.WaitResolved
                && trace.Node.Value.StartsWith("timer/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(10, 0, "clause/interaction", true)]
    [InlineData(0, 10, "clause/timer", false)]
    [InlineData(10, 10, "clause/interaction", true)]
    public async Task AwaitMatch_InteractionAndTimerRaceUsesCanonicalPriorityAndClauseTieBreak(
        int interactionPriority,
        int timerPriority,
        string expectedWinner,
        bool completeTimerFirst)
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var fixture = CompileAwaitMatchPlan(
            interactionPriority,
            timerPriority,
            $"process/durable-task-await-match-{interactionPriority}-{timerPriority}-{completeTimerFirst}");
        var start = Start(fixture.Plan, InstantValue(dueAtUtc), "instance/await-match-race");
        var now = StartedAtUtc;
        var timer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interaction = new TaskCompletionSource<ProcessActivationInput>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var timerScheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactionWaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitRegistered = new TaskCompletionSource<DurableTaskSequentialProcessResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            () =>
            {
                interactionWaitStarted.TrySetResult();
                return interaction.Task;
            },
            (delay, cancellationToken) =>
            {
                Assert.False(cancellationToken.IsCancellationRequested);
                timerScheduled.TrySetResult(delay);
                return timer.Task;
            },
            () => now,
            result =>
            {
                if (result.State.Waits.Any(static wait =>
                        wait.Active && wait.Kind == ProcessWaitKind.AwaitMatch))
                {
                    waitRegistered.TrySetResult(result);
                }
            });

        Assert.Equal(TimeSpan.FromMinutes(5), await timerScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await interactionWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var registeredResult = await waitRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var input = AwaitMatchInput(fixture, registeredResult, "emission/await-match-race");
        now = dueAtUtc;
        if (completeTimerFirst)
        {
            timer.SetResult();
            interaction.SetResult(input);
        }
        else
        {
            interaction.SetResult(input);
            timer.SetResult();
        }

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        var initial = ProcessReferenceInterpreter.Create(fixture.Plan, start.Receipt);
        var registered = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            initial,
            Activation(initial, ProcessActivationCause.Start, start),
            RejectingHost.Instance);
        var expected = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            registered.State,
            Activation(
                registered.State,
                ProcessActivationCause.Interaction,
                start,
                dueAtUtc,
                [input]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(new ExecutionNodeId(expectedWinner), Assert.Single(result.State.Waits).WinnerClause);
        Assert.Equal(Serialize(expected.State), Serialize(result.State));
        Assert.Equal(
            [Serialize(registered.Evidence), Serialize(expected.Evidence)],
            result.Evidence.Select(Serialize));
        var admission = Assert.Single(result.InputAdmissions);
        Assert.Equal(
            expectedWinner == "clause/interaction"
                ? ProcessInputAdmissionDisposition.Consumed
                : ProcessInputAdmissionDisposition.Observed,
            admission.Disposition);
    }

    [Fact]
    public async Task AwaitMatch_MultipleDueTimersUseCanonicalPriorityIndependentOfPhysicalCompletion()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = CompileAwaitMatchTimerPlan(dueAtUtc);
        var now = StartedAtUtc;
        ConcurrentQueue<ScheduledTimer> scheduled = [];

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            Start(plan, "timers", "instance/await-match-timers"),
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scheduled.Enqueue(new(delay, cancellationToken, completion));
                return completion.Task;
            },
            () => now);

        await WaitUntilAsync(() => scheduled.Count == 2);
        var timers = scheduled.ToArray();
        Assert.All(timers, timer => Assert.Equal(TimeSpan.FromMinutes(5), timer.Delay));
        now = dueAtUtc;
        foreach (var timer in timers)
        {
            timer.Completion.SetResult();
        }

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(new ExecutionNodeId("clause/high"), Assert.Single(result.State.Waits).WinnerClause);
        Assert.Equal(StringValue("high"), result.State.Terminal.Detail?.Value);
    }

    [Fact]
    public async Task AwaitMatch_QueuedInputBeforeRegistrationRetainsCanonicalEarlyEvidence()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var fixture = CompileAwaitMatchPlan(
            interactionPriority: 10,
            timerPriority: 0,
            "process/durable-task-await-match-early");
        var start = Start(fixture.Plan, InstantValue(dueAtUtc), "instance/await-match-early");
        var initial = ProcessReferenceInterpreter.Create(fixture.Plan, start.Receipt);
        var token = Assert.Single(initial.Tokens);
        var input = AwaitMatchInput(
            fixture,
            initial.Continuation,
            token.Id,
            waitRegistrationId: null,
            "emission/await-match-early");
        var scheduledTimers = 0;

        var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            () => Task.FromResult(input),
            (delay, cancellationToken) =>
            {
                Interlocked.Increment(ref scheduledTimers);
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            () => StartedAtUtc);

        var expectedFirst = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            initial,
            Activation(
                initial,
                ProcessActivationCause.Start,
                start,
                inputs: [input]),
            RejectingHost.Instance);
        var expected = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            expectedFirst.State,
            Activation(expectedFirst.State, ProcessActivationCause.Continue, start),
            RejectingHost.Instance);

        Assert.Equal(0, scheduledTimers);
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(Serialize(expected.State), Serialize(result.State));
        Assert.Contains(
            result.Evidence.SelectMany(static evidence => evidence.Trace),
            static trace => trace.Kind == ProcessTraceEventKind.InputAdmitted
                && trace.InputReason == ProcessInputAdmissionReason.Early);
    }

    [Fact]
    public async Task AwaitMatch_MissingDuplicateAndStaleInputsRetainAuthoredCanonicalDispositions()
    {
        var dueAtUtc = StartedAtUtc.AddDays(1);
        var fixture = CompileAwaitMatchPlan(
            interactionPriority: 10,
            timerPriority: 0,
            "process/durable-task-await-match-input-policy");
        var start = Start(fixture.Plan, InstantValue(dueAtUtc), "instance/await-match-input-policy");
        ConcurrentQueue<TaskCompletionSource<ProcessActivationInput>> waiters = [];
        DurableTaskSequentialProcessResult? observed = null;

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            () =>
            {
                var waiter = new TaskCompletionSource<ProcessActivationInput>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Enqueue(waiter);
                return waiter.Task;
            },
            (delay, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
            () => StartedAtUtc,
            result => observed = result);

        await WaitUntilAsync(() => observed?.State.Waits.Any(static wait => wait.Active) == true
            && waiters.Count == 1);
        var waiting = observed!;
        var incompatible = AwaitMatchInput(
            fixture,
            waiting,
            "emission/await-match-incompatible",
            fixture.AlternateEventContract);
        Assert.True(waiters.TryDequeue(out var missingWaiter));
        missingWaiter.SetResult(incompatible);

        await WaitUntilAsync(() => observed?.InputAdmissions.Length == 1 && waiters.Count == 1);
        Assert.True(waiters.TryDequeue(out var duplicateWaiter));
        duplicateWaiter.SetResult(incompatible);

        await WaitUntilAsync(() => observed?.InputAdmissions.Length == 2 && waiters.Count == 1);
        var activeWait = Assert.Single(observed!.State.Waits, static wait => wait.Active);
        var stale = AwaitMatchInput(
            fixture,
            new(
                observed.State.Continuation.ProcessInstanceId,
                new("process-attempt/stale")),
            activeWait.Token,
            activeWait.RegistrationId,
            "emission/await-match-stale");
        Assert.True(waiters.TryDequeue(out var staleWaiter));
        staleWaiter.SetResult(stale);

        await WaitUntilAsync(() => observed?.InputAdmissions.Length == 3 && waiters.Count == 1);
        var accepted = AwaitMatchInput(
            fixture,
            observed!,
            "emission/await-match-accepted");
        Assert.True(waiters.TryDequeue(out var acceptedWaiter));
        acceptedWaiter.SetResult(accepted);
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(
            [
                ProcessInputAdmissionDisposition.DeadLettered,
                ProcessInputAdmissionDisposition.DeadLettered,
                ProcessInputAdmissionDisposition.Rejected,
                ProcessInputAdmissionDisposition.Consumed
            ],
            result.InputAdmissions.Select(static admission => admission.Disposition));
        Assert.Equal(
            [
                ProcessInputAdmissionReason.MissingTarget,
                ProcessInputAdmissionReason.Duplicate,
                ProcessInputAdmissionReason.Stale,
                ProcessInputAdmissionReason.Consumed
            ],
            result.InputAdmissions.Select(static admission => admission.Reason));
    }

    [Fact]
    public async Task Signal_TargetResolutionAndDeliveryPreserveTheExactCanonicalEnvelope()
    {
        var fixture = CompileSignalFixture("process/durable-task-signal-exact");
        var receiverStart = Start(fixture.Receiver, "receiver", "instance/signal-exact-receiver");
        var receiverInitial = ProcessReferenceInterpreter.Create(fixture.Receiver, receiverStart.Receipt);
        var target = new ProcessTokenInteractionTarget(
            receiverInitial.Continuation,
            Assert.Single(receiverInitial.Tokens).Id);
        var senderStart = Start(fixture.Sender, "payload", "instance/signal-exact-sender");
        List<ProcessSignalTargetResolution> resolutions = [];
        List<SignalEnvelope> deliveries = [];

        var actual = await DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Sender,
            senderStart,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc,
            resolveSignalTarget: resolution =>
            {
                resolutions.Add(resolution);
                return Task.FromResult(ProcessSignalTargetResult.Resolved(target));
            },
            deliverSignal: signal =>
            {
                deliveries.Add(signal);
                return Task.CompletedTask;
            });

        var initial = ProcessReferenceInterpreter.Create(fixture.Sender, senderStart.Receipt);
        var expected = ProcessReferenceInterpreter.Activate(
            fixture.Sender,
            initial,
            Activation(initial, ProcessActivationCause.Start, senderStart),
            new FixedSignalTargetHost(target));

        Assert.Equal(ProcessActivationDisposition.Completed, actual.Disposition);
        Assert.Equal(Serialize(expected.State), Serialize(actual.State));
        Assert.Equal(Serialize(expected.Evidence), Serialize(Assert.Single(actual.Evidence)));
        Assert.Equal(expected.Emissions.Select(Serialize), actual.Emissions.Select(Serialize));
        var resolution = Assert.Single(resolutions);
        Assert.Equal("route/process", resolution.Value.Value?.GetRequiredString());
        Assert.Equal(senderStart.Receipt.Request.InitialContinuation, resolution.Continuation);
        Assert.Equal(new ExecutionNodeId("signal"), resolution.Node);
        var signal = Assert.Single(deliveries);
        Assert.Equal(Assert.Single(actual.Emissions), signal);
        Assert.Equal(fixture.Contract, signal.Contract);
        Assert.Equal(StringValue("payload"), signal.Payload);
        Assert.Equal(target, signal.Target);
        Assert.Equal(senderStart.ActivationContext.CorrelationId, signal.Context.CorrelationId);
        Assert.Equal(senderStart.ActivationContext.Delivery, signal.Context.Delivery);
        Assert.Equal(senderStart.ActivationContext.Provenance, signal.Context.Provenance);
        var origin = Assert.IsType<ProcessInteractionOrigin>(signal.Context.Origin);
        Assert.Equal(fixture.Sender.DefinitionReference, origin.Definition);
        Assert.Equal(senderStart.Receipt.Request.InitialContinuation, origin.Continuation);
        Assert.Equal(new ExecutionNodeId("signal"), origin.Node);
    }

    [Fact]
    public async Task Signal_RecipientRetainsMissingStaleDuplicateAndConsumedCanonicalDispositions()
    {
        var fixture = CompileSignalFixture("process/durable-task-signal-admission");
        var receiverStart = Start(fixture.Receiver, "receiver", "instance/signal-admission-receiver");
        var receiverInitial = ProcessReferenceInterpreter.Create(fixture.Receiver, receiverStart.Receipt);
        var receiverToken = Assert.Single(receiverInitial.Tokens).Id;
        var correct = new ProcessTokenInteractionTarget(receiverInitial.Continuation, receiverToken);
        var missing = new ProcessTokenInteractionTarget(receiverInitial.Continuation, new("token/missing"));
        var stale = new ProcessTokenInteractionTarget(
            new(receiverInitial.Continuation.ProcessInstanceId, new("process-attempt/stale")),
            receiverToken);
        var missingSignal = await EmitSignalAsync(fixture.Sender, "sender/missing", missing);
        var staleSignal = await EmitSignalAsync(fixture.Sender, "sender/stale", stale);
        var first = await EmitSignalAsync(fixture.Sender, "sender/first", correct);
        var second = await EmitSignalAsync(fixture.Sender, "sender/second", correct);
        Queue<ProcessActivationInput> interactions = new([
            new(missing, missingSignal),
            new(stale, staleSignal),
            new(correct, first),
            new(correct, first),
            new(correct, second)
        ]);

        var actual = await DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Receiver,
            receiverStart,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            () => Task.FromResult(interactions.Dequeue()),
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1));

        var firstDecision = Activate(receiverInitial, ProcessActivationCause.Start, new(missing, missingSignal));
        var staleDecision = Activate(firstDecision.State, ProcessActivationCause.Interaction, new(stale, staleSignal));
        var firstConsumed = Activate(staleDecision.State, ProcessActivationCause.Interaction, new(correct, first));
        var continued = Activate(firstConsumed.State, ProcessActivationCause.Continue);
        var duplicate = Activate(continued.State, ProcessActivationCause.Interaction, new(correct, first));
        var secondConsumed = Activate(duplicate.State, ProcessActivationCause.Interaction, new(correct, second));
        var expected = new[]
        {
            firstDecision,
            staleDecision,
            firstConsumed,
            continued,
            duplicate,
            secondConsumed
        };

        Assert.Equal(ProcessActivationDisposition.Completed, actual.Disposition);
        Assert.Empty(interactions);
        Assert.Equal(Serialize(secondConsumed.State), Serialize(actual.State));
        Assert.Equal(expected.Select(static decision => Serialize(decision.Evidence)), actual.Evidence.Select(Serialize));
        Assert.Equal(
            expected.SelectMany(static decision => decision.InputAdmissions).Select(Serialize),
            actual.InputAdmissions.Select(Serialize));
        Assert.Equal(
            [
                ProcessInputAdmissionReason.MissingTarget,
                ProcessInputAdmissionReason.Stale,
                ProcessInputAdmissionReason.Consumed,
                ProcessInputAdmissionReason.Duplicate,
                ProcessInputAdmissionReason.Consumed
            ],
            actual.InputAdmissions.Select(static admission => admission.Reason));
        var waits = actual.State.Waits
            .Where(static wait => wait.Kind == ProcessWaitKind.AwaitMatch)
            .OrderBy(static wait => wait.Node.Value, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, waits.Length);
        Assert.Equal(first.Context.EmissionId, waits[0].WinnerInput);
        Assert.Equal(second.Context.EmissionId, waits[1].WinnerInput);

        ProcessActivationDecision Activate(
            ProcessContinuationState state,
            ProcessActivationCause cause,
            ProcessActivationInput? input = null) => ProcessReferenceInterpreter.Activate(
            fixture.Receiver,
            state,
            Activation(
                state,
                cause,
                receiverStart,
                cause == ProcessActivationCause.Start ? StartedAtUtc : StartedAtUtc.AddMinutes(1),
                input is null ? [] : [input]),
            RejectingHost.Instance);
    }

    [Fact]
    public async Task SignalDelivery_FailsClosedForActivationLocalAndNonProcessTargets()
    {
        var fixture = CompileSignalFixture("process/durable-task-signal-delivery-boundary");
        var receiverStart = Start(fixture.Receiver, "receiver", "instance/signal-delivery-boundary");
        var receiverInitial = ProcessReferenceInterpreter.Create(fixture.Receiver, receiverStart.Receipt);
        var processTarget = new ProcessTokenInteractionTarget(
            receiverInitial.Continuation,
            Assert.Single(receiverInitial.Tokens).Id);
        var signal = await EmitSignalAsync(fixture.Sender, "sender/delivery-boundary", processTarget);
        var local = Copy(
            new(
                InteractionDurabilityDemand.ActivationLocal,
                InteractionVisibilityDemand.ActivationLocal),
            processTarget);
        var transitionTarget = new TransitionInteractionTarget(
            DefinitionReference("transition/signal-delivery-boundary", '8'),
            new("continuation/signal"),
            new(new("entity/order"), new("order/42")));
        var nonProcess = Copy(signal.Context.Delivery, transitionTarget);

        var localFailure = Assert.Throws<InvalidOperationException>(() =>
            DurableTaskSequentialProcessOrchestrator.RequireDurableProcessSignalTarget(local));
        Assert.Contains("activation-local", localFailure.Message, StringComparison.Ordinal);
        var targetFailure = Assert.Throws<InvalidOperationException>(() =>
            DurableTaskSequentialProcessOrchestrator.RequireDurableProcessSignalTarget(nonProcess));
        Assert.Contains(nameof(TransitionInteractionTarget), targetFailure.Message, StringComparison.Ordinal);

        SignalEnvelope Copy(InteractionDeliveryRequirements delivery, InteractionTarget target) => new(
            signal.SchemaVersion,
            new(
                signal.Context.EmissionId,
                signal.Context.Origin,
                signal.Context.CorrelationId,
                signal.Context.CausationId,
                signal.Context.AuthorityScope,
                signal.Context.IdempotencyKey,
                signal.Context.Ordering,
                delivery,
                signal.Context.Provenance),
            signal.Contract,
            signal.Payload,
            target);
    }

    [Fact]
    public async Task Request_WaitsForExactReplyAndPreservesTheCanonicalObligation()
    {
        var (plan, replyContract) = CompileRequestPlan(
            "process/durable-task-sequential-request");
        var start = Start(plan, "review/42");
        DurableTaskSequentialProcessResult? observed = null;

        var actual = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            () =>
            {
                var requested = Assert.IsType<RequestEnvelope>(Assert.Single(observed!.Emissions));
                var token = Assert.Single(observed.State.Tokens);
                var reply = new ReplyEnvelope(
                    InteractionEnvelope.CurrentSchemaVersion,
                    IncomingContext(
                        plan,
                        observed.State.Continuation,
                        token.Id,
                        "emission/reply",
                        requested.Context.EmissionId),
                    replyContract,
                    requested.Context.EmissionId,
                    new RequestResultOutcome(new("accepted"), StringValue("accepted")));
                return Task.FromResult(new ProcessActivationInput(
                    new(observed.State.Continuation, token.Id),
                    reply));
            },
            (delay, cancellationToken) => Task.CompletedTask,
            () => StartedAtUtc.AddMinutes(1),
            result => observed = result);

        Assert.Equal(ProcessActivationDisposition.Completed, actual.Disposition);
        Assert.Equal(2, actual.State.CompletedActivationCount);
        Assert.Empty(actual.State.OutstandingRequests);
        Assert.Equal(StringValue("accepted"), actual.State.Terminal.Detail?.Value);
        var request = Assert.IsType<RequestEnvelope>(Assert.Single(actual.Emissions));
        Assert.Equal(request.Context.EmissionId, Assert.Single(observed!.Evidence[0].Trace
            .Where(static item => item.Kind == ProcessTraceEventKind.InteractionEmitted)).Emission);
        Assert.Contains(actual.InputAdmissions, static receipt =>
            receipt.Disposition == ProcessInputAdmissionDisposition.Consumed);
    }

    [Fact]
    public async Task ForkJoin_BoundRequestsAreInFlightTogetherAndCanonicalSelectionRemainsAuthoritative()
    {
        var fixture = CompileForkRequestPlan();
        var start = Start(fixture.Plan, "fork-input", "instance/fork-join");
        ConcurrentDictionary<EmissionId, TaskCompletionSource<DurableTaskDurableOperationAttemptResult>> pending = [];

        var execution = RunBoundRequests(
            fixture.Plan,
            start,
            fixture.Binding,
            invocation =>
            {
                var completion = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Assert.True(pending.TryAdd(invocation.Request.Context.EmissionId, completion));
                return completion.Task;
            });

        for (var attempt = 0; attempt < 100 && pending.Count != 2; attempt++)
        {
            await Task.Delay(10);
        }
        Assert.Equal(2, pending.Count);
        Assert.False(execution.IsCompleted);

        foreach (var completion in pending.OrderByDescending(static pair => pair.Key.Value, StringComparer.Ordinal))
        {
            completion.Value.SetResult(new(
                new DurableOperationOutcomeObservation(
                    new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                deadlineElapsed: false));
        }

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(2, result.DurableOperations.Length);
        Assert.All(result.DurableOperations, static operation =>
            Assert.Equal(DurableOperationStatus.Dispositioned, operation.State.Status));
        var fork = Assert.Single(result.State.Forks);
        Assert.True(fork.Resolved);
        Assert.True(fork.SelectedBranches.SequenceEqual([
            new ExecutionNodeId("branch/a"),
            new ExecutionNodeId("branch/b")
        ]));
        Assert.Contains(
            result.Evidence.SelectMany(static item => item.Trace),
            static trace => trace.Kind == ProcessTraceEventKind.ForkCreated);
        Assert.Contains(
            result.Evidence.SelectMany(static item => item.Trace),
            static trace => trace.Kind == ProcessTraceEventKind.JoinResolved);
    }

    [Fact]
    public void CompiledPlan_DefinitionLinkRetainsCompleteChildEvidence()
    {
        var fixture = CompileChildParentPlan();

        var validation = ProcessDefinitionLink.TryCreateProcess(
            fixture.Parent.Document,
            fixture.Parent.ValidationContext,
            out var validatedLink);

        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        Assert.Equal(Assert.IsType<ProcessDefinitionLink>(validatedLink), fixture.Parent.DefinitionLink);
        Assert.True(fixture.Parent.DefinitionLink.HasCompleteProcessDependencyEvidence);
        Assert.Equal(
            fixture.Child.DefinitionReference,
            Assert.Single(fixture.Parent.DefinitionLink.ProcessDependencies));
    }

    [Fact]
    public async Task ChildRequest_UsesChildExecutorAndAdmitsOnlyExactTerminalLineage()
    {
        var fixture = CompileChildParentPlan();
        var start = Start(fixture.Parent, "child-input", "instance/child-parent");
        ProcessChildRequestTarget? scheduledTarget = null;

        var result = await RunChildRequest(
            fixture.Parent,
            start,
            fixture.Binding,
            invocation =>
            {
                var request = invocation.Request;
                var target = Assert.IsType<ProcessChildRequestTarget>(request.ChildTarget);
                scheduledTarget = target;
                var outcome = new RequestResultOutcome(
                    ChildOutcomeMapping.Completed,
                    StringValue("child-completed"));
                var origin = new ProcessInteractionOrigin(
                    target.Definition,
                    new("return"),
                    target.Continuation,
                    new("activation/child-terminal"),
                    new("token/child-terminal"),
                    outcome: new("return"));
                return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                    new DurableOperationOutcomeObservation(outcome, replyOrigin: origin),
                    deadlineElapsed: false));
            });

        var child = Assert.Single(result.State.Children);
        Assert.Equal(fixture.Child.DefinitionReference, scheduledTarget!.Definition);
        Assert.Equal(child.Continuation, scheduledTarget.Continuation);
        Assert.Equal(ProcessChildCancellationPolicy.Propagate, child.Cancellation);
        Assert.Equal(ProcessChildDisposition.Completed, child.Disposition);
        Assert.Equal(ChildOutcomeMapping.Completed, child.TerminalOutcome);
        Assert.Equal(StringValue("child-completed"), child.Result);
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        var ready = Assert.Single(result.DurableOperations);
        Assert.Equal(DurableTaskDurableOperationDisposition.ReplyReady, ready.Disposition);
        var fenced = DurableTaskSequentialProcessInterpreter.FenceAbandonedChildResult(ready);
        Assert.Equal(DurableTaskDurableOperationDisposition.SupersededByAttemptRestart, fenced.Disposition);
        Assert.Same(ready.State, fenced.State);
        Assert.Null(fenced.Input);
    }

    [Fact]
    public async Task ForkJoin_PropagatesExactCancellationAndWaitsForTheCancelledChildToClose()
    {
        var fixture = CompileForkChildPlan(ProcessChildCancellationPolicy.Propagate);
        var start = Start(fixture.Parent, "child-input", "instance/fork-child-propagate");
        ConcurrentDictionary<EmissionId, PendingChild> pending = [];
        var dispatched = new TaskCompletionSource<ProcessChildCancellationIntent>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Parent,
            start,
            new DurableRequestBindingCatalog([fixture.Binding]),
            UnexpectedOperation,
            UnexpectedDurableOperation,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                var completion = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Assert.True(pending.TryAdd(
                    invocation.Request.Context.EmissionId,
                    new(target, completion)));
                return completion.Task;
            },
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1),
            dispatchChildCancellation: intent =>
            {
                dispatched.SetResult(intent);
                return Task.CompletedTask;
            });

        await WaitUntilAsync(() => pending.Count == 2);
        var winner = pending.OrderBy(static pair => pair.Key.Value, StringComparer.Ordinal).First();
        var loser = pending.Single(pair => pair.Key != winner.Key);
        winner.Value.Completion.SetResult(CompletedChild(winner.Key, winner.Value.Target));

        var intent = await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(execution.IsCompleted);
        Assert.Equal(fixture.Parent.DefinitionReference, intent.ParentDefinition);
        Assert.Equal(start.Receipt.Request.InitialContinuation, intent.ParentContinuation);
        Assert.Equal(loser.Key, intent.RequestEmission);
        Assert.Equal(fixture.Child.DefinitionReference, intent.ChildDefinition);
        Assert.Equal(loser.Value.Target.Continuation, intent.ChildContinuation);

        loser.Value.Completion.SetResult(CancelledChild(loser.Key, loser.Value.Target));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(ProcessChildDisposition.Completed, result.State.Children.Single(
            child => child.RequestEmission == winner.Key).Disposition);
        Assert.Equal(ProcessChildDisposition.CancellationRequested, result.State.Children.Single(
            child => child.RequestEmission == loser.Key).Disposition);
        var losingOperation = result.DurableOperations.Single(operation => operation.State.OperationId == loser.Key);
        Assert.Equal(DurableTaskDurableOperationDisposition.ResultDispositioned, losingOperation.Disposition);
        Assert.Equal(DurableOperationResultArrival.Late, losingOperation.State.Admission?.Arrival);
        Assert.Equal(DurableOperationAdmissionDisposition.Observed, losingOperation.State.Admission?.Disposition);
    }

    [Fact]
    public async Task ForkJoin_DetachesTheLosingChildWithoutDispatchingCancellationOrAwaitingIt()
    {
        var fixture = CompileForkChildPlan(ProcessChildCancellationPolicy.Detach);
        var start = Start(fixture.Parent, "child-input", "instance/fork-child-detach");
        ConcurrentDictionary<EmissionId, PendingChild> pending = [];
        var cancellationDispatches = 0;

        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            fixture.Parent,
            start,
            new DurableRequestBindingCatalog([fixture.Binding]),
            UnexpectedOperation,
            UnexpectedDurableOperation,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                var completion = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Assert.True(pending.TryAdd(
                    invocation.Request.Context.EmissionId,
                    new(target, completion)));
                return completion.Task;
            },
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1),
            dispatchChildCancellation: intent =>
            {
                Interlocked.Increment(ref cancellationDispatches);
                return Task.CompletedTask;
            });

        await WaitUntilAsync(() => pending.Count == 2);
        var winner = pending.OrderBy(static pair => pair.Key.Value, StringComparer.Ordinal).First();
        var loser = pending.Single(pair => pair.Key != winner.Key);
        winner.Value.Completion.SetResult(CompletedChild(winner.Key, winner.Value.Target));

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(0, cancellationDispatches);
        Assert.Equal(ProcessChildDisposition.Detached, result.State.Children.Single(
            child => child.RequestEmission == loser.Key).Disposition);
        Assert.DoesNotContain(result.DurableOperations, operation => operation.State.OperationId == loser.Key);

        loser.Value.Completion.SetResult(CancelledChild(loser.Key, loser.Value.Target));
    }

    [Fact]
    public async Task ChildOrchestration_AppliesTheExactParentCancellationAtItsNextSafePoint()
    {
        var (child, _) = CompileRequestPlan("process/durable-task-child-cancellation-receiver");
        var start = Start(child, "waiting", "instance/child-cancellation-receiver");
        var intent = new ProcessChildCancellationIntent(
            "intent/parent-cancel",
            DefinitionReference("process/parent", '4'),
            new(new("instance/parent"), new("attempt/parent")),
            new("token/owner"),
            new("token/child"),
            new("child"),
            "child/registration",
            new("emission/child-request"),
            child.DefinitionReference,
            start.Receipt.Request.InitialContinuation,
            ProcessChildPurpose.Work);
        var neverInteracts = new TaskCompletionSource<ProcessActivationInput>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        List<ExecutionStatus> statuses = [];

        var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
            child,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            () => neverInteracts.Task,
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1),
            result => statuses.Add(DurableTaskProcessStatus.Project(result)),
            waitForChildCancellation: () => Task.FromResult(intent));

        Assert.Equal(ProcessActivationDisposition.Cancelled, result.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, result.State.Terminal.Kind);
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
        var receipt = Assert.Single(result.Control.Receipts);
        Assert.Equal(intent.IntentId, receipt.Command.Context.CommandId.Value);
        Assert.NotEmpty(statuses);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, statuses[^1].TerminalOutcome.Kind);
        Assert.Contains(
            result.Evidence.SelectMany(static item => item.Trace),
            static trace => trace.Kind == ProcessTraceEventKind.CancellationApplied);
        var converter = DurableTaskProcessDataConverter.Create();
        var restored = Assert.IsType<ProcessChildCancellationIntent>(converter.Deserialize(
            converter.Serialize(intent),
            typeof(ProcessChildCancellationIntent)));
        Assert.Equal(Serialize(intent), Serialize(restored));
    }

    [Fact]
    public async Task ForEachPartition_EnforcesParallelismAndActivationStartBoundsBeforeSchedulingChildren()
    {
        var fixture = CompilePartitionParentPlan();
        var start = Start(
            fixture.Parent,
            CollectionValue("partition/c", "partition/a", "partition/b"),
            "instance/partition-parent");
        ConcurrentDictionary<EmissionId, TaskCompletionSource<DurableTaskDurableOperationAttemptResult>> pending = [];
        ConcurrentDictionary<EmissionId, ProcessChildRequestTarget> scheduled = [];

        var execution = RunChildRequest(
            fixture.Parent,
            start,
            fixture.Binding,
            invocation =>
            {
                var target = Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget);
                Assert.True(scheduled.TryAdd(invocation.Request.Context.EmissionId, target));
                var completion = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Assert.True(pending.TryAdd(invocation.Request.Context.EmissionId, completion));
                return completion.Task;
            });

        for (var attempt = 0; attempt < 100 && pending.Count != 2; attempt++)
        {
            await Task.Yield();
        }
        Assert.Equal(2, pending.Count);
        Assert.Equal(2, scheduled.Count);

        var firstTarget = scheduled.Single(static pair => pair.Value.ProgressIdentity == "partition/a");
        var first = new KeyValuePair<EmissionId, TaskCompletionSource<DurableTaskDurableOperationAttemptResult>>(
            firstTarget.Key,
            pending[firstTarget.Key]);
        first.Value.SetResult(CompletedChild(first.Key, firstTarget.Value));

        for (var attempt = 0; attempt < 100 && pending.Count != 3 && !execution.IsCompleted; attempt++)
        {
            await Task.Delay(10);
        }
        if (execution.IsCompleted)
        {
            _ = await execution;
        }
        Assert.Equal(3, pending.Count);
        Assert.Equal(3, scheduled.Count);

        foreach (var candidate in pending.Where(candidate => !ReferenceEquals(candidate.Value, first.Value)))
        {
            candidate.Value.SetResult(CompletedChild(candidate.Key, scheduled[candidate.Key]));
        }

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(3, result.DurableOperations.Length);
        Assert.All(result.State.Children, static child =>
            Assert.Equal(ProcessChildDisposition.Completed, child.Disposition));
        Assert.Equal(
            ["partition/a", "partition/b", "partition/c"],
            result.State.Children.Select(static child => child.ProgressIdentity).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ForEachPartition_RejectsAnOverBoundWorkSetBeforeAnySubOrchestrationIsScheduled()
    {
        var fixture = CompilePartitionParentPlan();
        var start = Start(
            fixture.Parent,
            CollectionValue("partition/a", "partition/b", "partition/c", "partition/d"),
            "instance/partition-over-bound");
        var scheduled = 0;

        var result = await RunChildRequest(
            fixture.Parent,
            start,
            fixture.Binding,
            invocation =>
            {
                scheduled++;
                return Task.FromResult(CompletedChild(
                    invocation.Request.Context.EmissionId,
                    Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget)));
            });

        Assert.Equal(0, scheduled);
        Assert.Equal(ProcessActivationDisposition.Failed, result.Disposition);
        Assert.Contains(
            result.Diagnostics,
            static diagnostic => diagnostic.Code == ProcessExecutionDiagnosticCodes.ContinuationInvalid
                                 && diagnostic.Message.Contains("explicit maximum of 3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RepeatAcrossActivation_ContinuesAsNewWithExactBoundedCanonicalState()
    {
        var plan = CompileRecurrencePlan();
        var current = Start(plan, "input", "instance/recurrence");
        List<DurableTaskSequentialProcessStart> rollovers = [];
        List<ExecutionStatus> rolloverStatuses = [];
        DurableTaskSequentialProcessResult result;

        do
        {
            DurableTaskSequentialProcessStart? next = null;
            result = await DurableTaskSequentialProcessInterpreter.RunAsync(
                plan,
                current,
                EmptyDurableRequestBindingResolver.Instance,
                UnexpectedOperation,
                UnexpectedDurableOperation,
                UnexpectedChildProcess,
                UnexpectedReconciliation,
                UnexpectedInteraction,
                (delay, cancellationToken) => Task.CompletedTask,
                () => StartedAtUtc.AddMinutes(rollovers.Count + 1),
                continueAsNew: resumed =>
                {
                    next = resumed;
                    return Task.CompletedTask;
                });
            if (next is null)
            {
                break;
            }
            rolloverStatuses.Add(DurableTaskProcessStatus.Project(result));
            rollovers.Add(next);
            current = next;
        }
        while (true);

        Assert.Equal(2, rollovers.Count);
        Assert.Equal(2, rolloverStatuses.Count);
        Assert.All(rolloverStatuses, status =>
        {
            Assert.Equal(current.Receipt.Request.InitialContinuation.ProcessInstanceId, status.ProcessInstanceId);
            Assert.Equal(ProcessControlMode.Running, status.ControlMode);
            Assert.Equal(ExecutionTerminalOutcomeKind.None, status.TerminalOutcome.Kind);
        });
        Assert.All(rollovers, static rollover => Assert.NotNull(rollover.Resume));
        Assert.Equal(
            [1, 2],
            rollovers.Select(static rollover => rollover.Resume!.Result.Traces.Length));
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(StringValue("exhausted"), result.State.Terminal.Detail?.Value);
        Assert.Equal(3, result.State.CompletedActivationCount);
        var recurrence = Assert.Single(result.State.Recurrences);
        Assert.False(recurrence.Active);
        Assert.Equal(2, recurrence.RepeatCount);
        Assert.Equal(3, result.Traces.Length);
        Assert.Equal(
            result.Evidence.Select(static evidence => evidence.Activation),
            result.Traces.Select(static trace => trace.Activation));
        var legacyResult = new DurableTaskSequentialProcessResult(
            result.Disposition,
            result.State,
            result.Control,
            result.LatestControlDecision,
            result.Emissions,
            result.InputAdmissions,
            result.Diagnostics,
            result.Evidence,
            result.DurableOperations);
        Assert.Empty(legacyResult.Traces);
        var reordered = Assert.Throws<ArgumentException>(() => new DurableTaskSequentialProcessResult(
            result.Disposition,
            result.State,
            result.Control,
            result.LatestControlDecision,
            result.Emissions,
            result.InputAdmissions,
            result.Diagnostics,
            result.Evidence,
            result.DurableOperations,
            result.Traces.Reverse().ToImmutableArray()));
        Assert.Contains("ordered canonical activation evidence", reordered.Message, StringComparison.Ordinal);

        var converter = DurableTaskProcessDataConverter.Create();
        var restored = Assert.IsType<DurableTaskSequentialProcessStart>(converter.Deserialize(
            converter.Serialize(rollovers[1]),
            typeof(DurableTaskSequentialProcessStart)));
        Assert.Equal(Serialize(rollovers[1]), Serialize(restored));
    }

    [Fact]
    public async Task StatefulRepeatAcrossActivation_CarriesOnlyCanonicalStateAcrossContinueAsNew()
    {
        var plan = CompileStatefulRecurrencePlan();
        var current = Start(plan, "ignored", "instance/stateful-recurrence");
        List<DurableTaskSequentialProcessStart> rollovers = [];
        DurableTaskSequentialProcessResult result;

        do
        {
            DurableTaskSequentialProcessStart? next = null;
            result = await DurableTaskSequentialProcessInterpreter.RunAsync(
                plan,
                current,
                EmptyDurableRequestBindingResolver.Instance,
                UnexpectedOperation,
                UnexpectedDurableOperation,
                UnexpectedChildProcess,
                UnexpectedReconciliation,
                UnexpectedInteraction,
                (delay, cancellationToken) => Task.CompletedTask,
                () => StartedAtUtc.AddMinutes(rollovers.Count + 1),
                continueAsNew: resumed =>
                {
                    next = resumed;
                    return Task.CompletedTask;
                });
            if (next is null)
                break;
            rollovers.Add(next);
            current = next;
        }
        while (true);

        Assert.Equal(3, rollovers.Count);
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(StringValue("state/2"), result.State.Terminal.Detail?.Value);
        var recurrence = Assert.Single(result.State.Recurrences);
        Assert.False(recurrence.Active);
        Assert.Equal(StringValue("state/2"), recurrence.CurrentState);
        var recurrenceNode = Assert.IsType<RepeatAcrossActivationProcessNode>(plan.GetNode(new("repeat")));
        Assert.All(rollovers, rollover =>
        {
            var validation = ProcessContinuationValidator.Validate(plan, rollover.Resume!.Result.State);
            Assert.True(validation.IsValid, Format(validation.Diagnostics));
        });
        Assert.All(rollovers.Where(static rollover => rollover.Resume!.Result.State.Recurrences.Any()), rollover =>
        {
            var state = rollover.Resume!.Result.State;
            if (state.Waits.Any(static wait =>
                    wait is { Active: true, Kind: ProcessWaitKind.RepeatAcrossActivation }))
            {
                Assert.DoesNotContain(
                    Assert.Single(state.Tokens).Bindings,
                    binding => binding.Binding == recurrenceNode.StateOutput!.Binding);
            }
        });
    }

    [Fact]
    public async Task DurableRequest_AutomaticallyDispatchesAndAdmitsTheExactCanonicalReply()
    {
        var (plan, replyContract) = CompileRequestPlan("process/durable-task-durable-request");
        var binding = Binding(plan, replyContract);
        var start = Start(plan, "review/42");
        List<DurableOperationInvocation> invocations = [];

        var actual = await RunDurableRequest(
            plan,
            start,
            binding,
            invocation =>
            {
                invocations.Add(invocation);
                return new(
                    new DurableOperationOutcomeObservation(
                        new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                    deadlineElapsed: false);
            });

        Assert.Equal(ProcessActivationDisposition.Completed, actual.Disposition);
        Assert.Equal(StringValue("accepted"), actual.State.Terminal.Detail?.Value);
        var operation = Assert.Single(actual.DurableOperations).State;
        Assert.Equal(DurableOperationStatus.Dispositioned, operation.Status);
        Assert.Equal(Assert.Single(actual.Emissions).Context.EmissionId, operation.OperationId);
        Assert.Equal(DurableOperationIdentities.Attempt(operation.OperationId, 1), Assert.Single(invocations).AttemptId);
        Assert.Equal(
            DurableOperationIdentities.Reply(operation.OperationId),
            Assert.Single(actual.InputAdmissions).Emission);
        var converter = DurableTaskProcessDataConverter.Create();
        var restoredInvocation = Assert.IsType<DurableOperationInvocation>(converter.Deserialize(
            converter.Serialize(Assert.Single(invocations)),
            typeof(DurableOperationInvocation)));
        Assert.Equal(Serialize(Assert.Single(invocations)), Serialize(restoredInvocation));

        var replayInvocations = new List<DurableOperationInvocation>();
        var replay = await RunDurableRequest(
            plan,
            start,
            binding,
            invocation =>
            {
                replayInvocations.Add(invocation);
                return new(
                    new DurableOperationOutcomeObservation(
                        new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                    deadlineElapsed: false);
            });
        Assert.Equal(Serialize(actual), Serialize(replay));
        Assert.Equal(Serialize(Assert.Single(invocations)), Serialize(Assert.Single(replayInvocations)));
    }

    [Fact]
    public async Task DurableRequest_UsesCanonicalBoundedRetryAndStableLogicalIdentity()
    {
        var (plan, replyContract) = CompileRequestPlan("process/durable-task-durable-retry");
        var binding = Binding(plan, replyContract, maxAttempts: 2);
        var start = Start(plan, "review/retry");
        List<DurableOperationInvocation> invocations = [];

        var actual = await RunDurableRequest(
            plan,
            start,
            binding,
            invocation =>
            {
                invocations.Add(invocation);
                return invocation.AttemptOrdinal == 1
                    ? new(
                        new DurableOperationFailureObservation(new(
                            DurableOperationFailurePhase.PreCall,
                            DurableOperationEffectEvidence.NotExecuted,
                            DurableOperationFailureDisposition.Retryable,
                            "tests.retry")),
                        deadlineElapsed: false)
                    : new(
                        new DurableOperationOutcomeObservation(
                            new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                        deadlineElapsed: false);
            });

        var operation = Assert.Single(actual.DurableOperations).State;
        Assert.Equal(DurableOperationStatus.Dispositioned, operation.Status);
        Assert.Equal(2, invocations.Count);
        Assert.All(invocations, invocation => Assert.Equal(operation.OperationId, invocation.Request.Context.EmissionId));
        Assert.All(invocations, invocation => Assert.Equal(operation.DeduplicationKey, invocation.DeduplicationKey));
        Assert.Equal(DurableOperationIdentities.Attempt(operation.OperationId, 1), invocations[0].AttemptId);
        Assert.Equal(DurableOperationIdentities.Attempt(operation.OperationId, 2), invocations[1].AttemptId);
    }

    [Fact]
    public async Task DurableRequest_ReconcilesAmbiguousDispatchBeforeAdmittingReply()
    {
        var (plan, replyContract) = CompileRequestPlan("process/durable-task-durable-reconcile");
        var binding = Binding(plan, replyContract);
        var start = Start(plan, "review/reconcile");
        DurableOperationState? reconciledState = null;

        var actual = await RunDurableRequest(
            plan,
            start,
            binding,
            invocation => new(
                new DurableOperationFailureObservation(new(
                    DurableOperationFailurePhase.InCall,
                    DurableOperationEffectEvidence.Ambiguous,
                    DurableOperationFailureDisposition.Retryable,
                    "tests.ambiguous")),
                deadlineElapsed: false),
            operation =>
            {
                reconciledState = operation;
                return new(
                    new DurableOperationReconciledOutcome(
                        new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                    deadlineElapsed: false);
            });

        var final = Assert.Single(actual.DurableOperations).State;
        Assert.Equal(DurableOperationStatus.ReconciliationRequired, reconciledState!.Status);
        Assert.Equal(DurableOperationStatus.Dispositioned, final.Status);
        Assert.Single(final.Reconciliations);
        Assert.Equal(
            DurableOperationRecoveryRequirement.Reconcile,
            final.Acknowledgement!.RecoveryIdentity!.Requirement);
    }

    [Fact]
    public async Task DurableRequest_UnresolvedReconciliationFailsClosedWithExactEscalationIntent()
    {
        var (plan, replyContract) = CompileRequestPlan("process/durable-task-durable-escalation");
        var binding = Binding(plan, replyContract);
        var start = Start(plan, "review/escalate");

        var actual = await RunDurableRequest(
            plan,
            start,
            binding,
            invocation => new(
                new DurableOperationFailureObservation(new(
                    DurableOperationFailurePhase.InCall,
                    DurableOperationEffectEvidence.Ambiguous,
                    DurableOperationFailureDisposition.Retryable,
                    "tests.ambiguous")),
                deadlineElapsed: false),
            operation => new(new DurableOperationUnresolved(), deadlineElapsed: false));

        Assert.Equal(ProcessActivationDisposition.DurableCut, actual.Disposition);
        var operationResult = Assert.Single(actual.DurableOperations);
        var operation = operationResult.State;
        Assert.Equal(DurableTaskDurableOperationDisposition.RecoveryRequired, operationResult.Disposition);
        Assert.Equal(DurableOperationStatus.EscalationRequired, operation.Status);
        var intent = Assert.IsType<DurableOperationRecoveryIntent>(
            DurableOperationReferenceExecutor.GetRecoveryIntent(operation));
        Assert.Equal(binding.EscalationTarget, intent.Target);
        Assert.Equal(operation.OperationId, intent.Identity.OperationId);
    }

    [Fact]
    public async Task DurableRequest_RejectsAtLeastOnceActivityDispatchWithoutTargetIdempotencyEvidence()
    {
        var (plan, replyContract) = CompileRequestPlan("process/durable-task-durable-no-idempotency");
        var binding = Binding(
            plan,
            replyContract,
            idempotencyEvidence: DurableOperationIdempotencyEvidence.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => RunDurableRequest(
            plan,
            Start(plan, "review/unsafe"),
            binding,
            invocation => throw new InvalidOperationException("Dispatch must not run.")));

        Assert.Contains("at-least-once", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableRequest_DeadlineFailsClosedWithoutFabricatingTypedTimeoutEvidence()
    {
        var fixture = DurableOperationTestFixture.Create(timeoutAfter: TimeSpan.FromMinutes(1));
        var now = DurableOperationTestFixture.CreatedAtUtc;
        var neverCompletes = new TaskCompletionSource<DurableTaskDurableOperationAttemptResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var result = await DurableTaskDurableOperationInterpreter.RunAsync(
            fixture.Catalog,
            fixture.Request(),
            fixture.Binding,
            invocation => neverCompletes.Task,
            UnexpectedReconciliation,
            (delay, cancellationToken) =>
            {
                now = now.Add(delay);
                return Task.CompletedTask;
            },
            () => now);

        Assert.Equal(DurableTaskDurableOperationDisposition.DeadlineElapsed, result.Disposition);
        Assert.Null(result.State.Acknowledgement);
        Assert.Equal(DurableOperationStatus.Dispatched, result.State.Status);
        Assert.Equal(fixture.Binding.TimeoutAfter, now - result.State.CreatedAtUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task DurableRequest_CrashCutsReplayOneLogicalTargetEffect(int crashCutValue)
    {
        var crashCut = (DurableTaskDurableOperationCut)crashCutValue;
        var (plan, replyContract) = CompileRequestPlan($"process/durable-task-cut-{crashCut}");
        var binding = Binding(plan, replyContract);
        var start = Start(plan, "review/crash");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var first = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation(initial, ProcessActivationCause.Start, start),
            RejectingHost.Instance);
        var request = Assert.IsType<RequestEnvelope>(Assert.Single(first.Emissions));
        Dictionary<OperationAttemptId, DurableTaskDurableOperationAttemptResult> activityHistory = [];
        var targetEffects = 0;
        var crashed = false;

        Task<DurableTaskDurableOperationAttemptResult> Execute(DurableOperationInvocation invocation)
        {
            if (!activityHistory.TryGetValue(invocation.AttemptId, out var result))
            {
                targetEffects++;
                result = new(
                    new DurableOperationOutcomeObservation(
                        new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                    deadlineElapsed: false);
                activityHistory.Add(invocation.AttemptId, result);
            }
            return Task.FromResult(result);
        }

        async Task RunOnce()
        {
            _ = await DurableTaskDurableOperationInterpreter.RunAsync(
                plan.ValidationContext.InteractionContracts!,
                request,
                binding,
                Execute,
                UnexpectedReconciliation,
                (delay, cancellationToken) => Task.CompletedTask,
                () => StartedAtUtc,
                (cut, operation) =>
                {
                    if (!crashed && cut == crashCut)
                    {
                        crashed = true;
                        throw new SimulatedCrashException();
                    }
                    return Task.CompletedTask;
                });
        }

        await Assert.ThrowsAsync<SimulatedCrashException>(RunOnce);
        await RunOnce();

        Assert.Equal(1, targetEffects);
        Assert.Single(activityHistory);
    }

    [Fact]
    public void ExecutableQualification_FailsClosedWhenAnExternalRequestBindingIsMissing()
    {
        var (plan, _) = CompileRequestPlan("process/durable-task-external-request-admission");

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog([Physical(plan)]));

        Assert.Contains(
            DurableTaskProcessPlanAdmissionDiagnosticCodes.ExternalRequestBindingMissing,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("node 'request'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableQualification_FailsClosedWhenExternalAdapterCapabilityIsMissing()
    {
        var (plan, reply) = CompileRequestPlan("process/durable-task-external-capability-missing");
        var binding = Binding(plan, reply);

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog(
                [Physical(plan)],
                [binding]));

        Assert.Contains(
            DurableTaskProcessPlanAdmissionDiagnosticCodes.ExternalRequestCapabilityMissing,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(binding.Request.Definition.Fingerprint.Value, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableQualification_AdmitsAnExactExternalAdapterCapability()
    {
        var (plan, reply) = CompileRequestPlan("process/durable-task-external-capability-exact");
        var binding = Binding(plan, reply);
        var adapters = new DurableOperationAdapterCatalog([
            new CountingDurableOperationAdapter(binding.Request)
        ]);

        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(plan)],
            [binding],
            operationAdapterCapabilities: adapters);

        Assert.Equal(1, catalog.Count);
    }

    [Fact]
    public void ExecutableQualification_ReportsStructuredExternalAdapterCapabilityMismatch()
    {
        var (plan, reply) = CompileRequestPlan("process/durable-task-external-capability-invalid");
        var binding = Binding(plan, reply);
        var adapters = new DurableOperationAdapterCatalog([
            new CountingDurableOperationAdapter(
                binding.Request,
                idempotencyEvidence: DurableOperationIdempotencyEvidence.NaturallyIdempotent,
                reconciliation: DurableOperationReconciliationCapability.Unsupported)
        ]);

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog(
                [Physical(plan)],
                [binding],
                operationAdapterCapabilities: adapters));

        Assert.Contains(
            DurableTaskProcessPlanAdmissionDiagnosticCodes.ExternalRequestCapabilityInvalid,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            DurableOperationDiagnosticCodes.AdapterIdempotencyInsufficient,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            DurableOperationDiagnosticCodes.AdapterReconciliationUnsupported,
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableQualification_FailsClosedWhenAChildRequestBindingIsMissing()
    {
        var fixture = CompileChildParentPlan();

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog([
                Physical(fixture.Parent),
                Physical(fixture.Child)
            ]));

        Assert.Contains(
            DurableTaskProcessPlanAdmissionDiagnosticCodes.ChildRequestBindingMissing,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            fixture.Parent.DefinitionReference.Fingerprint.Value,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("node 'child'", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            fixture.Binding.Request.Definition.Fingerprint.Value,
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DurableRequestBindingCatalog_RejectsMultipleBindingsForOneExactRequest()
    {
        var binding = CompileChildParentPlan().Binding;

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableRequestBindingCatalog([binding, binding]));

        Assert.Contains("bound more than once", exception.Message, StringComparison.Ordinal);
        Assert.Contains(binding.Request.Definition.Fingerprint.Value, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerRegistration_ComposesOneExactCatalogThroughDependencyInjection()
    {
        var fixture = CompileChildParentPlan();
        var expected = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(fixture.Parent), Physical(fixture.Child)],
            [fixture.Binding]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new WorkerCatalogDependency(expected));
        var projector = new RecordingAuthorityProjector();
        services.AddSingleton<IInteractionAuthorityOperationContextProjector>(projector);
        var factoryInvocations = 0;
        services.AddDurableTaskWorker(worker =>
        {
            worker.AddCohesiveSequentialProcesses(sp =>
            {
                factoryInvocations++;
                return sp.GetRequiredService<WorkerCatalogDependency>().Catalog;
            });
            worker.UseDurableTaskScheduler(
                "Endpoint=http://localhost:8080;TaskHub=default;Authentication=None");
        });

        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IOptions<DurableTaskRegistry>>().Value;
        var orchestratorRegistration = Assert.Single(registry.GetOrchestrators(), static registration =>
            registration.Key == DurableTaskSequentialProcessNames.Orchestration);
        var earlyActivation = Assert.Throws<InvalidOperationException>(() =>
            orchestratorRegistration.Value(provider));

        Assert.Contains("before exact plan catalog admission", earlyActivation.Message, StringComparison.Ordinal);

        var hostedServices = provider.GetServices<IHostedService>().ToArray();
        var admission = Assert.Single(hostedServices, static service =>
            service.GetType().Name == "DurableTaskSequentialProcessPlanCatalogAdmissionHostedService");
        await admission.StartAsync(CancellationToken.None);
        var first = provider.GetRequiredService<DurableTaskSequentialProcessPlanCatalog>();
        var second = provider.GetRequiredService<DurableTaskSequentialProcessPlanCatalog>();

        Assert.Same(expected, first);
        Assert.Same(first, second);
        Assert.Same(projector, provider.GetRequiredService<IInteractionAuthorityOperationContextProjector>());
        Assert.Equal(1, factoryInvocations);
        Assert.IsType<DurableTaskSequentialProcessOrchestrator>(orchestratorRegistration.Value(provider));
    }

    [Fact]
    public async Task WorkerRegistration_PropagatesCatalogAdmissionFailureBeforeWorkerStart()
    {
        var marker = "exact catalog admission failed";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDurableTaskWorker(worker =>
        {
            worker.AddCohesiveSequentialProcesses(_ => throw new InvalidOperationException(marker));
            worker.UseDurableTaskScheduler(
                "Endpoint=http://localhost:8080;TaskHub=default;Authentication=None");
        });

        await using var provider = services.BuildServiceProvider();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            provider.GetServices<IHostedService>().ToArray());

        Assert.Equal(marker, exception.Message);
    }

    [Fact]
    public void DurableRequestBindingCatalog_RejectsConflictingFingerprintsForOneRequestRevision()
    {
        var binding = CompileChildParentPlan().Binding;
        var request = binding.Request.Definition;
        var changedRequest = new RequestContractReference(new(
            request.DefinitionId,
            request.RevisionId,
            new(
                ExecutionDefinitionFingerprinter.Algorithm,
                ExecutionDefinitionFingerprinter.Canonicalization,
                new string('9', 64))));
        var changedBinding = BindingWithRequest(binding, changedRequest);

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableRequestBindingCatalog([binding, changedBinding]));

        Assert.Contains("conflicting fingerprints", exception.Message, StringComparison.Ordinal);
        Assert.Contains(request.Fingerprint.Value, exception.Message, StringComparison.Ordinal);
        Assert.Contains(changedRequest.Definition.Fingerprint.Value, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableQualification_RequiresTheExactChildRequestFingerprint()
    {
        var fixture = CompileChildParentPlan();
        var request = fixture.Binding.Request.Definition;
        var changedRequest = new RequestContractReference(new(
            request.DefinitionId,
            request.RevisionId,
            new(
                ExecutionDefinitionFingerprinter.Algorithm,
                ExecutionDefinitionFingerprinter.Canonicalization,
                new string('9', 64))));
        var changedBinding = BindingWithRequest(fixture.Binding, changedRequest);

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog(
                [Physical(fixture.Parent), Physical(fixture.Child)],
                [changedBinding]));

        Assert.Contains(
            DurableTaskProcessPlanAdmissionDiagnosticCodes.ChildRequestBindingMissing,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(request.Fingerprint.Value, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableQualification_RejectsAnIncompatibleChildReplyFingerprint()
    {
        var fixture = CompileChildParentPlan();
        var changedReplies = fixture.Binding.Replies.ToBuilder();
        var original = changedReplies[0];
        var reply = original.Reply.Definition;
        changedReplies[0] = new(
            original.Outcome,
            new(new(
                reply.DefinitionId,
                reply.RevisionId,
                new(
                    ExecutionDefinitionFingerprinter.Algorithm,
                    ExecutionDefinitionFingerprinter.Canonicalization,
                    new string('8', 64)))));
        var changedBinding = new DurableRequestBinding(
            fixture.Binding.Request,
            changedReplies.ToImmutable(),
            fixture.Binding.MaxAttempts,
            fixture.Binding.ClaimLease,
            fixture.Binding.TimeoutAfter,
            fixture.Binding.IdempotencyEvidence,
            fixture.Binding.TerminalFailureOutcome,
            fixture.Binding.ReconciliationTarget,
            fixture.Binding.EscalationTarget);

        var exception = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog(
                [Physical(fixture.Parent), Physical(fixture.Child)],
                [changedBinding]));

        Assert.Contains(
            DurableTaskProcessPlanAdmissionDiagnosticCodes.ChildRequestBindingInvalid,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            DurableOperationDiagnosticCodes.ReplyBindingInvalid,
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("node 'child'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableQualification_AdmitsForkedChildrenWithOneExactSharedBinding()
    {
        var fixture = CompileForkChildPlan(ProcessChildCancellationPolicy.Propagate);

        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(fixture.Parent), Physical(fixture.Child)],
            [fixture.Binding]);

        Assert.Equal(2, catalog.Count);
    }

    [Fact]
    public void ExecutableQualification_AdmitsEmitEventOnlyWithAnExactTargetDeduplicatingPublisher()
    {
        var timerPlan = CompileTimerPlan(
            StartedAtUtc.AddMinutes(1),
            "process/durable-task-catalog-timer");
        var awaitMatchPlan = CompileAwaitMatchTimerPlan(StartedAtUtc.AddMinutes(1));
        var signalPlan = CompileSignalFixture("process/durable-task-catalog-signal").Sender;
        var admitted = new DurableTaskSequentialProcessPlanCatalog([
            Physical(timerPlan),
            Physical(awaitMatchPlan),
            Physical(signalPlan)
        ]);

        Assert.Equal(3, admitted.Count);

        var eventDocument = InteractionDocument(
            "interaction/event/durable-task-catalog-unsupported",
            new DomainEventContractDefinition(new(StringContract, new("catalog-event/v1"))));
        DomainEventContractReference eventContract = new(Reference(eventDocument));
        var emitPlan = Compile(Definition(
            "emit",
            [
                new EmitEventProcessNode(
                    new("emit"),
                    eventContract,
                    Expr.Const("event"),
                    Edge("edge/emit-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]),
            Catalog(eventDocument),
            definitionId: "process/durable-task-catalog-emit-event");

        var realization = DurableTaskProcessRealizationCompiler.CompileExecutable(emitPlan);

        Assert.True(realization.IsSuccessful, Format(realization.Realization.Diagnostics));
        var physical = Assert.IsType<DurableTaskProcessRealizationPlan>(realization.Plan);
        var missing = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog([physical]));
        Assert.Contains("No target-deduplicating domain-event publisher", missing.Message, StringComparison.Ordinal);
        Assert.Contains(eventContract.Definition.Fingerprint.Value, missing.Message, StringComparison.Ordinal);

        var mismatchedPublisher = new CountingDomainEventPublisher(
            new(DefinitionReference("interaction/event/durable-task-catalog-other", 'e')));
        var mismatched = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog(
                [physical],
                domainEventPublisherResolver: new DomainEventPublisherResolver(mismatchedPublisher)));
        Assert.Contains("does not declare target deduplication", mismatched.Message, StringComparison.Ordinal);

        var publisher = new CountingDomainEventPublisher(eventContract);
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [physical],
            domainEventPublisherResolver: new DomainEventPublisherResolver(publisher));

        Assert.Equal(1, catalog.Count);
        Assert.Empty(publisher.Invocations);
    }

    [Fact]
    public async Task EmitEvent_PublishesTheExactCanonicalEnvelopeAndRetainsPortableAcknowledgement()
    {
        var eventDocument = InteractionDocument(
            "interaction/event/durable-task-publication",
            new DomainEventContractDefinition(new(StringContract, new("publication-event/v1"))));
        DomainEventContractReference eventContract = new(Reference(eventDocument));
        var plan = Compile(Definition(
            "emit",
            [
                new EmitEventProcessNode(
                    new("emit"),
                    eventContract,
                    Expr.Const("event"),
                    Edge("edge/emit-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]),
            Catalog(eventDocument),
            definitionId: "process/durable-task-domain-event-publication");
        var start = Start(plan, "publish", "instance/domain-event-publication");
        List<DomainEventPublicationInvocation> invocations = [];

        var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc,
            publishDomainEvent: invocation =>
            {
                invocations.Add(invocation);
                return Task.FromResult(DurableTaskDomainEventPublication.From(
                    invocation,
                    StartedAtUtc.AddSeconds(1),
                    new(StringValue("publisher-receipt/1"))));
            });

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        var canonical = Assert.IsType<DomainEventEnvelope>(Assert.Single(result.Emissions));
        var invocation = Assert.Single(invocations);
        Assert.Same(canonical, invocation.DomainEvent);
        Assert.Equal(eventContract, invocation.DomainEvent.Contract);
        Assert.Equal(DomainEventPublicationDeduplicationKey.From(canonical), invocation.DeduplicationKey);
        var publication = Assert.Single(result.DomainEventPublications);
        Assert.Equal(canonical.Context.EmissionId, publication.EmissionId);
        Assert.Equal(invocation.DeduplicationKey, publication.DeduplicationKey);
        Assert.Equal(
            InteractionEnvelopeJsonSerializer.ComputeContentFingerprint(canonical),
            publication.ContentFingerprint);
        Assert.Equal(StringValue("publisher-receipt/1"), publication.Acknowledgement.Evidence);

        var converter = DurableTaskProcessDataConverter.Create();
        var restored = Assert.IsType<DurableTaskSequentialProcessResult>(converter.Deserialize(
            converter.Serialize(result),
            typeof(DurableTaskSequentialProcessResult)));
        Assert.Equal(Serialize(result), Serialize(restored));
        Assert.Single(restored.DomainEventPublications);
    }

    [Fact]
    public async Task EmitEvent_PublicationEvidenceSurvivesContinueAsNewWithoutRepublishing()
    {
        var eventDocument = InteractionDocument(
            "interaction/event/durable-task-publication-rollover",
            new DomainEventContractDefinition(new(StringContract, new("publication-rollover/v1"))));
        DomainEventContractReference eventContract = new(Reference(eventDocument));
        var plan = Compile(Definition(
            "emit",
            [
                new EmitEventProcessNode(
                    new("emit"),
                    eventContract,
                    Expr.Const("event"),
                    Edge("edge/emit-cut", "cut")),
                new DurableCutProcessNode(new("cut"), Edge("edge/cut-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]),
            Catalog(eventDocument),
            definitionId: "process/durable-task-domain-event-publication-rollover");
        var start = Start(plan, "publish", "instance/domain-event-publication-rollover");
        DurableTaskSequentialProcessStart? continued = null;
        var publications = 0;

        Task<DurableTaskDomainEventPublication> Publish(DomainEventPublicationInvocation invocation)
        {
            publications++;
            return Task.FromResult(DurableTaskDomainEventPublication.From(
                invocation,
                StartedAtUtc.AddSeconds(1),
                new(StringValue("publisher-receipt/rollover"))));
        }

        var beforeRollover = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc,
            continueAsNew: next =>
            {
                continued = next;
                return Task.CompletedTask;
            },
            publishDomainEvent: Publish);

        Assert.Equal(ProcessActivationDisposition.DurableCut, beforeRollover.Disposition);
        Assert.Equal(1, publications);
        Assert.Single(beforeRollover.DomainEventPublications);
        var nextStart = Assert.IsType<DurableTaskSequentialProcessStart>(continued);
        Assert.Equal(Serialize(beforeRollover), Serialize(nextStart.Resume!.Result));

        var completed = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            nextStart,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc.AddSeconds(2),
            publishDomainEvent: Publish);

        Assert.Equal(ProcessActivationDisposition.Completed, completed.Disposition);
        Assert.Equal(1, publications);
        Assert.Single(completed.DomainEventPublications);
        Assert.Equal(
            Serialize(beforeRollover.DomainEventPublications[0]),
            Serialize(completed.DomainEventPublications[0]));
    }

    [Fact]
    public void PlanCatalog_RequiresOneFingerprintForEachDefinitionRevisionAndExactLookup()
    {
        var first = Compile(
            Definition("return", [new ReturnProcessNode(new("return"), Expr.Const("first"))]),
            definitionId: "process/durable-task-catalog-conflict");
        var conflicting = Compile(
            Definition("return", [new ReturnProcessNode(new("return"), Expr.Const("conflicting"))]),
            definitionId: "process/durable-task-catalog-conflict");

        var conflict = Assert.Throws<ArgumentException>(() =>
            new DurableTaskSequentialProcessPlanCatalog([Physical(first), Physical(conflicting)]));
        Assert.Contains("conflicting fingerprints", conflict.Message, StringComparison.Ordinal);

        var catalog = new DurableTaskSequentialProcessPlanCatalog([Physical(first)]);
        var unknownFingerprint = new ExecutionDefinitionReference(
            first.DefinitionReference.DefinitionId,
            first.DefinitionReference.RevisionId,
            new(
                ExecutionDefinitionFingerprinter.Algorithm,
                ExecutionDefinitionFingerprinter.Canonicalization,
                new string('f', 64)));
        Assert.Throws<KeyNotFoundException>(() => catalog.GetExact(unknownFingerprint));
    }

    [Fact]
    public void PlanCatalog_ProjectsExactDefinitionsInStableOrderWithoutReenumeratingInput()
    {
        var first = Physical(Compile(Definition("return", [new ReturnProcessNode(new("return"), Expr.Const("first"))]),
            definitionId: "process/a"));
        var second = Physical(Compile(Definition("return", [new ReturnProcessNode(new("return"), Expr.Const("second"))]),
            definitionId: "process/b"));
        List<DurableTaskProcessRealizationPlan> input = [second, first];
        var catalog = new DurableTaskSequentialProcessPlanCatalog(input);
        input.Clear();
        Assert.Equal(new[] { first.Definition, second.Definition }, catalog.Definitions.ToArray());
        Assert.Equal(catalog.Count, catalog.Definitions.Length);
        Assert.All(catalog.Definitions, definition => Assert.Equal(definition, catalog.GetExact(definition).Definition));
    }

    [Fact]
    public async Task PortableSdkConverter_RoundTripsStartContinuationAndEvidence()
    {
        var plan = Compile(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]));
        var start = Start(plan, "portable");
        var result = await Run(plan, start, UnexpectedOperation);
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var signalTarget = ProcessSignalTargetResult.Resolved(new ProcessTokenInteractionTarget(
            initial.Continuation,
            Assert.Single(initial.Tokens).Id));
        ProcessControlCommand controlCommand = Pause(
            start,
            start.Receipt.CreateInitialState(),
            "control/portable",
            StartedAtUtc);
        var converter = DurableTaskProcessDataConverter.Create();

        var restoredStart = Assert.IsType<DurableTaskSequentialProcessStart>(
            converter.Deserialize(converter.Serialize(start), typeof(DurableTaskSequentialProcessStart)));
        var restoredResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            converter.Deserialize(converter.Serialize(result), typeof(DurableTaskSequentialProcessResult)));
        var restoredSignalTarget = Assert.IsType<ProcessSignalTargetResult>(
            converter.Deserialize(
                converter.Serialize(signalTarget),
                typeof(ProcessSignalTargetResult)));
        var restoredControl = Assert.IsType<PauseProcessCommand>(
            converter.Deserialize(
                converter.Serialize(controlCommand),
                typeof(ProcessControlCommand)));

        Assert.Equal(Serialize(start), Serialize(restoredStart));
        Assert.Equal(Serialize(result), Serialize(restoredResult));
        Assert.Single(restoredResult.Traces);
        Assert.Equal(Serialize(signalTarget), Serialize(restoredSignalTarget));
        Assert.Equal(Serialize(controlCommand), Serialize(restoredControl));
    }

    [Fact]
    public async Task PortableSdkConverter_ValidatesAndRoundTripsExactChildStartEvidence()
    {
        var fixture = CompileChildParentPlan();
        RequestEnvelope? captured = null;
        _ = await RunChildRequest(
            fixture.Parent,
            Start(fixture.Parent, "child-input", "instance/portable-child-parent"),
            fixture.Binding,
            invocation =>
            {
                captured = invocation.Request;
                return Task.FromResult(CompletedChild(
                    invocation.Request.Context.EmissionId,
                    Assert.IsType<ProcessChildRequestTarget>(invocation.Request.ChildTarget)));
            });
        var request = Assert.IsType<RequestEnvelope>(captured);
        var target = Assert.IsType<ProcessChildRequestTarget>(request.ChildTarget);
        var acceptedAtUtc = StartedAtUtc.AddMinutes(2);
        var authorization = new ProcessControlAuthorizationContext(
            "tests.durable-task.child-start",
            request.Context.AuthorityScope,
            "authorization/portable-child");
        var receipt = ProcessChildStartProjection.Create(request, target, authorization, acceptedAtUtc);
        var activation = new ProcessActivationContext(
            request.Context.AuthorityScope,
            request.Context.CorrelationId,
            request.Context.Delivery,
            fixture.Child.Document.Metadata.Provenance,
            request.Context.EmissionId,
            request.Context.Ordering);
        var start = new DurableTaskSequentialProcessStart(
            receipt,
            activation,
            childRequest: request);
        var converter = DurableTaskProcessDataConverter.Create();

        var restored = Assert.IsType<DurableTaskSequentialProcessStart>(converter.Deserialize(
            converter.Serialize(start),
            typeof(DurableTaskSequentialProcessStart)));

        Assert.Equal(Serialize(start), Serialize(restored));
        Assert.Equal(request, restored.ChildRequest);
        var mismatchedStart = Start(fixture.Child, "child-input", "instance/not-the-projected-child");
        Assert.Throws<ArgumentException>(() => new DurableTaskSequentialProcessStart(
            mismatchedStart.Receipt,
            activation,
            childRequest: request));
        var wrongCausation = new ProcessActivationContext(
            activation.AuthorityScope,
            activation.CorrelationId,
            activation.Delivery,
            activation.Provenance,
            new("emission/not-the-parent-request"),
            activation.Ordering);
        Assert.Throws<ArgumentException>(() => new DurableTaskSequentialProcessStart(
            receipt,
            wrongCausation,
            childRequest: request));
    }

    [Fact]
    public void TraceRetention_FailsClosedWithCanonicalProjectionDiagnostics()
    {
        var failure = ExecutionTraceProjectionResult.Failure(
        [
            new(
                ExecutionTraceDiagnosticCodes.DefinitionMismatch,
                DiagnosticSeverity.Error,
                "Process trace evidence and replacement state must name the same exact definition.")
        ]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            DurableTaskSequentialProcessInterpreter.RequireTrace(failure));

        Assert.Contains(ExecutionTraceDiagnosticCodes.DefinitionMismatch, exception.Message, StringComparison.Ordinal);
        Assert.Contains("same exact definition", exception.Message, StringComparison.Ordinal);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_ProvesCanonicalLifecycleControlAndAttemptLineage()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var timerPlan = CompileInputTimerPlan(
            "process/durable-task-scheduler-control",
            ProcessRecoveryPolicy.ContinueAttempt);
        var restartPlan = CompileInputTimerPlan(
            "process/durable-task-scheduler-control-restart",
            ProcessRecoveryPolicy.RestartAttempt);
        var catalog = new DurableTaskSequentialProcessPlanCatalog([
            Physical(timerPlan),
            Physical(restartPlan)
        ]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var worker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var dueAtUtc = DateTimeOffset.UtcNow.AddMinutes(2);

        var controlledStart = Start(
            timerPlan,
            InstantValue(dueAtUtc),
            "instance/scheduler-lifecycle-control");
        var controlledSchedule = await client.ScheduleCohesiveProcessAsync(controlledStart, timeout.Token);
        var running = await WaitForActiveWait(
            client,
            controlledSchedule.InstanceId,
            ProcessWaitKind.Timer,
            timeout.Token);
        var scheduledMetadata = await client.GetInstanceAsync(
            controlledSchedule.InstanceId,
            getInputsAndOutputs: false,
            timeout.Token);
        Assert.NotNull(scheduledMetadata);
        var expectedTags = DurableTaskProcessTags.Create(controlledStart.Receipt);
        Assert.Equal(expectedTags.Count, scheduledMetadata.Tags.Count);
        Assert.All(expectedTags, expected =>
            Assert.Equal(expected.Value, scheduledMetadata.Tags[expected.Key]));
        var executionRepository = new DurableTaskProcessExecutionRepository(client);
        var observed = await executionRepository.GetAsync(
            OperationContext.Create(cancellationToken: timeout.Token),
            controlledStart.Receipt.Request.Context.Authorization.AuthorityScope,
            controlledStart.Receipt.Request.InitialContinuation.ProcessInstanceId);
        Assert.NotNull(observed);
        Assert.Equal(ProcessExecutionStatus.Waiting, observed.Status);
        Assert.Equal(Serialize(running), Serialize(observed.RuntimeStatus));
        Assert.Null(observed.Parameters);
        Assert.Null(observed.Output);

        var pause = Pause(controlledStart, running, "scheduler-control/pause", DateTimeOffset.UtcNow);
        await client.RaiseCohesiveProcessControlAsync(controlledStart, pause, timeout.Token);
        var paused = await WaitForControlStatus(
            client,
            controlledSchedule.InstanceId,
            status => status.ControlMode == ProcessControlMode.Paused
                && status.ControlRevision != running.ControlRevision,
            timeout.Token);

        var inspect = Inspect(controlledStart, paused, "scheduler-control/inspect", DateTimeOffset.UtcNow);
        await client.RaiseCohesiveProcessControlAsync(controlledStart, inspect, timeout.Token);

        await client.RaiseCohesiveProcessControlAsync(controlledStart, pause, timeout.Token);

        var @continue = Continue(
            controlledStart,
            paused,
            "scheduler-control/continue",
            DateTimeOffset.UtcNow);
        await client.RaiseCohesiveProcessControlAsync(controlledStart, @continue, timeout.Token);
        var continued = await WaitForControlStatus(
            client,
            controlledSchedule.InstanceId,
            status => status.ControlMode == ProcessControlMode.Running
                && status.ControlRevision != paused.ControlRevision,
            timeout.Token);
        var cancel = new CancelProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(controlledStart, "scheduler-control/cancel", DateTimeOffset.UtcNow),
            Expectation(continued),
            new("scheduler.cancel"));
        await client.RaiseCohesiveProcessControlAsync(controlledStart, cancel, timeout.Token);
        var cancelledInstance = await client.WaitForInstanceCompletionAsync(
            controlledSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        var cancelled = Assert.IsType<DurableTaskSequentialProcessResult>(
            cancelledInstance.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessControlMode.Cancelled, cancelled.Control.Mode);
        Assert.Equal(ProcessActivationDisposition.Cancelled, cancelled.Disposition);
        var cancelledObservation = await executionRepository.GetAsync(
            OperationContext.Create(cancellationToken: timeout.Token),
            controlledSchedule.InstanceId);
        Assert.NotNull(cancelledObservation);
        Assert.Equal(ProcessExecutionStatus.Cancelled, cancelledObservation.Status);
        Assert.Equal(
            ExecutionTerminalOutcomeKind.Cancelled,
            cancelledObservation.RuntimeStatus?.TerminalOutcome.Kind);

        var restartStart = Start(
            restartPlan,
            InstantValue(dueAtUtc),
            "instance/scheduler-lifecycle-restart");
        var restartSchedule = await client.ScheduleCohesiveProcessAsync(restartStart, timeout.Token);
        var restartRunning = await WaitForActiveWait(
            client,
            restartSchedule.InstanceId,
            ProcessWaitKind.Timer,
            timeout.Token);
        var restart = Restart(
            restartStart,
            restartRunning,
            "scheduler-control/restart",
            DateTimeOffset.UtcNow,
            new("process-attempt/2"));
        await client.RaiseCohesiveProcessControlAsync(restartStart, restart, timeout.Token);
        var replacement = await WaitForControlStatus(
            client,
            restartSchedule.InstanceId,
            static status => status.CurrentAttemptId == new ProcessAttemptId("process-attempt/2")
                && status.ControlMode == ProcessControlMode.Running,
            timeout.Token);
        var terminate = new TerminateProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(restartStart, "scheduler-control/terminate", DateTimeOffset.UtcNow),
            Expectation(replacement),
            new("scheduler.terminate"),
            ProcessAttemptCleanupRequirement.RetainEvidence);
        await client.RaiseCohesiveProcessControlAsync(restartStart, terminate, timeout.Token);
        var terminatedInstance = await client.WaitForInstanceCompletionAsync(
            restartSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        var terminated = Assert.IsType<DurableTaskSequentialProcessResult>(
            terminatedInstance.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessControlMode.Terminated, terminated.Control.Mode);
        Assert.Equal(
            [ProcessControlAttemptDisposition.Abandoned, ProcessControlAttemptDisposition.Terminated],
            terminated.Control.Attempts.Select(static attempt => attempt.Disposition));
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_AuthoredCancellationRunsExactFinalizerBeforeTerminalControl()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var fixture = CancellationFinalizerDurabilityTestFixture.Create();
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(fixture.Plan), Physical(fixture.FinalizerPlan)],
            [fixture.Binding]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var worker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var start = Start(
            fixture.Plan,
            "input/durable-cancellable-parent",
            $"instance/scheduler-authored-cancellation/{Guid.NewGuid():N}");
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, timeout.Token);
        var waiting = await WaitForActiveWait(
            client,
            scheduled.InstanceId,
            ProcessWaitKind.Timer,
            timeout.Token);
        var cancel = new CancelProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(start, "scheduler-control/authored-cancellation", DateTimeOffset.UtcNow),
            Expectation(waiting),
            new("scheduler.authored-cancellation"));

        await client.RaiseCohesiveProcessControlAsync(start, cancel, timeout.Token);
        var completed = await client.WaitForInstanceCompletionAsync(
            scheduled.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(
            completed.ReadOutputAs<DurableTaskSequentialProcessResult>());

        Assert.Equal(ProcessActivationDisposition.Cancelled, result.Disposition);
        Assert.Equal(ProcessControlMode.Cancelled, result.Control.Mode);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, result.State.Terminal.Kind);
        Assert.Equal(
            ProcessChildDisposition.Completed,
            Assert.Single(result.State.Children, static child =>
                child.Purpose == ProcessChildPurpose.Compensation).Disposition);
        var finalizerOperation = Assert.Single(result.DurableOperations);
        var finalizerTarget = Assert.IsType<ProcessChildRequestTarget>(
            finalizerOperation.State.Request.ChildTarget);
        var finalizerInstance = await client.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                start.ActivationContext.AuthorityScope,
                finalizerTarget.Continuation.ProcessInstanceId),
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, finalizerInstance?.RuntimeStatus);
        Assert.Equal(
            ProcessActivationDisposition.Completed,
            finalizerInstance?.ReadOutputAs<DurableTaskSequentialProcessResult>()?.Disposition);

        await worker.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_LifecycleDispatcherRetainsExactResponsesAcrossTerminalAndWorkerReplacement()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var restartPlan = CompileInputTimerPlan(
            "process/durable-task-control-dispatch-restart",
            ProcessRecoveryPolicy.RestartAttempt);
        var cancelPlan = CompileInputTimerPlan(
            "process/durable-task-control-dispatch-cancel",
            ProcessRecoveryPolicy.ContinueAttempt);
        var rolloverPlan = CompileControlRolloverPlan(
            DateTimeOffset.UtcNow.AddMinutes(3),
            "process/durable-task-control-dispatch-rollover");
        var catalog = new DurableTaskSequentialProcessPlanCatalog([
            Physical(restartPlan),
            Physical(cancelPlan),
            Physical(rolloverPlan)
        ]);
        var run = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var firstWorker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await firstWorker.StartAsync(timeout.Token);
        var firstClient = firstWorker.Services.GetRequiredService<DurableTaskClient>();
        var restartStart = Start(
            restartPlan,
            InstantValue(DateTimeOffset.UtcNow.AddMinutes(3)),
            $"instance/control-dispatch/{run}/restart");
        var admitted = await firstClient.AdmitCohesiveProcessAsync(
            StartAdmission(
                restartStart,
                $"command/control-dispatch/{run}/start",
                $"idempotency/control-dispatch/{run}/start"),
            timeout.Token);
        Assert.Equal(ProcessStartDisposition.Accepted, admitted.Disposition);
        var physical = DurableTaskSequentialProcessIdentities.OrchestrationInstance(
            restartStart.ActivationContext.AuthorityScope,
            restartStart.Receipt.Request.InitialContinuation.ProcessInstanceId);
        var running = await WaitForActiveWait(
            firstClient,
            physical,
            ProcessWaitKind.Timer,
            timeout.Token);

        var pause = Pause(
            restartStart,
            running,
            $"control-dispatch/{run}/pause",
            DateTimeOffset.UtcNow);
        var wrongDefinition = new ExecutionDefinitionReference(restartPlan.DefinitionReference.DefinitionId,
            new("wrong-revision"), restartPlan.DefinitionReference.Fingerprint);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => firstClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(pause, wrongDefinition), timeout.Token));
        var paused = await firstClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(pause, restartPlan.DefinitionReference),
            timeout.Token);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => firstClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(pause, wrongDefinition), timeout.Token));
        Assert.Equal(ProcessControlDecisionDisposition.Applied, paused.Disposition);
        Assert.Equal(ProcessControlMode.Paused, paused.Status.ControlMode);

        var idempotentPause = new PauseProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            new(
                new($"control-dispatch/{run}/pause-idempotent-retry"),
                pause.Context.IdempotencyKey,
                pause.Context.ProcessInstanceId,
                pause.Context.Authorization,
                pause.Context.IssuedAtUtc,
                pause.Context.Provenance),
            pause.Expectation!);
        var idempotentReplay = await firstClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(idempotentPause),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.Replayed, idempotentReplay.Disposition);
        Assert.Equal(pause.Context.CommandId, idempotentReplay.Receipt?.CommandId);
        Assert.Equal(Serialize(paused.Status), Serialize(idempotentReplay.Status));

        var changedIdentity = new PauseProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            new(
                pause.Context.CommandId,
                new($"idempotency/control-dispatch/{run}/changed"),
                pause.Context.ProcessInstanceId,
                pause.Context.Authorization,
                pause.Context.IssuedAtUtc,
                pause.Context.Provenance),
            pause.Expectation!);
        var identityConflict = await firstClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(changedIdentity),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.IdentityConflict, identityConflict.Disposition);

        var staleContinue = new ContinueProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(
                restartStart,
                $"control-dispatch/{run}/continue-stale",
                DateTimeOffset.UtcNow),
            Expectation(running));
        var stale = await firstClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(staleContinue),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.StaleRevision, stale.Disposition);

        await firstWorker.StopAsync(timeout.Token);
        using var replacementWorker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await replacementWorker.StartAsync(timeout.Token);
        var replacementClient = replacementWorker.Services.GetRequiredService<DurableTaskClient>();
        var replayedPause = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(pause),
            timeout.Token);
        Assert.Equal(Serialize(paused), Serialize(replayedPause));

        var @continue = Continue(
            restartStart,
            paused.Status,
            $"control-dispatch/{run}/continue",
            DateTimeOffset.UtcNow);
        var continued = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(@continue),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.Applied, continued.Disposition);
        Assert.Equal(ProcessControlMode.Running, continued.Status.ControlMode);
        var continuedAtSafePoint = await WaitForControlStatus(
            replacementClient,
            physical,
            status => status.ControlMode == ProcessControlMode.Running
                && status.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint
                && status.ControlRevision != continued.Status.ControlRevision,
            timeout.Token);

        var restart = Restart(
            restartStart,
            continuedAtSafePoint,
            $"control-dispatch/{run}/restart",
            DateTimeOffset.UtcNow,
            new($"process-attempt/{run}/replacement"));
        var restarted = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(restart),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.Applied, restarted.Disposition);
        Assert.Equal(restart.Plan.NewAttemptId, restarted.Status.CurrentAttemptId);
        var replacementAtSafePoint = await WaitForControlStatus(
            replacementClient,
            physical,
            status => status.CurrentAttemptId == restart.Plan.NewAttemptId
                && status.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint
                && status.ControlRevision != restarted.Status.ControlRevision,
            timeout.Token);

        var terminate = new TerminateProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(
                restartStart,
                $"control-dispatch/{run}/terminate",
                DateTimeOffset.UtcNow),
            Expectation(replacementAtSafePoint),
            new("tests.control-dispatch.terminate"),
            ProcessAttemptCleanupRequirement.RetainEvidence);
        var terminated = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(terminate),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.Applied, terminated.Disposition);
        Assert.Equal(ProcessControlMode.Terminated, terminated.Status.ControlMode);
        var replayedTerminate = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(terminate),
            timeout.Token);
        Assert.Equal(Serialize(terminated), Serialize(replayedTerminate));

        var alreadyTerminated = new TerminateProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(
                restartStart,
                $"control-dispatch/{run}/terminate-again",
                DateTimeOffset.UtcNow),
            Expectation(terminated.Status),
            new("tests.control-dispatch.terminate-again"),
            ProcessAttemptCleanupRequirement.RetainEvidence);
        var terminalNoOp = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(alreadyTerminated),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.AlreadySatisfied, terminalNoOp.Disposition);

        var cancelStart = Start(
            cancelPlan,
            InstantValue(DateTimeOffset.UtcNow.AddMinutes(3)),
            $"instance/control-dispatch/{run}/cancel");
        var cancelAdmission = StartAdmission(
            cancelStart,
            $"command/control-dispatch/{run}/cancel-start",
            $"idempotency/control-dispatch/{run}/cancel-start");
        Assert.Equal(
            ProcessStartDisposition.Accepted,
            (await replacementClient.AdmitCohesiveProcessAsync(cancelAdmission, timeout.Token)).Disposition);
        var cancelPhysical = DurableTaskSequentialProcessIdentities.OrchestrationInstance(
            cancelStart.ActivationContext.AuthorityScope,
            cancelStart.Receipt.Request.InitialContinuation.ProcessInstanceId);
        var cancelRunning = await WaitForActiveWait(
            replacementClient,
            cancelPhysical,
            ProcessWaitKind.Timer,
            timeout.Token);
        var cancel = new CancelProcessCommand(
            ProcessControlCommand.CurrentSchemaVersion,
            ControlContext(
                cancelStart,
                $"control-dispatch/{run}/cancel",
                DateTimeOffset.UtcNow),
            Expectation(cancelRunning),
            new("tests.control-dispatch.cancel"));
        var cancelled = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(cancel),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.Applied, cancelled.Disposition);
        Assert.Equal(ProcessControlMode.Cancelled, cancelled.Status.ControlMode);

        var rolloverStart = Start(
            rolloverPlan,
            "rollover",
            $"instance/control-dispatch/{run}/rollover");
        Assert.Equal(
            ProcessStartDisposition.Accepted,
            (await replacementClient.AdmitCohesiveProcessAsync(
                StartAdmission(
                    rolloverStart,
                    $"command/control-dispatch/{run}/rollover-start",
                    $"idempotency/control-dispatch/{run}/rollover-start"),
                timeout.Token)).Disposition);
        var rolloverPhysical = DurableTaskSequentialProcessIdentities.OrchestrationInstance(
            rolloverStart.ActivationContext.AuthorityScope,
            rolloverStart.Receipt.Request.InitialContinuation.ProcessInstanceId);
        var rolloverWaiting = await WaitForControlStatus(
            replacementClient,
            rolloverPhysical,
            status => status.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint
                && status.CurrentAttempt.LastSafePointNode == new ExecutionNodeId("timer")
                && status.Runtime.Waits.Any(wait => wait.Node == new ExecutionNodeId("timer")),
            timeout.Token);
        Assert.Equal(new ExecutionNodeId("timer"), rolloverWaiting.CurrentAttempt.LastSafePointNode);
        Assert.True(rolloverWaiting.CurrentAttempt.CompletedActivationCount >= 2);
        var rolloverPause = Pause(
            rolloverStart,
            rolloverWaiting,
            $"control-dispatch/{run}/rollover-pause",
            DateTimeOffset.UtcNow);
        var rolloverPaused = await replacementClient.AdmitCohesiveProcessControlAsync(
            ControlAdmission(rolloverPause),
            timeout.Token);
        Assert.Equal(ProcessControlDecisionDisposition.Applied, rolloverPaused.Disposition);
        Assert.Equal(ProcessControlMode.Paused, rolloverPaused.Status.ControlMode);

        var wrongScope = new DurableTaskProcessControlAdmission(
            new PauseProcessCommand(
                ProcessControlCommand.CurrentSchemaVersion,
                ControlContext(
                    restartStart,
                    $"control-dispatch/{run}/missing",
                    DateTimeOffset.UtcNow),
                Expectation(terminated.Status)),
            ControlInvocation(
                ExecutionControlWireNames.Pause,
                restartStart,
                authorityScope: new("authority/tests", "tenant/other")));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            replacementClient.AdmitCohesiveProcessControlAsync(wrongScope, timeout.Token));

        await replacementWorker.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_RestartAttemptClosesOldChildBeforeReplacementCompletes()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var fixture = CompileRestartableTimerChildParentPlan();
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(fixture.Parent), Physical(fixture.Child)],
            [fixture.Binding]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var worker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();
        var dueAtUtc = DateTimeOffset.UtcNow.AddSeconds(5);
        var start = Start(
            fixture.Parent,
            InstantValue(dueAtUtc),
            $"instance/scheduler-restart-child/{Guid.NewGuid():N}");
        var scheduled = await client.ScheduleCohesiveProcessAsync(start, timeout.Token);
        var waiting = await WaitForActiveWait(
            client,
            scheduled.InstanceId,
            ProcessWaitKind.Request,
            timeout.Token);
        var restart = Restart(
            start,
            waiting,
            "scheduler-control/restart-child",
            DateTimeOffset.UtcNow,
            new("process-attempt/2"));
        await client.RaiseCohesiveProcessControlAsync(start, restart, timeout.Token);

        var completed = await client.WaitForInstanceCompletionAsync(
            scheduled.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            completed.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            completed.FailureDetails?.ToString());
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(
            completed.ReadOutputAs<DurableTaskSequentialProcessResult>());

        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Equal(new ProcessAttemptId("process-attempt/2"), result.State.Continuation.ProcessAttemptId);
        Assert.Equal(ProcessChildDisposition.Completed, Assert.Single(result.State.Children).Disposition);
        Assert.Equal(
            [ProcessControlAttemptDisposition.Abandoned, ProcessControlAttemptDisposition.Current],
            result.Control.Attempts.Select(static attempt => attempt.Disposition));
        Assert.Equal(2, result.DurableOperations.Length);
        var abandoned = result.DurableOperations.Single(operation =>
            Assert.IsType<ProcessInteractionOrigin>(operation.State.Request.Context.Origin)
                .Continuation.ProcessAttemptId == start.Receipt.Request.InitialContinuation.ProcessAttemptId);
        var replacement = result.DurableOperations.Single(operation =>
            Assert.IsType<ProcessInteractionOrigin>(operation.State.Request.Context.Origin)
                .Continuation.ProcessAttemptId == new ProcessAttemptId("process-attempt/2"));
        Assert.Equal(DurableTaskDurableOperationDisposition.ResultDispositioned, abandoned.Disposition);
        Assert.Equal(DurableOperationResultArrival.Stale, abandoned.State.Admission?.Arrival);
        Assert.Equal(DurableTaskDurableOperationDisposition.ReplyReady, replacement.Disposition);

        var abandonedTarget = Assert.IsType<ProcessChildRequestTarget>(abandoned.State.Request.ChildTarget);
        var abandonedInstance = await client.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                start.ActivationContext.AuthorityScope,
                abandonedTarget.Continuation.ProcessInstanceId),
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, abandonedInstance?.RuntimeStatus);
        var abandonedChild = Assert.IsType<DurableTaskSequentialProcessResult>(
            abandonedInstance!.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Cancelled, abandonedChild.Disposition);
        Assert.Equal(ProcessControlMode.Cancelled, abandonedChild.Control.Mode);

        var replacementTarget = Assert.IsType<ProcessChildRequestTarget>(replacement.State.Request.ChildTarget);
        var replacementInstance = await client.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                start.ActivationContext.AuthorityScope,
                replacementTarget.Continuation.ProcessInstanceId),
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, replacementInstance?.RuntimeStatus);
        Assert.Equal(
            ProcessActivationDisposition.Completed,
            replacementInstance?.ReadOutputAs<DurableTaskSequentialProcessResult>()?.Disposition);

        await worker.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_AdmitsFailedChildReplyWhileTopLevelFailureRemainsPhysical()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var fixture = CompileFailingChildParentPlan();
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(fixture.Parent), Physical(fixture.Child)],
            [fixture.Binding]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var worker = SchedulerHost(connectionString, catalog, FailingRelationHost.Instance);
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();

        var parentStart = Start(
            fixture.Parent,
            "failed-child-input",
            $"instance/scheduler-failed-child-parent/{Guid.NewGuid():N}");
        var parentSchedule = await client.ScheduleCohesiveProcessAsync(parentStart, timeout.Token);
        var parentInstance = await client.WaitForInstanceCompletionAsync(
            parentSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            parentInstance.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            $"Parent physical failure: {parentInstance.FailureDetails}");
        var parent = Assert.IsType<DurableTaskSequentialProcessResult>(
            parentInstance.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, parent.Disposition);
        Assert.Equal(StringValue("parent-observed-child-failure"), parent.State.Terminal.Detail?.Value);
        Assert.Equal(ProcessChildDisposition.Failed, Assert.Single(parent.State.Children).Disposition);
        var operation = Assert.Single(parent.DurableOperations);
        Assert.Equal(DurableTaskDurableOperationDisposition.ReplyReady, operation.Disposition);
        Assert.Equal(DurableOperationStatus.Dispositioned, operation.State.Status);
        var attempt = Assert.Single(operation.State.Attempts);
        Assert.Equal(DurableOperationAttemptStage.Acknowledged, attempt.Stage);
        var acknowledgement = Assert.IsType<DurableOperationAcknowledgement>(operation.State.Acknowledgement);
        var failureOutcome = Assert.IsType<RequestFailureOutcome>(acknowledgement.Outcome);
        Assert.Equal(ChildOutcomeMapping.Failed, failureOutcome.Id);
        Assert.Equal(attempt.Claim.AttemptId, acknowledgement.AttemptId);
        Assert.Null(acknowledgement.RecoveryIdentity);
        var childTarget = Assert.IsType<ProcessChildRequestTarget>(operation.State.Request.ChildTarget);
        var origin = Assert.IsType<ProcessInteractionOrigin>(acknowledgement.ReplyOrigin);
        Assert.Equal(childTarget.Definition, origin.Definition);
        Assert.Equal(childTarget.Continuation, origin.Continuation);
        Assert.Equal(DurableOperationAdmissionDisposition.Accepted, operation.State.Admission?.Disposition);

        var childInstance = await client.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                parentStart.ActivationContext.AuthorityScope,
                childTarget.Continuation.ProcessInstanceId),
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, childInstance?.RuntimeStatus);
        var child = Assert.IsType<DurableTaskSequentialProcessResult>(
            childInstance!.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Failed, child.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Failed, child.State.Terminal.Kind);
        Assert.Equal(childTarget.Definition, child.State.Definition);
        Assert.Equal(childTarget.Continuation, child.State.Continuation);
        Assert.Contains(child.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(
            PortableValue.Concrete(
                ProcessChildFailureContract(),
                ObservationValue.FromObject(new ProcessChildFailure(origin.Node, child.Diagnostics))),
            failureOutcome.Value);

        var topLevelStart = Start(
            fixture.Child,
            "top-level-failure",
            $"instance/scheduler-top-level-failure/{Guid.NewGuid():N}");
        var topLevelSchedule = await client.ScheduleCohesiveProcessAsync(topLevelStart, timeout.Token);
        var topLevel = await client.WaitForInstanceCompletionAsync(
            topLevelSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Failed, topLevel.RuntimeStatus);
        Assert.Contains(nameof(DurableTaskProcessFailedException), topLevel.FailureDetails?.ErrorType);
        var repository = new DurableTaskProcessExecutionRepository(client);
        var retainedFailure = await repository.GetValuesAsync(OperationContext.Create(),
            topLevelStart.ActivationContext.AuthorityScope, topLevelStart.Receipt.Request.Context.ProcessInstanceId);
        Assert.Equal(Cohesive.Processes.Runtime.ProcessExecutionValueReadState.Available, retainedFailure.State);
        Assert.Equal(ExecutionTerminalOutcomeKind.Failed, retainedFailure.Values!.TerminalOutcome!.Kind);
        Assert.Equal(topLevelStart.Receipt.Request.Definition, retainedFailure.Values.Definition);
        Assert.Equal(topLevelStart.Receipt.Request.InitialContinuation, retainedFailure.Values.TerminalContinuation);
        Assert.False(retainedFailure.Values.Evidence.IsDefaultOrEmpty);
        var retainedTraces = await repository.GetTracesAsync(OperationContext.Create(), topLevelSchedule.InstanceId);
        Assert.Equal(Cohesive.Processes.Runtime.ProcessExecutionTraceReadState.Available, retainedTraces.State);


        await worker.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_RetainedQuotaSerializesDistinctStartsAndAllowsReplayAndConflictAtCapacity()
    {
        var run = Guid.NewGuid().ToString("N");
        var plan = Compile(Definition("return", [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: $"process/quota/{run}");
        using var worker = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            new DurableTaskSequentialProcessPlanCatalog([Physical(plan)], maximumRetainedInstances: 1), RejectingHost.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await worker.StartAsync(timeout.Token);
        var client = worker.Services.GetRequiredService<DurableTaskClient>();

        DurableTaskProcessStartAdmission Admission(string id, string input)
        {
            var start = Start(plan, input, $"instance/{run}/{id}");
            return StartAdmission(start, $"command/{run}/{id}", $"retry/{run}/{id}");
        }

        var ids = new[] { "alpha", "beta" };
        var decisions = await Task.WhenAll(ids.Select(id => client.AdmitCohesiveProcessAsync(Admission(id, "same"), timeout.Token)));
        Assert.Single(decisions, decision => decision.Disposition == ProcessStartDisposition.QuotaExceeded);
        var winner = ids[Array.FindIndex(decisions, decision => decision.Disposition == ProcessStartDisposition.Accepted)];
        Assert.Equal(ProcessStartDisposition.Replayed,
            (await client.AdmitCohesiveProcessAsync(Admission(winner, "same"), timeout.Token)).Disposition);
        Assert.Equal(ProcessStartDisposition.CommandIdentityConflict,
            (await client.AdmitCohesiveProcessAsync(Admission(winner, "changed"), timeout.Token)).Disposition);
        await worker.StopAsync(timeout.Token);
        foreach (var (mismatchedLimit, prior) in new (int?, int?)[] { (null, null), (100, null), (100, 99) })
        {
            using var replacement = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
                new DurableTaskSequentialProcessPlanCatalog([Physical(plan)], maximumRetainedInstances: mismatchedLimit, raiseQuotaFrom: prior), RejectingHost.Instance);
            await replacement.StartAsync(timeout.Token);
            var other = replacement.Services.GetRequiredService<DurableTaskClient>();
            Assert.Equal(ProcessStartDisposition.QuotaPolicyMismatch,
                (await other.AdmitCohesiveProcessAsync(Admission("new", "value"), timeout.Token)).Disposition);
            await replacement.StopAsync(timeout.Token);
        }

        using var upgraded = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            new DurableTaskSequentialProcessPlanCatalog([Physical(plan)], maximumRetainedInstances: 2, raiseQuotaFrom: 1), RejectingHost.Instance);
        await upgraded.StartAsync(timeout.Token);
        var raised = upgraded.Services.GetRequiredService<DurableTaskClient>();
        Assert.Equal(ProcessStartDisposition.Accepted, (await raised.AdmitCohesiveProcessAsync(Admission("new", "value"), timeout.Token)).Disposition);
        Assert.Equal(ProcessStartDisposition.QuotaExceeded, (await raised.AdmitCohesiveProcessAsync(Admission("third", "value"), timeout.Token)).Disposition);
        Assert.Equal(ProcessStartDisposition.Replayed, (await raised.AdmitCohesiveProcessAsync(Admission(winner, "same"), timeout.Token)).Disposition);
        await upgraded.StopAsync(timeout.Token);

        using var stale = SchedulerHost(Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")!,
            new DurableTaskSequentialProcessPlanCatalog([Physical(plan)], maximumRetainedInstances: 1), RejectingHost.Instance);
        await stale.StartAsync(timeout.Token);
        var old = stale.Services.GetRequiredService<DurableTaskClient>();
        Assert.Equal(ProcessStartDisposition.QuotaPolicyMismatch,
            (await old.AdmitCohesiveProcessAsync(Admission("stale", "new"), timeout.Token)).Disposition);
        Assert.Equal(ProcessStartDisposition.QuotaPolicyMismatch,
            (await old.AdmitCohesiveProcessAsync(Admission(winner, "same"), timeout.Token)).Disposition);
        await stale.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_StartAdmissionIsLinearizableAndSurvivesWorkerReplacement()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var plan = Compile(
            Definition(
                "return",
                [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: "process/durable-task-scheduler-start-admission");
        var catalog = new DurableTaskSequentialProcessPlanCatalog([Physical(plan)]);
        var run = Guid.NewGuid().ToString("N");
        var start = Start(plan, "accepted", $"instance/start-admission/{run}");
        var first = StartAdmission(
            start,
            $"command/start-admission/{run}/first",
            $"idempotency/start-admission/{run}/first");
        var second = StartAdmission(
            start,
            $"command/start-admission/{run}/second",
            $"idempotency/start-admission/{run}/second");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var firstWorker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await firstWorker.StartAsync(timeout.Token);
        var firstClient = firstWorker.Services.GetRequiredService<DurableTaskClient>();
        var apiCatalog = ExecutionControlApiCatalog.Create();
        IExecutionControlApiDispatcher firstDispatcher = new InMemoryExecutionControlApiAdapter(
            Catalog(),
            apiCatalog,
            startDispatcher: firstClient.CreateCohesiveProcessStartDispatcher(
                (_, _, _) => start.ActivationContext));

        var admissions = new[] { first, second };
        var decisions = await Task.WhenAll(admissions.Select(admission =>
            DispatchStart(firstDispatcher, apiCatalog, admission, timeout.Token)));
        var acceptedIndex = Array.FindIndex(
            decisions,
            static decision => decision.Disposition == ProcessStartDisposition.Accepted);
        Assert.InRange(acceptedIndex, 0, admissions.Length - 1);
        Assert.Single(decisions, static decision => decision.Disposition == ProcessStartDisposition.Accepted);
        Assert.Single(decisions, static decision => decision.Disposition == ProcessStartDisposition.InstanceConflict);
        var accepted = decisions[acceptedIndex];
        var winner = admissions[acceptedIndex];
        var commandConflict = await DispatchStart(
            firstDispatcher,
            apiCatalog,
            StartAdmission(
                start,
                winner.Request.Context.CommandId.Value,
                winner.Request.Context.IdempotencyKey.Value,
                input: "changed-by-command"),
            timeout.Token);
        var idempotencyConflict = await DispatchStart(
            firstDispatcher,
            apiCatalog,
            StartAdmission(
                start,
                $"command/start-admission/{run}/idempotency-conflict",
                winner.Request.Context.IdempotencyKey.Value,
                input: "changed-by-idempotency"),
            timeout.Token);
        var idempotentReplay = await DispatchStart(
            firstDispatcher,
            apiCatalog,
            StartAdmission(
                start,
                $"command/start-admission/{run}/idempotent-retry",
                winner.Request.Context.IdempotencyKey.Value),
            timeout.Token);

        Assert.Equal(ProcessStartDisposition.CommandIdentityConflict, commandConflict.Disposition);
        Assert.Equal(ProcessStartDisposition.IdempotencyConflict, idempotencyConflict.Disposition);
        Assert.Equal(ProcessStartDisposition.Replayed, idempotentReplay.Disposition);
        Assert.Equal(accepted.Admission, idempotentReplay.Admission);
        var physicalInstance = DurableTaskSequentialProcessIdentities.OrchestrationInstance(
            start.ActivationContext.AuthorityScope,
            start.Receipt.Request.Context.ProcessInstanceId);
        var completed = await firstClient.WaitForInstanceCompletionAsync(
            physicalInstance,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        Assert.Equal(
            ProcessActivationDisposition.Completed,
            completed.ReadOutputAs<DurableTaskSequentialProcessResult>()?.Disposition);

        var unavailableStart = Start(
            plan,
            "unavailable-definition",
            $"instance/start-admission/{run}/unavailable");
        var unavailableAdmission = StartAdmission(
            unavailableStart,
            $"command/start-admission/{run}/unavailable",
            $"idempotency/start-admission/{run}/unavailable",
            definition: DefinitionReference("process/not-deployed-start-admission", 'f'));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchStart(
            firstDispatcher,
            apiCatalog,
            unavailableAdmission,
            timeout.Token));
        Assert.Null(await firstClient.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                unavailableStart.ActivationContext.AuthorityScope,
                unavailableStart.Receipt.Request.Context.ProcessInstanceId),
            getInputsAndOutputs: false,
            timeout.Token));

        var invalidInputStart = Start(
            plan,
            "invalid-input",
            $"instance/start-admission/{run}/invalid-input");
        var invalidInputAdmission = StartAdmission(
            invalidInputStart,
            $"command/start-admission/{run}/invalid-input",
            $"idempotency/start-admission/{run}/invalid-input",
            inputValue: PortableValue.Concrete(
                new(new ScalarTypeRef(ScalarTypeKind.Int64)),
                ObservationValue.FromInt64(42)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchStart(
            firstDispatcher,
            apiCatalog,
            invalidInputAdmission,
            timeout.Token));
        Assert.Null(await firstClient.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                invalidInputStart.ActivationContext.AuthorityScope,
                invalidInputStart.Receipt.Request.Context.ProcessInstanceId),
            getInputsAndOutputs: false,
            timeout.Token));

        var uncertainStart = Start(
            plan,
            "accepted-after-uncertain-transport",
            $"instance/start-admission/{run}/uncertain");
        var uncertainAdmission = StartAdmission(
            uncertainStart,
            $"command/start-admission/{run}/uncertain",
            $"idempotency/start-admission/{run}/uncertain");
        var uncertainAdmissionInstance = $"cohesive-process-start-admission-tests:{run}";
        _ = await firstClient.ScheduleNewOrchestrationInstanceAsync(
            DurableTaskSequentialProcessNames.StartAdmissionOrchestration,
            uncertainAdmission,
            new StartOrchestrationOptions(uncertainAdmissionInstance),
            timeout.Token);
        var uncertainRetry = await DispatchStart(
            firstDispatcher,
            apiCatalog,
            uncertainAdmission,
            timeout.Token);
        var uncertainOriginal = await firstClient.WaitForInstanceCompletionAsync(
            uncertainAdmissionInstance,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, uncertainOriginal.RuntimeStatus);
        var uncertainOriginalResult = Assert.IsType<Cohesive.Execution.ProcessStartResult>(
            uncertainOriginal.ReadOutputAs<Cohesive.Execution.ProcessStartResult>());
        Assert.Equal(
            [ProcessStartDisposition.Accepted, ProcessStartDisposition.Replayed],
            new[] { uncertainOriginalResult.Disposition, uncertainRetry.Disposition }.Order());
        Assert.Equal(uncertainOriginalResult.Admission, uncertainRetry.Admission);

        await firstWorker.StopAsync(timeout.Token);
        using var replacementWorker = SchedulerHost(connectionString, catalog, RejectingHost.Instance);
        await replacementWorker.StartAsync(timeout.Token);
        var replacementClient = replacementWorker.Services.GetRequiredService<DurableTaskClient>();
        IExecutionControlApiDispatcher replacementDispatcher = new InMemoryExecutionControlApiAdapter(
            Catalog(),
            apiCatalog,
            startDispatcher: replacementClient.CreateCohesiveProcessStartDispatcher(
                (_, _, _) => start.ActivationContext));

        var replay = await DispatchStart(
            replacementDispatcher,
            apiCatalog,
            admissions[acceptedIndex],
            timeout.Token);

        Assert.Equal(ProcessStartDisposition.Replayed, replay.Disposition);
        Assert.Equal(accepted.Admission, replay.Admission);
        await replacementWorker.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_RedeliversExactDurableRequestAfterWorkerShutdown()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var (plan, replyContract) = CompileRequestPlan(
            "process/durable-task-scheduler-request-worker-restart");
        var binding = Binding(plan, replyContract);
        var inner = new CountingDurableOperationAdapter(binding.Request);
        var adapter = new WorkerStoppingDurableOperationAdapter(inner);
        var adapters = new DurableOperationAdapterCatalog([adapter]);
        var catalog = new DurableTaskSequentialProcessPlanCatalog(
            [Physical(plan)],
            [binding],
            operationAdapterCapabilities: adapters);
        var start = Start(
            plan,
            "request-worker-restart",
            $"instance/request-worker-restart/{Guid.NewGuid():N}");

        // The stopped worker can leave its claimed activity invisible until one complete Scheduler lease expires.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var gate = adapter.Arm();
        using var firstWorker = SchedulerHost(connectionString, catalog, new EchoHost(), adapter);
        await firstWorker.StartAsync(timeout.Token);
        var firstClient = firstWorker.Services.GetRequiredService<DurableTaskClient>();
        var scheduled = await firstClient.ScheduleCohesiveProcessAsync(start, timeout.Token);
        await gate.WaitUntilEntered(timeout.Token);
        var firstInvocation = Assert.Single(adapter.Invocations);
        Assert.Empty(inner.Invocations);

        var stopping = firstWorker.StopAsync(timeout.Token);
        await gate.WaitUntilCancelled(timeout.Token);
        await stopping;
        Assert.Equal(1, gate.CancellationCount);
        Assert.Empty(inner.Invocations);

        using var replacementWorker = SchedulerHost(connectionString, catalog, new EchoHost(), adapter);
        await replacementWorker.StartAsync(timeout.Token);
        var replacementClient = replacementWorker.Services.GetRequiredService<DurableTaskClient>();
        var retained = await replacementClient.WaitForInstanceCompletionAsync(
            scheduled.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, retained.RuntimeStatus);
        var result = Assert.IsType<DurableTaskSequentialProcessResult>(
            retained.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, result.Disposition);
        Assert.Single(result.Control.Attempts);
        var operation = Assert.Single(result.DurableOperations);
        Assert.Equal(DurableOperationStatus.Dispositioned, operation.State.Status);
        var attempt = Assert.Single(operation.State.Attempts);
        Assert.Equal(firstInvocation.Request, operation.State.Request);
        Assert.Equal(firstInvocation.AttemptId, attempt.Claim.AttemptId);
        Assert.Equal(firstInvocation.Fence, attempt.Claim.Fence);

        var physicalInvocations = adapter.Invocations;
        Assert.Equal(2, physicalInvocations.Count);
        Assert.Equal(firstInvocation, physicalInvocations[1]);
        Assert.Single(inner.Invocations);
        await replacementWorker.StopAsync(timeout.Token);
    }

    [DurableTaskSchedulerFact]
    public async Task SchedulerEmulator_ProvesCompletionFailureDuplicateStartAndWorkerRestart()
    {
        var connectionString = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The Durable Task Scheduler connection string disappeared after test discovery.");
        var completedPlan = Compile(
            Definition(
                "return",
                [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: "process/durable-task-scheduler-completed");
        var failedPlan = Compile(
            Definition(
                "fail",
                [new FailProcessNode(new("fail"), Expr.Const("authored-failure"))]),
            definitionId: "process/durable-task-scheduler-failed");
        var transition = DefinitionReference("transition/durable-task-scheduler-restart", '3');
        var (restartPlan, replyContract) = CompileRequestPlan(
            "process/durable-task-scheduler-restart",
            transition);
        var (durableRequestPlan, durableReplyContract) = CompileRequestPlan(
            "process/durable-task-scheduler-durable-request");
        var durableBinding = Binding(durableRequestPlan, durableReplyContract);
        var restartBinding = Binding(restartPlan, replyContract);
        var childFixture = CompileChildParentPlan();
        var forkChildFixture = CompileSchedulerForkChildPlan();
        var recurrencePlan = CompileRecurrencePlan();
        var timerPlan = CompileInputTimerPlan();
        var awaitMatchFixture = CompileAwaitMatchPlan(
            interactionPriority: 10,
            timerPriority: 0,
            "process/durable-task-scheduler-await-match");
        var signalFixture = CompileSignalFixture(
            "process/durable-task-scheduler-signal",
            receiveTwice: false);
        var selfSignalFixture = CompileSelfSignalFixture("process/durable-task-scheduler-self-signal");
        var eventPlan = CompileDomainEventPlan(
            "process/durable-task-scheduler-domain-event",
            out var eventContract);
        var eventPublisher = new CountingDomainEventPublisher(eventContract);
        var durableOperations = new CountingDurableOperationAdapter(durableBinding.Request, deferredRequest: restartBinding.Request);
        var catalog = new DurableTaskSequentialProcessPlanCatalog([
            Physical(completedPlan),
            Physical(failedPlan),
            Physical(restartPlan),
            Physical(durableRequestPlan),
            Physical(childFixture.Parent),
            Physical(childFixture.Child),
            Physical(forkChildFixture.Parent),
            Physical(forkChildFixture.FastChild),
            Physical(forkChildFixture.SlowChild),
            Physical(recurrencePlan),
            Physical(timerPlan),
            Physical(awaitMatchFixture.Plan),
            Physical(signalFixture.Sender),
            Physical(signalFixture.Receiver),
            Physical(selfSignalFixture.Plan),
            Physical(eventPlan)
        ],
        [durableBinding, restartBinding, childFixture.Binding, forkChildFixture.Binding],
        new DomainEventPublisherResolver(eventPublisher),
        new DurableOperationAdapterCatalog([durableOperations]));
        var operations = new CountingEchoHost();
        var workerRestartHost = new WorkerStoppingAsyncProcessHost(operations);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var firstWorker = SchedulerHost(connectionString, catalog, workerRestartHost, durableOperations);
        var workerOptions = firstWorker.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<DurableTaskWorkerOptions>>()
            .Get(Microsoft.Extensions.Options.Options.DefaultName);
        Assert.Equal(DurableTaskProcessDataConverter.Create().GetType(), workerOptions.DataConverter.GetType());
        await firstWorker.StartAsync(timeout.Token);
        var firstClient = firstWorker.Services.GetRequiredService<DurableTaskClient>();

        var completedStart = Start(completedPlan, "completed", "instance/completed");
        var scheduled = await firstClient.ScheduleCohesiveProcessAsync(completedStart, timeout.Token);
        var completed = await firstClient.WaitForInstanceCompletionAsync(
            scheduled.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            completed.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            completed.FailureDetails?.ToString());
        Assert.Equal(
            ProcessActivationDisposition.Completed,
            completed.ReadOutputAs<DurableTaskSequentialProcessResult>()!.Disposition);
        var completedTraceRead = await new DurableTaskProcessExecutionRepository(firstClient).GetTracesAsync(
            OperationContext.Create(cancellationToken: timeout.Token),
            scheduled.InstanceId);
        Assert.Equal(ProcessExecutionTraceReadState.Available, completedTraceRead.State);
        var completedTraces = Assert.IsType<ProcessExecutionTraceArtifact>(completedTraceRead.Artifact);
        Assert.True(completedTraces.IsComplete);
        Assert.NotEmpty(completedTraces.Traces);
        var completedExplanation = await new DurableTaskProcessExecutionExplainRepository(
            new(firstClient),
            catalog).GetExplainAsync(
                OperationContext.Create(cancellationToken: timeout.Token),
                scheduled.InstanceId);
        Assert.NotNull(completedExplanation);
        Assert.Equal(completedPlan.DefinitionReference, completedExplanation.Definition.Definition);
        Assert.NotNull(completedExplanation.Trace);

        var duplicate = await firstClient.ScheduleCohesiveProcessAsync(completedStart, timeout.Token);
        Assert.True(duplicate.Replayed);
        Assert.Equal(scheduled.InstanceId, duplicate.InstanceId);

        var eventStart = Start(eventPlan, "event", "instance/scheduler-domain-event");
        var eventSchedule = await firstClient.ScheduleCohesiveProcessAsync(eventStart, timeout.Token);
        var eventCompleted = await firstClient.WaitForInstanceCompletionAsync(
            eventSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            eventCompleted.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            eventCompleted.FailureDetails?.ToString());
        var eventResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            eventCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        var publishedEvent = Assert.IsType<DomainEventEnvelope>(Assert.Single(eventResult.Emissions));
        var publication = Assert.Single(eventResult.DomainEventPublications);
        var publisherInvocation = Assert.Single(eventPublisher.Invocations);
        Assert.Equal(
            InteractionEnvelopeJsonSerializer.GetCanonicalBytes(publishedEvent),
            InteractionEnvelopeJsonSerializer.GetCanonicalBytes(publisherInvocation.DomainEvent));
        Assert.Equal(publisherInvocation.DeduplicationKey, publication.DeduplicationKey);
        var eventReplay = await firstClient.ScheduleCohesiveProcessAsync(eventStart, timeout.Token);
        Assert.True(eventReplay.Replayed);
        Assert.Single(eventPublisher.Invocations);

        var signalReceiverStart = Start(
            signalFixture.Receiver,
            "receiver",
            "instance/scheduler-signal-receiver");
        var signalReceiverSchedule = await firstClient.ScheduleCohesiveProcessAsync(
            signalReceiverStart,
            timeout.Token);
        var signalReceiverWaiting = await WaitForActiveWait(
            firstClient,
            signalReceiverSchedule.InstanceId,
            ProcessWaitKind.AwaitMatch,
            timeout.Token);
        var signalReceiverToken = Assert.Single(signalReceiverWaiting.Runtime.Tokens).TokenId;
        var signalReceiverContinuation = new ProcessContinuationIdentity(
            signalReceiverWaiting.ProcessInstanceId,
            signalReceiverWaiting.CurrentAttemptId);
        operations.RegisterSignalTarget(
            "route/process",
            new(signalReceiverContinuation, signalReceiverToken));
        var firstSignalStart = Start(
            signalFixture.Sender,
            "first",
            "instance/scheduler-signal-sender-first");
        var firstSignalSchedule = await firstClient.ScheduleCohesiveProcessAsync(firstSignalStart, timeout.Token);
        var firstSignalCompleted = await firstClient.WaitForInstanceCompletionAsync(
            firstSignalSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            firstSignalCompleted.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            firstSignalCompleted.FailureDetails?.ToString());
        var firstSignalResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            firstSignalCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        var firstSignal = Assert.IsType<SignalEnvelope>(Assert.Single(firstSignalResult.Emissions));
        Assert.Equal(signalFixture.Contract, firstSignal.Contract);
        var signalReceiverCompleted = await firstClient.GetInstanceAsync(
            signalReceiverSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        for (var attempt = 0;
            attempt < 100 && signalReceiverCompleted?.RuntimeStatus == OrchestrationRuntimeStatus.Running;
            attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
            signalReceiverCompleted = await firstClient.GetInstanceAsync(
                signalReceiverSchedule.InstanceId,
                getInputsAndOutputs: true,
                timeout.Token);
        }
        Assert.True(
            signalReceiverCompleted?.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            $"Signal receiver status: {signalReceiverCompleted?.RuntimeStatus}; "
            + $"custom status: {signalReceiverCompleted?.SerializedCustomStatus}; "
            + $"failure: {signalReceiverCompleted?.FailureDetails}.");
        Assert.NotNull(signalReceiverCompleted);
        var signalReceiverResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            signalReceiverCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, signalReceiverResult.Disposition);
        Assert.Equal(1, signalReceiverResult.InputAdmissions.Count(static admission =>
            admission.Disposition == ProcessInputAdmissionDisposition.Consumed));
        Assert.Contains(signalReceiverResult.InputAdmissions, admission =>
            admission.Input.Envelope == firstSignal);
        var firstSignalReplay = await firstClient.ScheduleCohesiveProcessAsync(firstSignalStart, timeout.Token);
        Assert.True(firstSignalReplay.Replayed);
        var signalReceiverAfterReplay = await firstClient.GetInstanceAsync(
            signalReceiverSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, signalReceiverAfterReplay?.RuntimeStatus);
        var signalReceiverReplayResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            signalReceiverAfterReplay!.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(
            signalReceiverResult.InputAdmissions.Select(Serialize),
            signalReceiverReplayResult.InputAdmissions.Select(Serialize));

        const string selfSignalInstance = "instance/scheduler-self-signal";
        var selfSignalStart = Start(
            selfSignalFixture.Plan,
            "self",
            selfSignalInstance);
        var selfSignalInitial = ProcessReferenceInterpreter.Create(
            selfSignalFixture.Plan,
            selfSignalStart.Receipt);
        var selfSignalRegistered = ProcessReferenceInterpreter.Activate(
            selfSignalFixture.Plan,
            selfSignalInitial,
            Activation(selfSignalInitial, ProcessActivationCause.Start, selfSignalStart),
            RejectingHost.Instance);
        var selfSignalWait = Assert.Single(selfSignalRegistered.State.Waits, static wait =>
            wait.Active && wait.Kind == ProcessWaitKind.AwaitMatch);
        operations.RegisterSignalTarget(
            "route/self",
            new(selfSignalRegistered.State.Continuation, selfSignalWait.Token));
        var selfSignalSchedule = await firstClient.ScheduleCohesiveProcessAsync(selfSignalStart, timeout.Token);
        var selfSignalCompleted = await firstClient.WaitForInstanceCompletionAsync(
            selfSignalSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            selfSignalCompleted.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            selfSignalCompleted.FailureDetails?.ToString());
        var selfSignalResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            selfSignalCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        var selfSignal = Assert.IsType<SignalEnvelope>(Assert.Single(selfSignalResult.Emissions));
        Assert.Equal(selfSignalFixture.Contract, selfSignal.Contract);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            Assert.Single(selfSignalResult.InputAdmissions).Disposition);
        Assert.Equal(2, Assert.Single(selfSignalResult.State.Forks).SelectedBranches.Length);

        var durableStart = Start(
            durableRequestPlan,
            "durable-request",
            "instance/durable-request");
        var durableSchedule = await firstClient.ScheduleCohesiveProcessAsync(durableStart, timeout.Token);
        var durableCompleted = await firstClient.WaitForInstanceCompletionAsync(
            durableSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, durableCompleted.RuntimeStatus);
        var durableResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            durableCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(
            DurableOperationStatus.Dispositioned,
            Assert.Single(durableResult.DurableOperations).State.Status);
        Assert.Single(durableOperations.Invocations);

        var childStart = Start(childFixture.Parent, "child", "instance/scheduler-child-parent");
        var childSchedule = await firstClient.ScheduleCohesiveProcessAsync(childStart, timeout.Token);
        var childCompleted = await firstClient.WaitForInstanceCompletionAsync(
            childSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            childCompleted.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            childCompleted.FailureDetails?.ToString());
        var childResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            childCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, childResult.Disposition);
        Assert.Equal(ProcessChildDisposition.Completed, Assert.Single(childResult.State.Children).Disposition);
        Assert.Equal(
            DurableOperationStatus.Dispositioned,
            Assert.Single(childResult.DurableOperations).State.Status);
        Assert.Single(durableOperations.Invocations);

        var forkChildStart = Start(
            forkChildFixture.Parent,
            "fork-child",
            "instance/scheduler-fork-child-parent");
        var forkChildSchedule = await firstClient.ScheduleCohesiveProcessAsync(forkChildStart, timeout.Token);
        var forkChildCompleted = await firstClient.WaitForInstanceCompletionAsync(
            forkChildSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            forkChildCompleted.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            forkChildCompleted.FailureDetails?.ToString());
        var forkChildResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            forkChildCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, forkChildResult.Disposition);
        Assert.Equal(2, forkChildResult.DurableOperations.Length);
        Assert.Contains(forkChildResult.State.Children, static child =>
            child.Disposition == ProcessChildDisposition.Completed);
        var cancelledChild = Assert.Single(forkChildResult.State.Children, static child =>
            child.Disposition == ProcessChildDisposition.CancellationRequested);
        var cancelledChildInstance = await firstClient.GetInstanceAsync(
            DurableTaskSequentialProcessIdentities.OrchestrationInstance(
                forkChildStart.ActivationContext.AuthorityScope,
                cancelledChild.Continuation.ProcessInstanceId),
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, cancelledChildInstance?.RuntimeStatus);
        Assert.Equal(
            ProcessActivationDisposition.Cancelled,
            cancelledChildInstance?.ReadOutputAs<DurableTaskSequentialProcessResult>()?.Disposition);

        var recurrenceStart = Start(recurrencePlan, "recurrence", "instance/scheduler-recurrence");
        var recurrenceSchedule = await firstClient.ScheduleCohesiveProcessAsync(recurrenceStart, timeout.Token);
        var recurrenceCompleted = await firstClient.WaitForInstanceCompletionAsync(
            recurrenceSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.True(
            recurrenceCompleted.RuntimeStatus == OrchestrationRuntimeStatus.Completed,
            recurrenceCompleted.FailureDetails?.ToString());
        var recurrenceResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            recurrenceCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(3, recurrenceResult.State.CompletedActivationCount);
        Assert.Equal(StringValue("exhausted"), recurrenceResult.State.Terminal.Detail?.Value);
        var recurrenceDuplicate = await firstClient.ScheduleCohesiveProcessAsync(recurrenceStart, timeout.Token);
        Assert.True(recurrenceDuplicate.Replayed);

        var timerDueAtUtc = DateTimeOffset.UtcNow.AddSeconds(5);
        var timerStart = Start(
            timerPlan,
            InstantValue(timerDueAtUtc),
            "instance/scheduler-timer-restart");
        var timerSchedule = await firstClient.ScheduleCohesiveProcessAsync(timerStart, timeout.Token);
        var timerWaiting = await WaitForActiveWait(
            firstClient,
            timerSchedule.InstanceId,
            ProcessWaitKind.Timer,
            timeout.Token);
        Assert.Equal(
            timerDueAtUtc,
            Assert.Single(timerWaiting.Runtime.Waits).DeadlineUtc);

        var awaitMatchDueAtUtc = DateTimeOffset.UtcNow.AddMinutes(1);
        var awaitMatchStart = Start(
            awaitMatchFixture.Plan,
            InstantValue(awaitMatchDueAtUtc),
            "instance/scheduler-await-match-restart");
        var awaitMatchSchedule = await firstClient.ScheduleCohesiveProcessAsync(
            awaitMatchStart,
            timeout.Token);
        var awaitMatchWaiting = await WaitForActiveWait(
            firstClient,
            awaitMatchSchedule.InstanceId,
            ProcessWaitKind.AwaitMatch,
            timeout.Token);

        var workerStoppingGate = workerRestartHost.Arm();
        var restartStart = Start(restartPlan, "restart", "instance/restart");
        var restartSchedule = await firstClient.ScheduleCohesiveProcessAsync(restartStart, timeout.Token);
        await workerStoppingGate.WaitUntilEntered(timeout.Token);
        Assert.Empty(operations.Transitions);

        var stopping = firstWorker.StopAsync(timeout.Token);
        await workerStoppingGate.WaitUntilCancelled(timeout.Token);
        await stopping;
        Assert.Equal(1, workerStoppingGate.CancellationCount);
        Assert.Empty(operations.Transitions);

        using var recoveredWorker = SchedulerHost(connectionString, catalog, workerRestartHost, durableOperations);
        await recoveredWorker.StartAsync(timeout.Token);
        var recoveredClient = recoveredWorker.Services.GetRequiredService<DurableTaskClient>();
        var waiting = await WaitForOutstandingRequest(
            recoveredClient,
            restartSchedule.InstanceId,
            timeout.Token);
        var firstInvocation = Assert.Single(operations.Transitions);
        Assert.Equal(restartPlan.DefinitionReference, firstInvocation.Process);
        Assert.Equal(transition, firstInvocation.Definition);
        var canonicalInitial = ProcessReferenceInterpreter.Create(restartPlan, restartStart.Receipt);
        var canonicalWaiting = ProcessReferenceInterpreter.Activate(
            restartPlan,
            canonicalInitial,
            Activation(canonicalInitial, ProcessActivationCause.Start, restartStart),
            new EchoHost());
        var requested = Assert.IsType<RequestEnvelope>(Assert.Single(canonicalWaiting.Emissions));
        var pendingRequest = await durableOperations.DeferredInvocation.WaitAsync(timeout.Token);
        Assert.Equal(requested.Context.EmissionId, pendingRequest.Request.Context.EmissionId);
        Assert.Equal(restartBinding.Request, pendingRequest.Request.Contract);
        durableOperations.CompleteDeferred(new RequestResultOutcome(new("accepted"), StringValue("accepted")));
        var recovered = await recoveredClient.WaitForInstanceCompletionAsync(
            restartSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, recovered.RuntimeStatus);
        var recoveredResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            recovered.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, recoveredResult.Disposition);
        Assert.Equal(StringValue("accepted"), recoveredResult.State.Terminal.Detail?.Value);
        Assert.All(
            recoveredResult.Evidence,
            item => Assert.Equal(restartPlan.DefinitionReference, item.Definition));
        Assert.Single(operations.Transitions);

        var awaitMatchInput = AwaitMatchInput(
            awaitMatchFixture,
            awaitMatchWaiting,
            "emission/scheduler-await-match");
        await recoveredClient.RaiseCohesiveProcessInteractionAsync(
            awaitMatchStart,
            awaitMatchInput,
            timeout.Token);
        var awaitMatchRecovered = await recoveredClient.WaitForInstanceCompletionAsync(
            awaitMatchSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, awaitMatchRecovered.RuntimeStatus);
        var awaitMatchResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            awaitMatchRecovered.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, awaitMatchResult.Disposition);
        Assert.Equal(
            new ExecutionNodeId("clause/interaction"),
            Assert.Single(awaitMatchResult.State.Waits).WinnerClause);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            Assert.Single(awaitMatchResult.InputAdmissions).Disposition);

        var awaitMatchTimerDueAtUtc = DateTimeOffset.UtcNow.AddSeconds(2);
        var awaitMatchTimerStart = Start(
            awaitMatchFixture.Plan,
            InstantValue(awaitMatchTimerDueAtUtc),
            "instance/scheduler-await-match-timer");
        var awaitMatchTimerSchedule = await recoveredClient.ScheduleCohesiveProcessAsync(
            awaitMatchTimerStart,
            timeout.Token);
        var awaitMatchTimerCompleted = await recoveredClient.WaitForInstanceCompletionAsync(
            awaitMatchTimerSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, awaitMatchTimerCompleted.RuntimeStatus);
        var awaitMatchTimerResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            awaitMatchTimerCompleted.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(
            new ExecutionNodeId("clause/timer"),
            Assert.Single(awaitMatchTimerResult.State.Waits).WinnerClause);
        Assert.Empty(awaitMatchTimerResult.InputAdmissions);

        var timerRecovered = await recoveredClient.WaitForInstanceCompletionAsync(
            timerSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, timerRecovered.RuntimeStatus);
        var timerResult = Assert.IsType<DurableTaskSequentialProcessResult>(
            timerRecovered.ReadOutputAs<DurableTaskSequentialProcessResult>());
        Assert.Equal(ProcessActivationDisposition.Completed, timerResult.Disposition);
        var timerWait = Assert.Single(timerResult.State.Waits);
        Assert.False(timerWait.Active);
        Assert.Equal(timerDueAtUtc, Assert.Single(timerWait.Timers).DueAtUtc);
        Assert.Equal(
            [ProcessActivationCause.Start, ProcessActivationCause.Timer],
            timerResult.Evidence.Select(static evidence => evidence.Cause));

        var failedStart = Start(failedPlan, "failed", "instance/failed");
        var failedSchedule = await recoveredClient.ScheduleCohesiveProcessAsync(failedStart, timeout.Token);
        var failed = await recoveredClient.WaitForInstanceCompletionAsync(
            failedSchedule.InstanceId,
            getInputsAndOutputs: true,
            timeout.Token);
        Assert.Equal(OrchestrationRuntimeStatus.Failed, failed.RuntimeStatus);
        Assert.Contains(nameof(DurableTaskProcessFailedException), failed.FailureDetails?.ErrorType);

        await recoveredWorker.StopAsync(timeout.Token);
    }

    internal static Microsoft.Extensions.Hosting.IHost SchedulerHost(
        string connectionString,
        DurableTaskSequentialProcessPlanCatalog catalog,
        IProcessReferenceHost processHost,
        IDurableOperationAdapter? durableOperationAdapter = null) =>
        SchedulerHost(
            connectionString,
            catalog,
            new SynchronousProcessReferenceHostAdapter(processHost),
            durableOperationAdapter);

    static Microsoft.Extensions.Hosting.IHost SchedulerHost(
        string connectionString,
        DurableTaskSequentialProcessPlanCatalog catalog,
        IAsyncProcessReferenceHost processHost,
        IDurableOperationAdapter? durableOperationAdapter = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(processHost);
        if (durableOperationAdapter is not null)
        {
            builder.Services.AddSingleton<IDurableOperationAdapterResolver>(
                new AdapterResolver(durableOperationAdapter));
        }
        builder.Services.AddDurableTaskWorker(worker =>
        {
            worker.AddCohesiveSequentialProcesses(catalog);
            worker.UseDurableTaskScheduler(connectionString);
        });
        builder.Services.AddDurableTaskClient(client => client.UseDurableTaskScheduler(connectionString));
        return builder.Build();
    }

    static async Task<ExecutionStatus> WaitForOutstandingRequest(
        DurableTaskClient client,
        string instanceId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var instance = await client.GetInstanceAsync(
                instanceId,
                getInputsAndOutputs: true,
                cancellationToken);
            var status = instance?.ReadCustomStatusAs<ExecutionStatus>();
            if (status is not null && !status.Runtime.Waits.IsEmpty)
            {
                return status;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
        var retained = await client.GetInstanceAsync(
            instanceId,
            getInputsAndOutputs: true,
            cancellationToken);
        throw new InvalidOperationException(
            $"Durable Task instance '{instanceId}' did not expose a canonical outstanding Request. "
            + $"Runtime status: {retained?.RuntimeStatus}; custom status: {retained?.SerializedCustomStatus}; "
            + $"failure: {retained?.FailureDetails}.");
    }

    internal static async Task<ExecutionStatus> WaitForActiveWait(
        DurableTaskClient client,
        string instanceId,
        ProcessWaitKind kind,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var instance = await client.GetInstanceAsync(
                instanceId,
                getInputsAndOutputs: true,
                cancellationToken);
            var status = instance?.ReadCustomStatusAs<ExecutionStatus>();
            if (status is not null && !status.Runtime.Waits.IsEmpty)
            {
                return status;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
        var retained = await client.GetInstanceAsync(
            instanceId,
            getInputsAndOutputs: true,
            cancellationToken);
        throw new InvalidOperationException(
            $"Durable Task instance '{instanceId}' did not expose a canonical active {kind} wait. "
            + $"Runtime status: {retained?.RuntimeStatus}; custom status: {retained?.SerializedCustomStatus}; "
            + $"failure: {retained?.FailureDetails}.");
    }

    internal static async Task<ExecutionStatus> WaitForControlStatus(
        DurableTaskClient client,
        string instanceId,
        Func<ExecutionStatus, bool> predicate,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var instance = await client.GetInstanceAsync(
                instanceId,
                getInputsAndOutputs: true,
                cancellationToken);
            var status = instance?.ReadCustomStatusAs<ExecutionStatus>();
            if (status is not null && predicate(status))
            {
                return status;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
        var retained = await client.GetInstanceAsync(
            instanceId,
            getInputsAndOutputs: true,
            cancellationToken);
        throw new InvalidOperationException(
            $"Durable Task instance '{instanceId}' did not expose the expected canonical control status. "
            + $"Runtime status: {retained?.RuntimeStatus}; custom status: {retained?.SerializedCustomStatus}; "
            + $"failure: {retained?.FailureDetails}.");
    }

    static Task<DurableTaskSequentialProcessResult> Run(
        CompiledProcessPlan plan,
        DurableTaskSequentialProcessStart start,
        Func<DurableTaskProcessHostOperation, Task<ProcessOperationResult>> executeOperation) =>
        DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            executeOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1));

    static Task<DurableTaskSequentialProcessResult> RunDurableRequest(
        CompiledProcessPlan plan,
        DurableTaskSequentialProcessStart start,
        DurableRequestBinding binding,
        Func<DurableOperationInvocation, DurableTaskDurableOperationAttemptResult> execute,
        Func<DurableOperationState, DurableTaskDurableOperationReconciliationResult>? reconcile = null) =>
        DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            new DurableRequestBindingCatalog([binding]),
            UnexpectedOperation,
            invocation => Task.FromResult(execute(invocation)),
            UnexpectedChildProcess,
            operation => Task.FromResult((reconcile ?? (static state =>
                throw new InvalidOperationException("Unexpected durable Request reconciliation.")))(operation)),
            UnexpectedInteraction,
            (delay, cancellationToken) => Task.CompletedTask,
            () => StartedAtUtc);

    static Task<DurableTaskSequentialProcessResult> RunBoundRequests(
        CompiledProcessPlan plan,
        DurableTaskSequentialProcessStart start,
        DurableRequestBinding binding,
        Func<DurableOperationInvocation, Task<DurableTaskDurableOperationAttemptResult>> execute) =>
        DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            new DurableRequestBindingCatalog([binding]),
            UnexpectedOperation,
            execute,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1));

    static Task<DurableTaskSequentialProcessResult> RunChildRequest(
        CompiledProcessPlan plan,
        DurableTaskSequentialProcessStart start,
        DurableRequestBinding binding,
        Func<DurableOperationInvocation, Task<DurableTaskDurableOperationAttemptResult>> execute) =>
        DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            new DurableRequestBindingCatalog([binding]),
            UnexpectedOperation,
            UnexpectedDurableOperation,
            execute,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc.AddMinutes(1));

    static Task TestDurableTimer(TimeSpan delay, CancellationToken cancellationToken) =>
        delay == TimeSpan.Zero
            ? Task.CompletedTask
            : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    static void AssertProjected(OperationContext? context, InteractionAuthorityScope expected)
    {
        Assert.NotNull(context);
        Assert.True(context!.TryGetItem<InteractionAuthorityScope>(RecordingAuthorityProjector.ItemKey, out var actual));
        Assert.Equal(expected, actual);
    }

    static DurableRequestBinding Binding(
        CompiledProcessPlan plan,
        ReplyContractReference reply,
        int maxAttempts = 2,
        DurableOperationIdempotencyEvidence idempotencyEvidence =
            DurableOperationIdempotencyEvidence.TargetDeduplication)
    {
        var request = Assert.IsType<RequestProcessNode>(plan.GetNode(new("request"))).Contract;
        return new(
            request,
            [new(new("accepted"), reply)],
            maxAttempts,
            TimeSpan.FromMinutes(5),
            timeoutAfter: null,
            idempotencyEvidence,
            reconciliationTarget: new(
                DefinitionReference("process/reconcile", '7'),
                new("node/reconcile")),
            escalationTarget: new(
                DefinitionReference("process/escalate", '8'),
                new("node/escalate")));
    }

    static DurableRequestBinding BindingWithRequest(
        DurableRequestBinding binding,
        RequestContractReference request) => new(
        request,
        binding.Replies,
        binding.MaxAttempts,
        binding.ClaimLease,
        binding.TimeoutAfter,
        binding.IdempotencyEvidence,
        binding.TerminalFailureOutcome,
        binding.ReconciliationTarget,
        binding.EscalationTarget);

    static Task<ProcessOperationResult> UnexpectedOperation(DurableTaskProcessHostOperation operation) =>
        throw new InvalidOperationException($"Unexpected host operation '{operation.Kind}'.");

    static Task<DurableTaskDurableOperationAttemptResult> UnexpectedDurableOperation(
        DurableOperationInvocation invocation) =>
        throw new InvalidOperationException(
            $"Unexpected durable operation '{invocation.Request.Context.EmissionId.Value}'.");

    static Task<DurableTaskDurableOperationAttemptResult> UnexpectedChildProcess(
        DurableOperationInvocation invocation) =>
        throw new InvalidOperationException(
            $"Unexpected child Process '{invocation.Request.Context.EmissionId.Value}'.");

    static Task<DurableTaskDurableOperationReconciliationResult> UnexpectedReconciliation(
        DurableOperationState operation) =>
        throw new InvalidOperationException($"Unexpected reconciliation '{operation.OperationId.Value}'.");

    static Task<ProcessActivationInput> UnexpectedInteraction() =>
        throw new InvalidOperationException("Unexpected Process interaction wait.");

    static async Task<(
        DurableOperationInvocation Invocation,
        DurableOperationState Reconciliation)> DurableRequestActivityInputs(
        string definitionId,
        string startIdentity,
        string instanceId)
    {
        var (plan, replyContract) = CompileRequestPlan(definitionId);
        var binding = Binding(plan, replyContract);
        var start = Start(plan, startIdentity, instanceId);
        DurableOperationInvocation? invocation = null;
        _ = await RunDurableRequest(
            plan,
            start,
            binding,
            current =>
            {
                invocation = current;
                return new(
                    new DurableOperationOutcomeObservation(
                        new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                    deadlineElapsed: false);
            });

        DurableOperationState? reconciliation = null;
        _ = await RunDurableRequest(
            plan,
            start,
            binding,
            _ => new(
                new DurableOperationFailureObservation(new(
                    DurableOperationFailurePhase.InCall,
                    DurableOperationEffectEvidence.Ambiguous,
                    DurableOperationFailureDisposition.Retryable,
                    "tests.activity-input")),
                deadlineElapsed: false),
            current =>
            {
                reconciliation = current;
                return new(
                    new DurableOperationReconciledOutcome(
                        new RequestResultOutcome(new("accepted"), StringValue("accepted"))),
                    deadlineElapsed: false);
            });

        return (
            Assert.IsType<DurableOperationInvocation>(invocation),
            Assert.IsType<DurableOperationState>(reconciliation));
    }

    static (CompiledProcessPlan Plan, ReplyContractReference Reply) CompileRequestPlan(
        string definitionId,
        ExecutionDefinitionReference? transition = null)
    {
        var requestDocument = InteractionDocument(
            $"interaction/request/{definitionId}",
            new RequestContractDefinition(
                new(StringContract, new("request/v1")),
                new RequestResponseObligation(
                    [new RequestResultDefinition(new("accepted"), new(StringContract, new("accepted/v1")))],
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestResultDisposition.Observe,
                    RequestResultDisposition.Reject,
                    RequestResultDisposition.ReusePriorDisposition,
                    RequestRetrySemantics.StableIdentity,
                    RequestResolutionSemantics.Reconcile,
                    RequestResolutionSemantics.Escalate,
                    TimeSpan.FromDays(30))));
        RequestContractReference requestContract = new(Reference(requestDocument));
        var replyDocument = InteractionDocument(
            $"interaction/reply/{definitionId}",
            new ReplyContractDefinition(requestContract, new("accepted")));
        ReplyContractReference replyContract = new(Reference(replyDocument));
        ImmutableArray<ProcessNode> nodes = transition is null
            ? [
                RequestNode(requestContract),
                new ReturnProcessNode(new("return"), Expr.BoundValue(new("request.accepted")))
            ]
            : [
                new InvokeTransitionProcessNode(
                    new("transition"),
                    transition,
                    Expr.Const("subject/restart"),
                    Expr.BoundValue(ProcessBindingIds.Input),
                    new(Edge("edge/transition-request", "request"))),
                RequestNode(requestContract),
                new ReturnProcessNode(new("return"), Expr.BoundValue(new("request.accepted")))
            ];
        ImmutableArray<ProcessDefinitionLink> definitions = transition is null
            ? []
            : [new(transition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract)];
        return (
            Compile(
                Definition(transition is null ? "request" : "transition", nodes),
                Catalog(requestDocument, replyDocument),
                definitions,
                definitionId),
            replyContract);
    }

    static RequestProcessNode RequestNode(RequestContractReference requestContract) => new(
        new("request"),
        requestContract,
        Expr.BoundValue(ProcessBindingIds.Input),
        [new(
            new("outcome/accepted"),
            new("accepted"),
            new(
                Edge("edge/accepted-return", "return"),
                new(new("request.accepted"), StringContract)))]);

    static ForkRequestFixture CompileForkRequestPlan()
    {
        var interactions = RequestContracts("fork", "accepted");
        var plan = Compile(
            Definition(
                "fork",
                [
                    new ForkProcessNode(
                        new("fork"),
                        [
                            new(new("branch/a"), Edge("edge/fork-a", "request/a")),
                            new(new("branch/b"), Edge("edge/fork-b", "request/b"))
                        ],
                        new("join")),
                    ForkRequest("request/a", interactions.Request, "edge/request-a-join"),
                    ForkRequest("request/b", interactions.Request, "edge/request-b-join"),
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
                        Edge("edge/join-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("joined"))
                ]),
            interactions.Catalog,
            definitionId: "process/durable-task-fork-join");
        return new(plan, interactions.Binding);
    }

    static CompiledProcessPlan CompileRecurrencePlan() => Compile(
        Definition(
            "repeat",
            [
                new RepeatAcrossActivationProcessNode(
                    new("repeat"),
                    Expr.Const(true),
                    Expr.Const("unchanged"),
                    StringContract,
                    new(maximumOccurrences: 2, maximumUnchangedProgressOccurrences: 1),
                    Edge("edge/repeat", "repeat"),
                    Edge("edge/completed", "completed"),
                    Edge("edge/exhausted", "exhausted"),
                    Edge("edge/stalled", "stalled")),
                new ReturnProcessNode(new("completed"), Expr.Const("completed")),
                new ReturnProcessNode(new("exhausted"), Expr.Const("exhausted")),
                new FailProcessNode(new("stalled"), Expr.Const("stalled"))
            ]),
        definitionId: "process/durable-task-recurrence");

    static CompiledProcessPlan CompileStatefulRecurrencePlan()
    {
        var stateBinding = new ProcessOutputBinding(new("repeat.state"), StringContract);
        var state = Expr.BoundValue(stateBinding.Binding);
        var nextState = new ConditionalExpr(
            Expr.Eq(state, Expr.Const("state/0")),
            Expr.Const("state/1"),
            Expr.Const("state/2"),
            StringContract.Type);
        return Compile(
            Definition(
                "repeat",
                [
                    new RepeatAcrossActivationProcessNode(
                        new("repeat"),
                        Expr.Eq(nextState, Expr.Const("state/1")),
                        nextState,
                        StringContract,
                        new(maximumOccurrences: 3, maximumUnchangedProgressOccurrences: 1),
                        Edge("edge/repeat-body", "body-cut"),
                        Edge("edge/completed-return", "return"),
                        Edge("edge/exhausted-return", "return"),
                        Edge("edge/stalled-return", "return"),
                        initialState: Expr.Const("state/0"),
                        nextState: nextState,
                        stateContract: StringContract,
                        stateOutput: stateBinding),
                    new DurableCutProcessNode(
                        new("body-cut"),
                        Edge("edge/body-cut-repeat", "repeat")),
                    new ReturnProcessNode(new("return"), state)
                ]),
            definitionId: "process/durable-task-stateful-recurrence");
    }

    static CompiledProcessPlan CompileControlRolloverPlan(
        DateTimeOffset dueAtUtc,
        string definitionId)
    {
        var stateBinding = new ProcessOutputBinding(new("repeat.state"), StringContract);
        var state = Expr.BoundValue(stateBinding.Binding);
        var nextState = new ConditionalExpr(
            Expr.Eq(state, Expr.Const("state/0")),
            Expr.Const("state/1"),
            Expr.Const("state/2"),
            StringContract.Type);
        return Compile(
            Definition(
                "repeat",
                [
                    new RepeatAcrossActivationProcessNode(
                        new("repeat"),
                        Expr.Eq(nextState, Expr.Const("state/1")),
                        nextState,
                        StringContract,
                        new(maximumOccurrences: 3, maximumUnchangedProgressOccurrences: 1),
                        Edge("edge/repeat-body", "body-cut"),
                        Edge("edge/completed-return", "return"),
                        Edge("edge/exhausted-return", "return"),
                        Edge("edge/stalled-return", "return"),
                        initialState: Expr.Const("state/0"),
                        nextState: nextState,
                        stateContract: StringContract,
                        stateOutput: stateBinding),
                    new DurableCutProcessNode(
                        new("body-cut"),
                        Edge("edge/body-cut-timer", "timer")),
                    new TimerProcessNode(
                        new("timer"),
                        Expr.Const(ObservationValue.FromDateTimeOffset(dueAtUtc)),
                        Edge("edge/timer-repeat", "repeat")),
                    new ReturnProcessNode(new("return"), state)
                ]),
            definitionId: definitionId);
    }

    static CompiledProcessPlan CompileTimerPlan(DateTimeOffset dueAtUtc, string definitionId) => Compile(
        Definition(
            "timer",
            [
                new TimerProcessNode(
                    new("timer"),
                    Expr.Const(ObservationValue.FromDateTimeOffset(dueAtUtc)),
                    Edge("edge/timer-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]),
        definitionId: definitionId);

    static CompiledProcessPlan CompileInputTimerPlan(
        string definitionId = "process/durable-task-scheduler-timer",
        ProcessRecoveryPolicy recoveryPolicy = ProcessRecoveryPolicy.ContinueAttempt) => Compile(
        Definition(
            InstantContract,
            "timer",
            [
                new TimerProcessNode(
                    new("timer"),
                    Expr.BoundValue(ProcessBindingIds.Input),
                    Edge("edge/timer-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ],
            recoveryPolicy),
        definitionId: definitionId);

    static CompiledProcessPlan CompileForkTimerPlan(
        DateTimeOffset firstDueAtUtc,
        DateTimeOffset secondDueAtUtc) => Compile(
        Definition(
            "fork",
            [
                new ForkProcessNode(
                    new("fork"),
                    [
                        new(new("branch/a"), Edge("edge/fork-a", "timer/a")),
                        new(new("branch/b"), Edge("edge/fork-b", "cut/b"))
                    ],
                    new("join")),
                new TimerProcessNode(
                    new("timer/a"),
                    Expr.Const(ObservationValue.FromDateTimeOffset(firstDueAtUtc)),
                    Edge("edge/timer-a-join", "join")),
                new DurableCutProcessNode(
                    new("cut/b"),
                    Edge("edge/cut-b-timer", "timer/b")),
                new TimerProcessNode(
                    new("timer/b"),
                    Expr.Const(ObservationValue.FromDateTimeOffset(secondDueAtUtc)),
                    Edge("edge/timer-b-join", "join")),
                new JoinProcessNode(
                    new("join"),
                    new("fork"),
                    new(
                        ProcessJoinMode.Any,
                        requiredCount: 0,
                        ProcessJoinFailurePolicy.FailFast,
                        ProcessJoinCancellationPolicy.CancelRemaining,
                        ProcessJoinCompletionOrder.Unobservable,
                        ProcessJoinTieBreak.BranchIdentity),
                    Edge("edge/join-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]),
        definitionId: "process/durable-task-fork-timer");

    static AwaitMatchFixture CompileAwaitMatchPlan(
        int interactionPriority,
        int timerPriority,
        string definitionId)
    {
        var eventDocument = InteractionDocument(
            $"interaction/event/{definitionId}",
            new DomainEventContractDefinition(new(StringContract, new("await-match-event/v1"))));
        var alternateEventDocument = InteractionDocument(
            $"interaction/event/{definitionId}/alternate",
            new DomainEventContractDefinition(new(StringContract, new("await-match-event/v1"))));
        DomainEventContractReference eventContract = new(Reference(eventDocument));
        DomainEventContractReference alternateEventContract = new(Reference(alternateEventDocument));
        var plan = Compile(
            Definition(
                InstantContract,
                "await",
                [
                    new AwaitMatchProcessNode(
                        new("await"),
                        ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                        [
                            new ProcessAwaitInteractionClause(
                                new("clause/interaction"),
                                eventContract,
                                new(new("await.interaction"), StringContract),
                                requestObligation: null,
                                guard: null,
                                interactionPriority,
                                new(Edge("edge/interaction-return", "return/interaction"))),
                            new ProcessAwaitTimerClause(
                                new("clause/timer"),
                                Expr.BoundValue(ProcessBindingIds.Input),
                                timerPriority,
                                new(Edge("edge/timer-return", "return/timer")))
                        ],
                        ProcessAwaitInputDisposition.Observe,
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.ReusePriorDisposition,
                        ProcessAwaitMissingTargetDisposition.DeadLetter,
                        TimeSpan.FromDays(1)),
                    new ReturnProcessNode(new("return/interaction"), Expr.Const("interaction")),
                    new ReturnProcessNode(new("return/timer"), Expr.Const("timer"))
                ]),
            Catalog(eventDocument, alternateEventDocument),
            definitionId: definitionId);
        return new(plan, eventContract, alternateEventContract);
    }

    static SignalFixture CompileSignalFixture(string definitionId, bool receiveTwice = true)
    {
        var signalDocument = InteractionDocument(
            $"interaction/signal/{definitionId}",
            new SignalContractDefinition(new(StringContract, new("signal-payload/v1"))));
        SignalContractReference signalContract = new(Reference(signalDocument));
        var contracts = Catalog(signalDocument);
        var sender = Compile(
            Definition(
                "signal",
                [
                    new SendSignalProcessNode(
                        new("signal"),
                        signalContract,
                        Expr.Const("route/process"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        Edge("edge/signal-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("sent"))
                ]),
            contracts,
            definitionId: $"{definitionId}/sender");
        ImmutableArray<ProcessNode> receiverNodes = receiveTwice
            ? [
                AwaitSignal("await/one", "one", "cut"),
                new DurableCutProcessNode(new("cut"), Edge("edge/cut-await-two", "await/two")),
                AwaitSignal("await/two", "two", "return"),
                new ReturnProcessNode(new("return"), Expr.Const("received"))
            ]
            : [
                AwaitSignal("await/one", "one", "return"),
                new ReturnProcessNode(new("return"), Expr.Const("received"))
            ];
        var receiver = Compile(
            Definition(
                "await/one",
                receiverNodes),
            contracts,
            definitionId: $"{definitionId}/receiver");
        return new(sender, receiver, signalContract);

        AwaitMatchProcessNode AwaitSignal(string node, string suffix, string next) => new(
            new(node),
            ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
            [new ProcessAwaitInteractionClause(
                new($"clause/{suffix}"),
                signalContract,
                new(new($"signal.{suffix}"), StringContract),
                requestObligation: null,
                guard: null,
                priority: 0,
                new(Edge($"edge/{node}-{next}", next)))],
            ProcessAwaitInputDisposition.Reject,
            ProcessAwaitInputDisposition.Reject,
            ProcessAwaitInputDisposition.ReusePriorDisposition,
            ProcessAwaitMissingTargetDisposition.Observe,
            TimeSpan.FromDays(1));
    }

    static SelfSignalFixture CompileSelfSignalFixture(string definitionId)
    {
        var signalDocument = InteractionDocument(
            $"interaction/signal/{definitionId}",
            new SignalContractDefinition(new(StringContract, new("self-signal-payload/v1"))));
        SignalContractReference signalContract = new(Reference(signalDocument));
        var plan = Compile(
            Definition(
                "fork",
                [
                    new ForkProcessNode(
                        new("fork"),
                        [
                            new(new("branch/wait"), Edge("edge/fork-wait", "await")),
                            new(new("branch/signal"), Edge("edge/fork-signal", "cut/signal"))
                        ],
                        new("join")),
                    new AwaitMatchProcessNode(
                        new("await"),
                        ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                        [new ProcessAwaitInteractionClause(
                            new("clause/signal"),
                            signalContract,
                            new(new("signal.input"), StringContract),
                            requestObligation: null,
                            guard: null,
                            priority: 0,
                            new(Edge("edge/await-join", "join")))],
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.ReusePriorDisposition,
                        ProcessAwaitMissingTargetDisposition.Observe,
                        TimeSpan.FromDays(1)),
                    new DurableCutProcessNode(
                        new("cut/signal"),
                        Edge("edge/cut-signal", "signal")),
                    new SendSignalProcessNode(
                        new("signal"),
                        signalContract,
                        Expr.Const("route/self"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        Edge("edge/signal-join", "join")),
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
                        Edge("edge/join-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("self-signalled"))
                ]),
            Catalog(signalDocument),
            definitionId: definitionId);
        return new(plan, signalContract);
    }

    static CompiledProcessPlan CompileDomainEventPlan(
        string definitionId,
        out DomainEventContractReference eventContract)
    {
        var eventDocument = InteractionDocument(
            $"interaction/event/{definitionId}",
            new DomainEventContractDefinition(new(StringContract, new("domain-event/v1"))));
        eventContract = new(Reference(eventDocument));
        return Compile(
            Definition(
                "emit",
                [
                    new EmitEventProcessNode(
                        new("emit"),
                        eventContract,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        Edge("edge/emit-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("published"))
                ]),
            Catalog(eventDocument),
            definitionId: definitionId);
    }

    static CompiledProcessPlan CompileAwaitMatchTimerPlan(DateTimeOffset dueAtUtc) => Compile(
        Definition(
            "await",
            [
                new AwaitMatchProcessNode(
                    new("await"),
                    ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                    [
                        new ProcessAwaitTimerClause(
                            new("clause/low"),
                            Expr.Const(ObservationValue.FromDateTimeOffset(dueAtUtc)),
                            0,
                            new(Edge("edge/low-return", "return/low"))),
                        new ProcessAwaitTimerClause(
                            new("clause/high"),
                            Expr.Const(ObservationValue.FromDateTimeOffset(dueAtUtc)),
                            10,
                            new(Edge("edge/high-return", "return/high")))
                    ],
                    ProcessAwaitInputDisposition.Observe,
                    ProcessAwaitInputDisposition.Reject,
                    ProcessAwaitInputDisposition.ReusePriorDisposition,
                    ProcessAwaitMissingTargetDisposition.DeadLetter,
                    TimeSpan.FromDays(1)),
                new ReturnProcessNode(new("return/low"), Expr.Const("low")),
                new ReturnProcessNode(new("return/high"), Expr.Const("high"))
            ]),
        definitionId: "process/durable-task-await-match-timers");

    static RequestProcessNode ForkRequest(
        string id,
        RequestContractReference request,
        string edge) => new(
        new(id),
        request,
        Expr.BoundValue(ProcessBindingIds.Input),
        [new(
            new($"outcome/{id}"),
            new("accepted"),
            new(Edge(edge, "join")))]);

    static ChildProcessFixture CompileChildParentPlan(
        ProcessRecoveryPolicy recoveryPolicy = ProcessRecoveryPolicy.ContinueAttempt)
    {
        var child = Compile(
            Definition("return", [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: "process/durable-task-child");
        var interactions = RequestContracts(
            "child",
            "completed",
            "failed",
            "cancelled",
            "terminated");
        var parent = Compile(
            Definition(
                "child",
                [
                    new InvokeProcessProcessNode(
                        new("child"),
                        child.DefinitionReference,
                        interactions.Request,
                        ChildOutcomeMapping,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        ProcessChildPurpose.Work,
                        ProcessChildCancellationPolicy.Propagate,
                        ChildOutcomes()),
                    new ReturnProcessNode(new("completed"), Expr.Const("parent-completed")),
                    new FailProcessNode(new("failed"), Expr.Const("child-failed")),
                    new FailProcessNode(new("cancelled"), Expr.Const("child-cancelled")),
                    new FailProcessNode(new("terminated"), Expr.Const("child-terminated"))
                ],
                recoveryPolicy),
            interactions.Catalog,
            [child.DefinitionLink],
            "process/durable-task-child-parent");
        return new(parent, child, interactions.Binding);
    }

    static ChildProcessFixture CompileFailingChildParentPlan()
    {
        var relation = DefinitionReference("relation/durable-task-failing-child", '6');
        var child = Compile(
            Definition(
                "relation",
                [
                    new EvaluateRelationProcessNode(
                        new("relation"),
                        relation,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/relation-return", "return"))),
                    new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))
                ]),
            definitions: [new(relation, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)],
            definitionId: "process/durable-task-failing-child");
        var interactions = JoinedChildRequestContracts("failing-child");
        var parent = Compile(
            Definition(
                "child",
                [
                    new InvokeProcessProcessNode(
                        new("child"),
                        child.DefinitionReference,
                        interactions.Request,
                        ChildOutcomeMapping,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        ProcessChildPurpose.Work,
                        ProcessChildCancellationPolicy.Propagate,
                        ChildOutcomes()),
                    new ReturnProcessNode(new("completed"), Expr.Const("unexpected-child-completion")),
                    new ReturnProcessNode(new("failed"), Expr.Const("parent-observed-child-failure")),
                    new ReturnProcessNode(new("cancelled"), Expr.Const("unexpected-child-cancellation")),
                    new ReturnProcessNode(new("terminated"), Expr.Const("unexpected-child-termination"))
                ]),
            interactions.Catalog,
            [new(
                child.DefinitionReference,
                ProcessDefinitionLinkKind.Process,
                child.Definition.Input,
                child.Definition.Result,
                [],
                child.Definition.RecoveryPolicy)],
            "process/durable-task-failing-child-parent");
        return new(parent, child, interactions.Binding);
    }

    static ChildProcessFixture CompileRestartableTimerChildParentPlan()
    {
        var child = CompileInputTimerPlan(
            "process/durable-task-scheduler-restart-timer-child",
            ProcessRecoveryPolicy.ContinueAttempt);
        var interactions = RequestContracts(
            "scheduler-restart-timer-child",
            InstantContract,
            "completed",
            "failed",
            "cancelled",
            "terminated");
        var parent = Compile(
            Definition(
                InstantContract,
                "child",
                [
                    new InvokeProcessProcessNode(
                        new("child"),
                        child.DefinitionReference,
                        interactions.Request,
                        ChildOutcomeMapping,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        ProcessChildPurpose.Work,
                        ProcessChildCancellationPolicy.Propagate,
                        ChildOutcomes()),
                    new ReturnProcessNode(new("completed"), Expr.Const("parent-completed")),
                    new FailProcessNode(new("failed"), Expr.Const("child-failed")),
                    new FailProcessNode(new("cancelled"), Expr.Const("child-cancelled")),
                    new FailProcessNode(new("terminated"), Expr.Const("child-terminated"))
                ],
                ProcessRecoveryPolicy.RestartAttempt),
            interactions.Catalog,
            [new(
                child.DefinitionReference,
                ProcessDefinitionLinkKind.Process,
                child.Definition.Input,
                child.Definition.Result,
                [],
                child.Definition.RecoveryPolicy)],
            "process/durable-task-scheduler-restart-child-parent");
        return new(parent, child, interactions.Binding);
    }

    static ChildProcessFixture CompileForkChildPlan(ProcessChildCancellationPolicy cancellation)
    {
        var child = Compile(
            Definition("return", [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: $"process/durable-task-fork-child-{cancellation.ToString().ToLowerInvariant()}");
        var interactions = RequestContracts(
            $"fork-child-{cancellation.ToString().ToLowerInvariant()}",
            "completed",
            "failed",
            "cancelled",
            "terminated");
        var childLink = new ProcessDefinitionLink(
            child.DefinitionReference,
            ProcessDefinitionLinkKind.Process,
            child.Definition.Input,
            child.Definition.Result,
            [],
            child.Definition.RecoveryPolicy);
        var parent = Compile(
            Definition(
                "fork",
                [
                    new ForkProcessNode(
                        new("fork"),
                        [
                            new(new("branch/a"), Edge("edge/fork-a", "child/a")),
                            new(new("branch/b"), Edge("edge/fork-b", "child/b"))
                        ],
                        new("join")),
                    ForkChild("child/a"),
                    ForkChild("child/b"),
                    new JoinProcessNode(
                        new("join"),
                        new("fork"),
                        new(
                            ProcessJoinMode.Any,
                            requiredCount: 0,
                            ProcessJoinFailurePolicy.FailFast,
                            ProcessJoinCancellationPolicy.CancelRemaining,
                            ProcessJoinCompletionOrder.Unobservable,
                            ProcessJoinTieBreak.BranchIdentity),
                        Edge("edge/join-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("joined"))
                ]),
            interactions.Catalog,
            [childLink],
            $"process/durable-task-fork-child-parent-{cancellation.ToString().ToLowerInvariant()}");
        return new(parent, child, interactions.Binding);

        InvokeProcessProcessNode ForkChild(string id) => new(
            new(id),
            child.DefinitionReference,
            interactions.Request,
            ChildOutcomeMapping,
            Expr.BoundValue(ProcessBindingIds.Input),
            ProcessChildPurpose.Work,
            cancellation,
            [
                new(new($"outcome/{id}/completed"), ChildOutcomeMapping.Completed, new(Edge($"edge/{id}/join", "join"))),
                new(new($"outcome/{id}/failed"), ChildOutcomeMapping.Failed, new(Edge($"edge/{id}/failed", "join"))),
                new(new($"outcome/{id}/cancelled"), ChildOutcomeMapping.Cancelled, new(Edge($"edge/{id}/cancelled", "join"))),
                new(new($"outcome/{id}/terminated"), ChildOutcomeMapping.Terminated, new(Edge($"edge/{id}/terminated", "join")))
            ]);
    }

    static SchedulerForkChildFixture CompileSchedulerForkChildPlan()
    {
        var fastChild = Compile(
            Definition("return", [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: "process/durable-task-scheduler-fast-child");
        var slowChild = CompileTimerPlan(DateTimeOffset.UtcNow.AddMinutes(2), "process/durable-task-scheduler-slow-child");
        var interactions = RequestContracts(
            "scheduler-fork-child",
            "completed",
            "failed",
            "cancelled",
            "terminated");
        var parent = Compile(
            Definition(
                "fork",
                [
                    new ForkProcessNode(
                        new("fork"),
                        [
                            new(new("branch/fast"), Edge("edge/fork-fast", "child/fast")),
                            new(new("branch/slow"), Edge("edge/fork-slow", "child/slow"))
                        ],
                        new("join")),
                    Child("child/fast", fastChild.DefinitionReference),
                    Child("child/slow", slowChild.DefinitionReference),
                    new JoinProcessNode(
                        new("join"),
                        new("fork"),
                        new(
                            ProcessJoinMode.Any,
                            requiredCount: 0,
                            ProcessJoinFailurePolicy.FailFast,
                            ProcessJoinCancellationPolicy.CancelRemaining,
                            ProcessJoinCompletionOrder.Unobservable,
                            ProcessJoinTieBreak.BranchIdentity),
                        Edge("edge/join-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.Const("joined"))
                ]),
            interactions.Catalog,
            [Link(fastChild), Link(slowChild)],
            "process/durable-task-scheduler-fork-child-parent");
        return new(parent, fastChild, slowChild, interactions.Binding);

        InvokeProcessProcessNode Child(string id, ExecutionDefinitionReference definition) => new(
            new(id),
            definition,
            interactions.Request,
            ChildOutcomeMapping,
            Expr.BoundValue(ProcessBindingIds.Input),
            ProcessChildPurpose.Work,
            ProcessChildCancellationPolicy.Propagate,
            [
                new(new($"outcome/{id}/completed"), ChildOutcomeMapping.Completed, new(Edge($"edge/{id}/completed", "join"))),
                new(new($"outcome/{id}/failed"), ChildOutcomeMapping.Failed, new(Edge($"edge/{id}/failed", "join"))),
                new(new($"outcome/{id}/cancelled"), ChildOutcomeMapping.Cancelled, new(Edge($"edge/{id}/cancelled", "join"))),
                new(new($"outcome/{id}/terminated"), ChildOutcomeMapping.Terminated, new(Edge($"edge/{id}/terminated", "join")))
            ]);

        static ProcessDefinitionLink Link(CompiledProcessPlan child) => child.DefinitionLink;
    }

    static ChildProcessFixture CompilePartitionParentPlan()
    {
        var child = Compile(
            Definition("return", [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]),
            definitionId: "process/durable-task-partition-child");
        var interactions = RequestContracts(
            "partition-child",
            "completed",
            "failed",
            "cancelled",
            "terminated");
        ValueBindingId partitionBinding = new("partition.item");
        var parent = Compile(
            Definition(
                StringCollectionContract,
                "partitions",
                [
                    new ForEachPartitionProcessNode(
                        new("partitions"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(partitionBinding, StringContract),
                        Expr.BoundValue(partitionBinding),
                        child.DefinitionReference,
                        interactions.Request,
                        ChildOutcomeMapping,
                        Expr.BoundValue(partitionBinding),
                        new(
                            maximumItems: 3,
                            maximumStartsPerActivation: 2,
                            maximumParallelism: 2),
                        ProcessPartitionFailurePolicy.FailFast,
                        capacityIdentity: null,
                        capacityDomains: [],
                        ProcessChildCancellationPolicy.Propagate,
                        Edge("edge/partitions-completed", "completed"),
                        Edge("edge/partitions-failed", "failed")),
                    new ReturnProcessNode(new("completed"), Expr.Const("partitions-completed")),
                    new FailProcessNode(new("failed"), Expr.Const("partitions-failed"))
                ]),
            interactions.Catalog,
            [new(
                child.DefinitionReference,
                ProcessDefinitionLinkKind.Process,
                child.Definition.Input,
                child.Definition.Result,
                [],
                child.Definition.RecoveryPolicy)],
            "process/durable-task-partition-parent");
        return new(parent, child, interactions.Binding);
    }

    static ImmutableArray<ProcessRequestOutcomeBranch> ChildOutcomes() =>
    [
        ChildOutcome("completed"),
        ChildOutcome("failed"),
        ChildOutcome("cancelled"),
        ChildOutcome("terminated")
    ];

    static ProcessRequestOutcomeBranch ChildOutcome(string outcome) => new(
        new($"outcome/{outcome}"),
        new(outcome),
        new(Edge($"edge/{outcome}", outcome)));

    static RequestContractFixture RequestContracts(string name, params string[] outcomes) =>
        RequestContracts(name, StringContract, outcomes);

    static RequestContractFixture RequestContracts(
        string name,
        ValueContract payloadContract,
        params string[] outcomes) => RequestContracts(
        name,
        payloadContract,
        outcomes,
        static _ => StringContract);

    static RequestContractFixture JoinedChildRequestContracts(string name) => RequestContracts(
        name,
        StringContract,
        ["completed", "failed", "cancelled", "terminated"],
        outcome => outcome switch
        {
            "completed" => StringContract,
            "failed" => ProcessChildFailureContract(),
            "cancelled" or "terminated" => ExecutionTerminalOutcomeKindContract(),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown child outcome.")
        });

    static RequestContractFixture RequestContracts(
        string name,
        ValueContract payloadContract,
        IReadOnlyList<string> outcomes,
        Func<string, ValueContract> outcomeContract)
    {
        var requestDocument = InteractionDocument(
            $"interaction/request/durable-task-{name}",
            new RequestContractDefinition(
                new(payloadContract, new("request/v1")),
                new RequestResponseObligation(
                    [.. outcomes.Select(outcome => outcome is "failed" or "cancelled" or "terminated"
                        ? (RequestTerminalOutcomeDefinition)new RequestFailureDefinition(
                            new(outcome),
                            new(outcomeContract(outcome), new($"{outcome}/v1")))
                        : new RequestResultDefinition(
                            new(outcome),
                            new(outcomeContract(outcome), new($"{outcome}/v1"))))],
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestResultDisposition.Observe,
                    RequestResultDisposition.Reject,
                    RequestResultDisposition.ReusePriorDisposition,
                    RequestRetrySemantics.StableIdentity,
                    RequestResolutionSemantics.Reconcile,
                    RequestResolutionSemantics.Escalate,
                    TimeSpan.FromDays(30))));
        RequestContractReference request = new(Reference(requestDocument));
        var replyDocuments = outcomes.Select(outcome => InteractionDocument(
                $"interaction/reply/durable-task-{name}-{outcome}",
                new ReplyContractDefinition(request, new(outcome))))
            .ToArray();
        var replies = replyDocuments
            .Select(static document => new ReplyContractReference(Reference(document)))
            .ToArray();
        var catalog = Catalog([requestDocument, .. replyDocuments]);
        var binding = new DurableRequestBinding(
            request,
            [.. outcomes.Select((outcome, index) => new DurableReplyBinding(new(outcome), replies[index]))],
            maxAttempts: 2,
            claimLease: TimeSpan.FromMinutes(5),
            timeoutAfter: null,
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            reconciliationTarget: new(
                DefinitionReference($"process/reconcile/{name}", '7'),
                new("node/reconcile")),
            escalationTarget: new(
                DefinitionReference($"process/escalate/{name}", '8'),
                new("node/escalate")));
        return new(request, catalog, binding);
    }

    static ValueContract ProcessChildFailureContract() => new(
        new DefaultClrTypeRefMapper().Map(typeof(ProcessChildFailure), null));

    static ValueContract ExecutionTerminalOutcomeKindContract() => new(
        new DefaultClrTypeRefMapper().Map(typeof(ExecutionTerminalOutcomeKind), null));

    static DurableTaskDurableOperationAttemptResult CompletedChild(
        EmissionId request,
        ProcessChildRequestTarget target)
    {
        var outcome = new RequestResultOutcome(ChildOutcomeMapping.Completed, StringValue(target.ProgressIdentity ?? "done"));
        return new(
            new DurableOperationOutcomeObservation(
                outcome,
                replyOrigin: new ProcessInteractionOrigin(
                    target.Definition,
                    new("return"),
                    target.Continuation,
                    new($"activation/{request.Value}"),
                    new($"token/{request.Value}"),
                    outcome: new("return"))),
            deadlineElapsed: false);
    }

    static DurableTaskDurableOperationAttemptResult CancelledChild(
        EmissionId request,
        ProcessChildRequestTarget target)
    {
        var outcome = new RequestFailureOutcome(ChildOutcomeMapping.Cancelled, StringValue("cancelled"));
        return new(
            new DurableOperationOutcomeObservation(
                outcome,
                replyOrigin: new ProcessInteractionOrigin(
                    target.Definition,
                    new("cancelled"),
                    target.Continuation,
                    new($"activation/{request.Value}/cancelled"),
                    new($"token/{request.Value}/cancelled"),
                    outcome: new("cancelled"))),
            deadlineElapsed: false);
    }

    static DurableTaskDurableOperationAttemptResult CancelledTypedProcessChild(
        EmissionId request,
        ProcessChildRequestTarget target)
    {
        var outcome = new RequestFailureOutcome(
            target.OutcomeMapping.Cancelled,
            PortableValue.Concrete(
                ExecutionTerminalOutcomeKindContract(),
                ObservationValue.FromObject(ExecutionTerminalOutcomeKind.Cancelled)));
        return new(
            new DurableOperationOutcomeObservation(
                outcome,
                replyOrigin: new ProcessInteractionOrigin(
                    target.Definition,
                    new("cancelled"),
                    target.Continuation,
                    new($"activation/{request.Value}/cancelled"),
                    new($"token/{request.Value}/cancelled"),
                    outcome: new("cancelled"))),
            deadlineElapsed: false);
    }

    static async Task WaitUntilAsync(Func<bool> predicate)
    {
        for (var attempt = 0; attempt < 100 && !predicate(); attempt++)
        {
            await Task.Delay(10);
        }
        Assert.True(predicate(), "The expected asynchronous condition was not observed before the test deadline.");
    }

    internal static DurableTaskProcessRealizationPlan Physical(CompiledProcessPlan plan)
    {
        var result = DurableTaskProcessRealizationCompiler.CompileExecutable(plan);
        Assert.True(result.IsSuccessful, Format(result.Realization.Diagnostics));
        return Assert.IsType<DurableTaskProcessRealizationPlan>(result.Plan);
    }

    static CompiledProcessPlan Compile(
        CanonicalProcessDefinition definition,
        InteractionContractCatalog? contracts = null,
        ImmutableArray<ProcessDefinitionLink> definitions = default,
        string definitionId = "process/durable-task-sequential-tests")
    {
        var document = ProcessDefinitionDocuments.Create(
            new(definitionId),
            new("revision/1"),
            definition,
            Provenance());
        var result = ProcessStaticCompiler.Compile(
            document,
            new ProcessDefinitionValidationContext(
                definitions: definitions.IsDefault ? null : definitions,
                interactionContracts: contracts));
        Assert.True(result.IsSuccessful, Format(result.Validation.Diagnostics));
        return Assert.IsType<CompiledProcessPlan>(result.Plan);
    }

    static CanonicalProcessDefinition Definition(
        string entry,
        ImmutableArray<ProcessNode> nodes,
        ProcessRecoveryPolicy recoveryPolicy = ProcessRecoveryPolicy.ContinueAttempt) => new(
        StringContract,
        StringContract,
        new(entry),
        nodes,
        recoveryPolicy);

    static CanonicalProcessDefinition Definition(
        ValueContract input,
        string entry,
        ImmutableArray<ProcessNode> nodes,
        ProcessRecoveryPolicy recoveryPolicy = ProcessRecoveryPolicy.ContinueAttempt) => new(
        input,
        StringContract,
        new(entry),
        nodes,
        recoveryPolicy);

    internal static DurableTaskSequentialProcessStart Start(
        CompiledProcessPlan plan,
        string input,
        string instance = "process-instance/durable-task-sequential-tests") =>
        Start(plan, StringValue(input), instance);

    internal static DurableTaskSequentialProcessStart Start(
        CompiledProcessPlan plan,
        PortableValue input,
        string instance)
    {
        var continuation = new ProcessContinuationIdentity(
            new(instance),
            new("process-attempt/1"));
        var scope = new InteractionAuthorityScope("authority/tests", "tenant/cohesive");
        var context = new ProcessControlCommandContext(
            new("command/start"),
            new("idempotency/start"),
            continuation.ProcessInstanceId,
            new("test-runner", scope, "authorization/tests"),
            StartedAtUtc,
            plan.Document.Metadata.Provenance);
        var request = new ProcessStartRequest(
            ProcessStartRequest.CurrentSchemaVersion,
            plan.DefinitionReference,
            context,
            continuation,
            input);
        return new(
            new ProcessStartReceipt(request, StartedAtUtc),
            new ProcessActivationContext(
                scope,
                new("correlation/durable-task-sequential-tests"),
                new(
                    InteractionDurabilityDemand.Durable,
                    InteractionVisibilityDemand.AfterOriginCommit),
                plan.Document.Metadata.Provenance));
    }

    static DurableTaskProcessStartAdmission StartAdmission(
        DurableTaskSequentialProcessStart start,
        string commandId,
        string idempotencyKey,
        string? input = null,
        ExecutionDefinitionReference? definition = null,
        PortableValue? inputValue = null)
    {
        var request = start.Receipt.Request;
        var context = request.Context;
        var admittedRequest = new ProcessStartRequest(
            request.SchemaVersion,
            definition ?? request.Definition,
            new(
                new(commandId),
                new(idempotencyKey),
                context.ProcessInstanceId,
                context.Authorization,
                context.IssuedAtUtc,
                context.Provenance),
            request.InitialContinuation,
            inputValue ?? (input is null ? request.Input : StringValue(input)));
        return new(
            admittedRequest,
            start.ActivationContext,
            new(
                context.Authorization,
                ApiInvocationProvenance(),
                context.IssuedAtUtc,
                start.Receipt.AcceptedAtUtc,
                [ExecutionControlApiWireNames.AuthorizationRequirement(ProcessStartWireNames.Start)]));
    }

    static DurableTaskProcessControlAdmission ControlAdmission(ProcessControlCommand command,
        ExecutionDefinitionReference? expectedProcessDefinition = null) => new(
        command,
        ControlInvocation(
            DurableTaskProcessControlProtocol.GetAction(command),
            command.Context.Authorization,
            command.Context.Provenance,
            command.Context.IssuedAtUtc,
            expectedProcessDefinition));

    static ExecutionApiInvocationContext ControlInvocation(
        string action,
        DurableTaskSequentialProcessStart start,
        InteractionAuthorityScope? authorityScope = null) =>
        ControlInvocation(
            action,
            authorityScope is null
                ? start.Receipt.Request.Context.Authorization
                : new("test-runner", authorityScope, "authorization/tests"),
            start.Receipt.Request.Context.Provenance,
            DateTimeOffset.UtcNow);

    static ExecutionApiInvocationContext ControlInvocation(
        string action,
        ProcessControlAuthorizationContext authorization,
        ExecutionProvenance provenance,
        DateTimeOffset issuedAtUtc,
        ExecutionDefinitionReference? expectedProcessDefinition = null)
    {
        var observedAtUtc = DateTimeOffset.UtcNow;
        if (observedAtUtc < issuedAtUtc)
            observedAtUtc = issuedAtUtc;
        return new(
            authorization,
            provenance,
            issuedAtUtc,
            observedAtUtc,
            [ExecutionControlApiWireNames.AuthorizationRequirement(action)],
            expectedProcessDefinition: expectedProcessDefinition);
    }

    static async Task<Cohesive.Execution.ProcessStartResult> DispatchStart(
        IExecutionControlApiDispatcher dispatcher,
        ExecutionControlApiCatalog catalog,
        DurableTaskProcessStartAdmission admission,
        CancellationToken cancellationToken)
    {
        var dispatched = await dispatcher.DispatchAsync(
            OperationContext.Create(cancellationToken: cancellationToken),
            catalog.Start,
            admission.Request,
            admission.Invocation);
        return Assert.IsType<Cohesive.Execution.ProcessStartResult>(dispatched.Body);
    }

    internal static ProcessActivation Activation(
        ProcessContinuationState state,
        ProcessActivationCause cause,
        DurableTaskSequentialProcessStart start,
        DateTimeOffset? observedAtUtc = null,
        ImmutableArray<ProcessActivationInput> inputs = default) => new(
        DurableTaskSequentialProcessIdentities.Activation(state),
        cause,
        observedAtUtc ?? start.Receipt.AcceptedAtUtc,
        start.ActivationContext,
        inputs);

    static ProcessControlState ControlAfter(
        DurableTaskSequentialProcessStart start,
        CompiledProcessPlan plan,
        ProcessContinuationState before,
        ProcessActivationDecision decision)
    {
        var contracts = plan.ValidationContext.InteractionContracts;
        if (contracts is null)
        {
            var validation = InteractionContractCatalog.TryCreate([], out contracts);
            Assert.True(validation.IsValid, Format(validation.Diagnostics));
        }
        var executor = new ProcessControlReferenceExecutor(Assert.IsType<InteractionContractCatalog>(contracts));
        var initial = start.Receipt.CreateInitialState();
        var activationId = DurableTaskSequentialProcessIdentities.Activation(before);
        var begun = executor.BeginActivation(
            initial,
            new(
                new(new(initial.ProcessInstanceId, initial.CurrentAttempt.AttemptId), initial.Revision),
                activationId,
                start.Receipt.AcceptedAtUtc));
        var node = decision.Evidence.SafePointNode
            ?? (decision.Evidence.Trace.IsEmpty ? plan.Definition.Entry : decision.Evidence.Trace[^1].Node);
        return executor.ReachSafePoint(
            begun.State,
            new(
                DurableTaskSequentialProcessIdentities.SafePoint(before, activationId, node),
                new(
                    new(begun.State.ProcessInstanceId, begun.State.CurrentAttempt.AttemptId),
                    begun.State.Revision),
                activationId,
                node,
                start.Receipt.AcceptedAtUtc)).State;
    }

    static ProcessControlExpectation Expectation(ProcessControlState state) => new(
        new(state.ProcessInstanceId, state.CurrentAttempt.AttemptId),
        state.Revision);

    internal static ProcessControlExpectation Expectation(ExecutionStatus status) => new(
        new(status.ProcessInstanceId, status.CurrentAttemptId),
        status.ControlRevision);

    internal static ProcessControlCommandContext ControlContext(
        DurableTaskSequentialProcessStart start,
        string id,
        DateTimeOffset issuedAtUtc) => new(
        new(id),
        new($"idempotency/{id}"),
        start.Receipt.Request.InitialContinuation.ProcessInstanceId,
        start.Receipt.Request.Context.Authorization,
        issuedAtUtc,
        Provenance());

    static PauseProcessCommand Pause(
        DurableTaskSequentialProcessStart start,
        ProcessControlState state,
        string id,
        DateTimeOffset issuedAtUtc) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(state));

    static PauseProcessCommand Pause(
        DurableTaskSequentialProcessStart start,
        ExecutionStatus status,
        string id,
        DateTimeOffset issuedAtUtc) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(status));

    static InspectProcessCommand Inspect(
        DurableTaskSequentialProcessStart start,
        ProcessControlState state,
        string id,
        DateTimeOffset issuedAtUtc) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(state));

    static InspectProcessCommand Inspect(
        DurableTaskSequentialProcessStart start,
        ExecutionStatus status,
        string id,
        DateTimeOffset issuedAtUtc) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(status));

    static ContinueProcessCommand Continue(
        DurableTaskSequentialProcessStart start,
        ProcessControlState state,
        string id,
        DateTimeOffset issuedAtUtc,
        ProcessControlExpectation? expectation = null) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        expectation ?? Expectation(state));

    static ContinueProcessCommand Continue(
        DurableTaskSequentialProcessStart start,
        ExecutionStatus status,
        string id,
        DateTimeOffset issuedAtUtc) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(status));

    static RestartProcessAttemptCommand Restart(
        DurableTaskSequentialProcessStart start,
        ProcessControlState state,
        string id,
        DateTimeOffset issuedAtUtc,
        ProcessAttemptId replacementAttempt) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(state),
        new(
            replacementAttempt,
            ProcessAttemptCleanupRequirement.RetainEvidence,
            new("operator.restart")));

    static RestartProcessAttemptCommand Restart(
        DurableTaskSequentialProcessStart start,
        ExecutionStatus status,
        string id,
        DateTimeOffset issuedAtUtc,
        ProcessAttemptId replacementAttempt) => new(
        ProcessControlCommand.CurrentSchemaVersion,
        ControlContext(start, id, issuedAtUtc),
        Expectation(status),
        new(
            replacementAttempt,
            ProcessAttemptCleanupRequirement.RetainEvidence,
            new("operator.restart")));

    static async Task<DurableTaskSequentialProcessResult> WaitForObservationAsync(
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations,
        Func<DurableTaskSequentialProcessResult, bool> predicate)
    {
        await WaitUntilAsync(() => observations.Any(predicate));
        return observations.Last(predicate);
    }

    static async Task<(DurableTaskSequentialProcessResult Result, CancellationToken TimerCancellation)>
        RunTerminalControlAsync(bool terminate)
    {
        var plan = CompileTimerPlan(
            StartedAtUtc.AddMinutes(5),
            terminate ? "process/durable-task-control-terminate" : "process/durable-task-control-cancel");
        var start = Start(
            plan,
            "terminal-control",
            terminate ? "instance/control-terminate" : "instance/control-cancel");
        var now = StartedAtUtc;
        var controls = Channel.CreateUnbounded<ProcessControlCommand>();
        ConcurrentQueue<DurableTaskSequentialProcessResult> observations = [];
        var scheduled = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = DurableTaskSequentialProcessInterpreter.RunAsync(
            plan,
            start,
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            (delay, cancellationToken) =>
            {
                scheduled.TrySetResult(cancellationToken);
                return never.Task;
            },
            () => now,
            observations.Enqueue,
            waitForControl: () => controls.Reader.ReadAsync().AsTask());

        var timerCancellation = await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var running = await WaitForObservationAsync(
            observations,
            static result => result.Control.CurrentAttempt.Phase == ProcessControlExecutionPhase.AtSafePoint);
        now = now.AddSeconds(1);
        ProcessControlCommand command = terminate
            ? new TerminateProcessCommand(
                ProcessControlCommand.CurrentSchemaVersion,
                ControlContext(start, "control/terminate", now),
                Expectation(running.Control),
                new("operator.terminate"),
                ProcessAttemptCleanupRequirement.RetainEvidence)
            : new CancelProcessCommand(
                ProcessControlCommand.CurrentSchemaVersion,
                ControlContext(start, "control/cancel", now),
                Expectation(running.Control),
                new("operator.cancel"));
        await controls.Writer.WriteAsync(command);
        return (await execution.WaitAsync(TimeSpan.FromSeconds(5)), timerCancellation);
    }

    static ProcessEdge Edge(string id, string target) => new(new(id), new(target));

    static ExecutionDefinitionReference DefinitionReference(string id, char digit) => new(
        new(id),
        new("revision/1"),
        new(
            ExecutionDefinitionFingerprinter.Algorithm,
            ExecutionDefinitionFingerprinter.Canonicalization,
            new string(digit, 64)));

    static ExecutionDefinitionDocument InteractionDocument(
        string id,
        InteractionContractDefinition definition) =>
        InteractionContractDocuments.Create(new(id), new("revision/1"), definition, Provenance());

    static InteractionContractCatalog Catalog(params ExecutionDefinitionDocument[] documents)
    {
        var validation = InteractionContractCatalog.TryCreate(documents, out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        return Assert.IsType<InteractionContractCatalog>(catalog);
    }

    static ExecutionDefinitionReference Reference(ExecutionDefinitionDocument document) => new(
        document.Metadata.DefinitionId,
        document.Metadata.RevisionId,
        document.Metadata.Fingerprint);

    internal static InteractionEnvelopeContext IncomingContext(
        CompiledProcessPlan plan,
        ProcessContinuationIdentity continuation,
        TokenId token,
        string emission,
        EmissionId causation) => new(
        new(emission),
        new ProcessInteractionOrigin(
            plan.DefinitionReference,
            new("source/reply"),
            continuation,
            new("activation/reply-source"),
            token),
        new("correlation/durable-task-sequential-tests"),
        causation,
        new("authority/tests", "tenant/cohesive"),
        new($"idempotency/{emission}"),
        ordering: null,
        new(
            InteractionDurabilityDemand.Durable,
            InteractionVisibilityDemand.AfterOriginCommit),
        Provenance());

    internal static PortableValue StringValue(string value) =>
        PortableValue.Concrete(StringContract, ObservationValue.FromString(value));

    static PortableValue InstantValue(DateTimeOffset value) =>
        PortableValue.Concrete(InstantContract, ObservationValue.FromDateTimeOffset(value));

    static ProcessActivationInput AwaitMatchInput(
        AwaitMatchFixture fixture,
        DurableTaskSequentialProcessResult waiting,
        string emission,
        DomainEventContractReference? contract = null)
    {
        var token = Assert.Single(waiting.State.Tokens);
        var wait = Assert.Single(waiting.State.Waits, static candidate => candidate.Active);
        return AwaitMatchInput(
            fixture,
            waiting.State.Continuation,
            token.Id,
            wait.RegistrationId,
            emission,
            contract);
    }

    static ProcessActivationInput AwaitMatchInput(
        AwaitMatchFixture fixture,
        ExecutionStatus waiting,
        string emission,
        DomainEventContractReference? contract = null)
    {
        var token = Assert.Single(waiting.Runtime.Tokens).TokenId;
        var continuation = new ProcessContinuationIdentity(
            waiting.ProcessInstanceId,
            waiting.CurrentAttemptId);
        return AwaitMatchInput(
            fixture,
            continuation,
            token,
            waitRegistrationId: null,
            emission,
            contract);
    }

    static ProcessActivationInput AwaitMatchInput(
        AwaitMatchFixture fixture,
        ProcessContinuationIdentity continuation,
        TokenId token,
        ProcessWaitRegistrationId? waitRegistrationId,
        string emission,
        DomainEventContractReference? contract = null)
    {
        var target = new ProcessTokenInteractionTarget(continuation, token, waitRegistrationId);
        var envelope = new DomainEventEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(
                fixture.Plan,
                continuation,
                token,
                emission,
                new($"causation/{emission}")),
            contract ?? fixture.EventContract,
            StringValue("event"));
        return new(target, envelope);
    }

    static async Task<SignalEnvelope> EmitSignalAsync(
        CompiledProcessPlan sender,
        string senderInstance,
        InteractionTarget target)
    {
        SignalEnvelope? delivered = null;
        _ = await DurableTaskSequentialProcessInterpreter.RunAsync(
            sender,
            Start(sender, "signal", senderInstance),
            EmptyDurableRequestBindingResolver.Instance,
            UnexpectedOperation,
            UnexpectedDurableOperation,
            UnexpectedChildProcess,
            UnexpectedReconciliation,
            UnexpectedInteraction,
            TestDurableTimer,
            () => StartedAtUtc,
            resolveSignalTarget: resolution => Task.FromResult(ProcessSignalTargetResult.Resolved(target)),
            deliverSignal: signal =>
            {
                delivered = signal;
                return Task.CompletedTask;
            });
        return Assert.IsType<SignalEnvelope>(delivered);
    }

    static PortableValue CollectionValue(params string[] values) => PortableValue.Concrete(
        StringCollectionContract,
        ObservationValue.FromImmutableArray(
            [.. values.Select(ObservationValue.FromString)]));

    static ExecutionProvenance Provenance() => new(
        new("durable-task-sequential-tests", "1"),
        new("tests/execution-kernel/durable-task-sequential"),
        DocumentOrigin.Generated);

    static ExecutionProvenance ApiInvocationProvenance() => new(
        new("durable-task-sequential-tests.api", "1"),
        new("tests/execution-kernel/durable-task-sequential/start"),
        DocumentOrigin.User);

    static string Serialize<T>(T value) => DurableTaskProcessDataConverter.Create().Serialize(value)!;

    internal static string Format(IEnumerable<DocumentValidationDiagnostic> diagnostics) => string.Join(
        Environment.NewLine,
        diagnostics.Select(static diagnostic =>
            $"{diagnostic.Code} at {diagnostic.Location}: {diagnostic.Message}"));

    static string Format(IEnumerable<ProcessInterpreterRealizationDiagnostic> diagnostics) => string.Join(
        Environment.NewLine,
        diagnostics.Select(static diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    sealed class TestTaskActivityContext(string instanceId) : TaskActivityContext
    {
        public override TaskName Name => DurableTaskSequentialProcessNames.HostOperationActivity;

        public override string InstanceId { get; } = instanceId;

        public override string Version => string.Empty;
    }

    sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        readonly CancellationTokenSource started = new();
        readonly CancellationTokenSource stopping = new();
        readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted => started.Token;

        public CancellationToken ApplicationStopping => stopping.Token;

        public CancellationToken ApplicationStopped => stopped.Token;

        public void StopApplication() => stopping.Cancel();

        public void Dispose()
        {
            started.Dispose();
            stopping.Dispose();
            stopped.Dispose();
        }
    }

    static async Task<ProcessOperationResult> WaitForCancellation(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("A cancelled activity host unexpectedly continued.");
    }

    sealed class DelegateAsyncProcessHost(
        Func<OperationContext, ProcessTransitionInvocation, ValueTask<ProcessOperationResult>>? invokeTransition = null,
        Func<OperationContext, ProcessRelationEvaluation, ValueTask<ProcessOperationResult>>? evaluateRelation = null,
        Func<OperationContext, ProcessSignalTargetResolution, ValueTask<ProcessSignalTargetResult>>? resolveSignalTarget = null)
        : IAsyncProcessReferenceHost
    {
        public ValueTask<ProcessOperationResult> InvokeTransitionAsync(
            OperationContext context,
            ProcessTransitionInvocation invocation) =>
            invokeTransition?.Invoke(context, invocation)
            ?? throw new InvalidOperationException("Unexpected Transition invocation.");

        public ValueTask<ProcessOperationResult> EvaluateRelationAsync(
            OperationContext context,
            ProcessRelationEvaluation evaluation) =>
            evaluateRelation?.Invoke(context, evaluation)
            ?? throw new InvalidOperationException("Unexpected Relation/Query evaluation.");

        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(
            OperationContext context,
            ProcessSignalTargetResolution resolution) =>
            resolveSignalTarget?.Invoke(context, resolution)
            ?? throw new InvalidOperationException("Unexpected Signal-target resolution.");
    }

    static ProcessOperationResult EchoTransition(PortableValue input, bool retainReceipt)
    {
        var result = ProcessOperationResult.Completed(input);
        return retainReceipt ? result.WithReceiptReference(StringValue("private/receipt-locator")) : result;
    }

    sealed class EchoHost(bool retainReceipt = false) : IProcessReferenceHost
    {
        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            EchoTransition(invocation.Input, retainReceipt);

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            ProcessOperationResult.Completed(evaluation.Input);

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException("Unexpected Signal target resolution.");
    }

    sealed class WorkerStoppingAsyncProcessHost(IProcessReferenceHost host) : IAsyncProcessReferenceHost
    {
        readonly SynchronousProcessReferenceHostAdapter inner = new(host);
        WorkerStoppingGate? gate;

        internal WorkerStoppingGate Arm()
        {
            var armed = new WorkerStoppingGate();
            if (Interlocked.CompareExchange(ref gate, armed, null) is not null)
                throw new InvalidOperationException("A worker-stopping host gate is already armed.");
            return armed;
        }

        public ValueTask<ProcessOperationResult> InvokeTransitionAsync(
            OperationContext context,
            ProcessTransitionInvocation invocation) =>
            ExecuteAsync(context, () => inner.InvokeTransitionAsync(context, invocation));

        public ValueTask<ProcessOperationResult> EvaluateRelationAsync(
            OperationContext context,
            ProcessRelationEvaluation evaluation) =>
            ExecuteAsync(context, () => inner.EvaluateRelationAsync(context, evaluation));

        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(
            OperationContext context,
            ProcessSignalTargetResolution resolution) =>
            ExecuteAsync(context, () => inner.ResolveSignalTargetAsync(context, resolution));

        async ValueTask<TResult> ExecuteAsync<TResult>(
            OperationContext context,
            Func<ValueTask<TResult>> execute)
        {
            var claimed = Interlocked.Exchange(ref gate, null);
            if (claimed is not null)
            {
                claimed.Enter();
                try
                {
                    await claimed.WaitForWorkerCancellation(context.CancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                {
                    claimed.Cancel();
                    throw;
                }
            }
            return await execute().ConfigureAwait(false);
        }
    }

    internal sealed class WorkerStoppingDurableOperationAdapter(IDurableOperationAdapter inner)
        : IDurableOperationAdapter
    {
        readonly ConcurrentQueue<DurableOperationInvocation> invocations = [];
        WorkerStoppingGate? gate;

        public DurableOperationAdapterCapabilities Capabilities => inner.Capabilities;

        internal DurableOperationInvocation? Interrupted { get; private set; }

        internal IReadOnlyList<DurableOperationInvocation> Invocations => invocations.ToArray();

        internal WorkerStoppingGate Arm()
        {
            var armed = new WorkerStoppingGate();
            if (Interlocked.CompareExchange(ref gate, armed, null) is not null)
                throw new InvalidOperationException("A worker-stopping durable-operation gate is already armed.");
            return armed;
        }

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation)
        {
            invocations.Enqueue(invocation);
            var claimed = Interlocked.Exchange(ref gate, null);
            if (claimed is not null)
            {
                Interrupted = invocation;
                claimed.Enter();
                try
                {
                    await claimed.WaitForWorkerCancellation(context.CancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                {
                    claimed.Cancel();
                    throw;
                }
            }
            return await inner.ExecuteAsync(context, invocation).ConfigureAwait(false);
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request) => inner.ReconcileAsync(context, request);
    }

    internal sealed class WorkerStoppingGate
    {
        readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancellationCount;

        internal int CancellationCount => Volatile.Read(ref cancellationCount);

        internal void Enter() => entered.TrySetResult();

        internal Task WaitUntilEntered(CancellationToken cancellationToken) =>
            entered.Task.WaitAsync(cancellationToken);

        internal Task WaitUntilCancelled(CancellationToken cancellationToken) =>
            cancelled.Task.WaitAsync(cancellationToken);

        internal void Cancel()
        {
            Interlocked.Increment(ref cancellationCount);
            cancelled.TrySetResult();
        }

        internal Task WaitForWorkerCancellation(CancellationToken cancellationToken) =>
            never.Task.WaitAsync(cancellationToken);
    }

    sealed class CountingEchoHost : IProcessReferenceHost
    {
        readonly ConcurrentQueue<ProcessTransitionInvocation> transitions = [];
        readonly ConcurrentDictionary<string, ProcessTokenInteractionTarget> signalTargets =
            new(StringComparer.Ordinal);

        internal IReadOnlyCollection<ProcessTransitionInvocation> Transitions => transitions.ToArray();

        internal void RegisterSignalTarget(string route, ProcessTokenInteractionTarget target)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(route);
            ArgumentNullException.ThrowIfNull(target);
            signalTargets[route] = target;
        }

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation)
        {
            transitions.Enqueue(invocation);
            return ProcessOperationResult.Completed(invocation.Input);
        }

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            ProcessOperationResult.Completed(evaluation.Input);

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution)
        {
            var route = resolution.Value.Value?.GetRequiredString()
                ?? throw new InvalidOperationException("A Scheduler Signal route must be a concrete string.");
            return signalTargets.TryGetValue(route, out var target)
                ? ProcessSignalTargetResult.Resolved(target)
                : throw new InvalidOperationException($"No Scheduler Signal target is registered for '{route}'.");
        }
    }

    sealed class DomainEventPublisherResolver(IDomainEventPublisher publisher) : IDomainEventPublisherResolver
    {
        public bool TryResolve(DomainEventContractReference contract, out IDomainEventPublisher? resolved)
        {
            ArgumentNullException.ThrowIfNull(contract);
            resolved = publisher;
            return true;
        }
    }

    sealed class CountingDomainEventPublisher(DomainEventContractReference contract) : IDomainEventPublisher
    {
        readonly ConcurrentQueue<DomainEventPublicationInvocation> invocations = [];

        public DomainEventPublisherCapabilities Capabilities { get; } = new([contract]);

        internal IReadOnlyCollection<DomainEventPublicationInvocation> Invocations => invocations.ToArray();

        public ValueTask<DomainEventPublicationAcknowledgement> PublishAsync(
            OperationContext context,
            DomainEventPublicationInvocation invocation)
        {
            context.ThrowIfCancellationRequested();
            invocations.Enqueue(invocation);
            return ValueTask.FromResult(new DomainEventPublicationAcknowledgement(StringValue("published")));
        }
    }

    sealed class ContextCapturingDomainEventPublisher(DomainEventContractReference contract)
        : IDomainEventPublisher
    {
        readonly ConcurrentQueue<OperationContext> contexts = [];
        readonly ConcurrentQueue<DomainEventPublicationInvocation> invocations = [];

        public DomainEventPublisherCapabilities Capabilities { get; } = new([contract]);

        internal IReadOnlyCollection<OperationContext> Contexts => contexts.ToArray();

        internal IReadOnlyCollection<DomainEventPublicationInvocation> Invocations => invocations.ToArray();

        public ValueTask<DomainEventPublicationAcknowledgement> PublishAsync(
            OperationContext context,
            DomainEventPublicationInvocation invocation)
        {
            contexts.Enqueue(context);
            invocations.Enqueue(invocation);
            return ValueTask.FromResult(new DomainEventPublicationAcknowledgement());
        }
    }

    sealed class AdapterResolver(IDurableOperationAdapter adapter) : IDurableOperationAdapterResolver
    {
        public bool TryResolve(RequestEnvelope request, out IDurableOperationAdapter? resolved)
        {
            ArgumentNullException.ThrowIfNull(request);
            resolved = adapter.Capabilities.Supports(request.Contract) ? adapter : null;
            return resolved is not null;
        }
    }

    sealed class CountingDurableOperationAdapter(
        RequestContractReference request,
        DurableOperationIdempotencyEvidence idempotencyEvidence =
            DurableOperationIdempotencyEvidence.TargetDeduplication,
        DurableOperationReconciliationCapability reconciliation =
            DurableOperationReconciliationCapability.Supported,
        RequestContractReference? deferredRequest = null) : IDurableOperationAdapter
    {
        readonly ConcurrentQueue<DurableOperationInvocation> invocations = [];
        readonly TaskCompletionSource<DurableOperationInvocation> deferredInvocation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource<RequestResultOutcome> deferredResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<DurableOperationInvocation> DeferredInvocation => deferredInvocation.Task;
        internal void CompleteDeferred(RequestResultOutcome result) => deferredResult.SetResult(result);

        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            idempotencyEvidence,
            reconciliation,
            deferredRequest is null ? [request] : [request, deferredRequest]);

        internal IReadOnlyCollection<DurableOperationInvocation> Invocations => invocations.ToArray();

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation)
        {
            context.ThrowIfCancellationRequested();
            invocations.Enqueue(invocation);
            if (deferredRequest is not null && invocation.Request.Contract == deferredRequest)
            {
                deferredInvocation.TrySetResult(invocation);
                return new DurableOperationOutcomeObservation(await deferredResult.Task.WaitAsync(context.CancellationToken));
            }
            return new DurableOperationOutcomeObservation(
                new RequestResultOutcome(new("accepted"), StringValue("accepted")));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request) =>
            throw new InvalidOperationException("Unexpected Scheduler-emulator reconciliation.");
    }

    sealed class ContextCapturingDurableOperationAdapter(RequestContractReference request)
        : IDurableOperationAdapter
    {
        readonly ConcurrentQueue<OperationContext> executionContexts = [];
        readonly ConcurrentQueue<OperationContext> reconciliationContexts = [];

        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            DurableOperationReconciliationCapability.Supported,
            [request]);

        internal IReadOnlyCollection<OperationContext> ExecutionContexts => executionContexts.ToArray();

        internal IReadOnlyCollection<OperationContext> ReconciliationContexts => reconciliationContexts.ToArray();

        public ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation)
        {
            executionContexts.Enqueue(context);
            return ValueTask.FromResult<DurableOperationAttemptObservation>(
                new DurableOperationOutcomeObservation(
                    new RequestResultOutcome(new("accepted"), StringValue("accepted"))));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request)
        {
            reconciliationContexts.Enqueue(context);
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(
                new DurableOperationReconciledOutcome(
                    new RequestResultOutcome(new("accepted"), StringValue("accepted"))));
        }
    }

    sealed class CancellationWaitingDurableOperationAdapter(RequestContractReference request)
        : IDurableOperationAdapter
    {
        readonly ConcurrentQueue<OperationContext> executionContexts = [];
        readonly ConcurrentQueue<OperationContext> reconciliationContexts = [];

        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            DurableOperationReconciliationCapability.Supported,
            [request]);

        internal TaskCompletionSource ExecutionEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReconciliationEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IReadOnlyCollection<OperationContext> ExecutionContexts => executionContexts.ToArray();

        internal IReadOnlyCollection<OperationContext> ReconciliationContexts => reconciliationContexts.ToArray();

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation)
        {
            executionContexts.Enqueue(context);
            ExecutionEntered.TrySetResult();
            await WaitForCancellation(context.CancellationToken);
            throw new InvalidOperationException("The cancellation wait returned without cancellation.");
        }

        public async ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request)
        {
            reconciliationContexts.Enqueue(context);
            ReconciliationEntered.TrySetResult();
            await WaitForCancellation(context.CancellationToken);
            throw new InvalidOperationException("The cancellation wait returned without cancellation.");
        }
    }

    sealed class ThrowingDurableOperationAdapter(RequestContractReference request) : IDurableOperationAdapter
    {
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            DurableOperationReconciliationCapability.Supported,
            [request]);

        public ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context,
            DurableOperationInvocation invocation) =>
            ValueTask.FromException<DurableOperationAttemptObservation>(
                new InvalidOperationException("Ordinary adapter execution failure."));

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context,
            DurableOperationReconciliationRequest request) =>
            ValueTask.FromException<DurableOperationReconciliationObservation>(
                new InvalidOperationException("Ordinary adapter reconciliation failure."));
    }

    sealed class RecordingAuthorityProjector : IInteractionAuthorityOperationContextProjector
    {
        public const string ItemKey = "tests.interaction-authority";
        readonly ConcurrentQueue<InteractionAuthorityScope> authorityScopes = [];

        internal IReadOnlyCollection<InteractionAuthorityScope> AuthorityScopes => authorityScopes.ToArray();

        public OperationContext Project(OperationContext context, InteractionAuthorityScope authorityScope)
        {
            authorityScopes.Enqueue(authorityScope);
            return context.WithItem(ItemKey, authorityScope);
        }
    }

    sealed class CancellationReplacingProjector : IInteractionAuthorityOperationContextProjector
    {
        public OperationContext Project(OperationContext context, InteractionAuthorityScope authorityScope) =>
            context.WithCancellationToken(new CancellationToken(canceled: true));
    }

    sealed class SimulatedCrashException : Exception;

    sealed record WorkerCatalogDependency(DurableTaskSequentialProcessPlanCatalog Catalog);

    sealed record ForkRequestFixture(
        CompiledProcessPlan Plan,
        DurableRequestBinding Binding);

    sealed record ChildProcessFixture(
        CompiledProcessPlan Parent,
        CompiledProcessPlan Child,
        DurableRequestBinding Binding);

    sealed record PendingChild(
        ProcessChildRequestTarget Target,
        TaskCompletionSource<DurableTaskDurableOperationAttemptResult> Completion);

    sealed record ScheduledTimer(
        TimeSpan Delay,
        CancellationToken CancellationToken,
        TaskCompletionSource Completion);

    sealed record AwaitMatchFixture(
        CompiledProcessPlan Plan,
        DomainEventContractReference EventContract,
        DomainEventContractReference AlternateEventContract);

    sealed record SignalFixture(
        CompiledProcessPlan Sender,
        CompiledProcessPlan Receiver,
        SignalContractReference Contract);

    sealed record SelfSignalFixture(
        CompiledProcessPlan Plan,
        SignalContractReference Contract);

    sealed record SchedulerForkChildFixture(
        CompiledProcessPlan Parent,
        CompiledProcessPlan FastChild,
        CompiledProcessPlan SlowChild,
        DurableRequestBinding Binding);

    sealed record RequestContractFixture(
        RequestContractReference Request,
        InteractionContractCatalog Catalog,
        DurableRequestBinding Binding);

    internal sealed class RejectingHost : IProcessReferenceHost
    {
        internal static RejectingHost Instance { get; } = new();

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            throw new InvalidOperationException("Unexpected Transition invocation.");

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            throw new InvalidOperationException("Unexpected Relation evaluation.");

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException("Unexpected Signal target resolution.");
    }

    sealed class FailingRelationHost : IProcessReferenceHost
    {
        internal static FailingRelationHost Instance { get; } = new();

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            throw new InvalidOperationException("Unexpected Transition invocation.");

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            ProcessOperationResult.Failed(new DocumentValidationDiagnostic(
                ProcessExecutionDiagnosticCodes.OperationFailed,
                DiagnosticSeverity.Error,
                "Synthetic joined child Relation failure.",
                "/operation/relation"));

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException("Unexpected Signal target resolution.");
    }

    sealed class FixedSignalTargetHost(InteractionTarget target) : IProcessReferenceHost
    {
        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            throw new InvalidOperationException("Unexpected Transition invocation.");

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            throw new InvalidOperationException("Unexpected Relation evaluation.");

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            ProcessSignalTargetResult.Resolved(target);
    }

    internal sealed class DurableTaskSchedulerFactAttribute : FactAttribute
    {
        public DurableTaskSchedulerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")))
            {
                Skip = "Set DURABLE_TASK_SCHEDULER_CONNECTION_STRING or run eng/test-durable-task-integration.sh.";
            }
        }
    }
}
