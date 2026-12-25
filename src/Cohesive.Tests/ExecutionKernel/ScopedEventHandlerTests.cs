using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage.Processes;

namespace Cohesive.Tests.ExecutionKernel;

public sealed partial class ProcessDurableRuntimeTests
{
    internal static (CompiledProcessPlan Plan, ProcessStartReceipt Start) ReviewScope(
        ProcessControlTestFixture controls, int deadlineMinutes = 10)
    {
        var authored = ProcessAuthoring.Create<string, string>(
            new(new("process/review"), new("revision/1"), new("scope"),
                ProcessRecoveryPolicy.ContinueAttempt, ProcessControlTestFixture.Provenance()),
            p =>
            {
                ProcessValue<DateTimeOffset> Due(int minutes) => p.CanonicalValue<DateTimeOffset>(
                    Expr.Const(ObservationValue.FromDateTimeOffset(ProcessDurabilityTestFixture.ActivatedAtUtc.AddMinutes(minutes))),
                    new(new ScalarTypeRef(ScalarTypeKind.Instant)));
                ProcessEdge Next(string from, string to) => p.Edge(new(from), "next", new(to));
                ProcessForkBranch Branch(string name, ProcessHandlerMode mode) =>
                    p.ForkBranch(new($"branch/{name}"), p.Edge(new("scope"), name, new(name)), handler: mode);
                void Subscribe(string name, ProcessAwaitClause clause) =>
                    p.AwaitMatch(new(name), ProcessAwaitArbitration.ExclusivePriorityThenClauseId, [clause],
                        ProcessAwaitInputDisposition.Observe, ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.ReusePriorDisposition, ProcessAwaitMissingTargetDisposition.Reject,
                        TimeSpan.FromDays(1));
                void Alarm(string name, int minute, string next) => Subscribe(name,
                    p.AwaitTimerClause(new($"alarm/{name}"), Due(minute), priority: 0, p.Continuation(Next(name, next))));
                void Notice(string name, SignalContractReference contract, string next) => Subscribe(name,
                    p.AwaitInteractionClause(new($"notice/{name}"), contract, p.Output<string>(new ExecutionNodeId(name), "payload"),
                        requestObligation: null, guard: null, priority: 0, p.Continuation(Next(name, next))));

                p.Fork(new("scope"), [
                    Branch("review", ProcessHandlerMode.None),
                    Branch("deadline", ProcessHandlerMode.Interrupting),
                    Branch("withdraw", ProcessHandlerMode.Interrupting),
                    Branch("reminder", ProcessHandlerMode.NonInterrupting),
                    Branch("update", ProcessHandlerMode.NonInterrupting)
                ], new("join"));
                p.Timer(new("review"), Due(5), Next("review", "join"));
                Alarm("deadline", deadlineMinutes, "join");
                Notice("withdraw", controls.AlternateSignalContract, "cleanup");
                p.Timer(new("cleanup"), Due(6), Next("cleanup", "join"));
                Alarm("reminder", 1, "reminderAgain");
                Alarm("reminderAgain", 2, "join");
                Notice("update", controls.SignalContract, "index");
                p.Timer(new("index"), Due(7), Next("index", "join"));
                p.Join(new("join"), new("scope"), ProcessJoinPolicy.EventScope, Next("join", "done"));
                p.Return(new("done"), p.Constant("closed"));
            });
        return CompileSignalProcess(controls, "review", authored.Definition);
    }

    [Fact]
    public void EventScope_RejectsOrdinaryJoinAndUnsupportedScheduler()
    {
        var (plan, _) = ReviewScope(ProcessControlTestFixture.Create());
        var d = plan.Definition;
        var malformed = new Cohesive.Processes.IR.ProcessDefinition(d.Input, d.Result, d.Entry,
            [.. d.Nodes.Select(node => node is JoinProcessNode j
                ? new JoinProcessNode(j.Id, j.Fork, new(ProcessJoinMode.All, 0, ProcessJoinFailurePolicy.FailFast,
                    ProcessJoinCancellationPolicy.AwaitRemaining, ProcessJoinCompletionOrder.Unobservable,
                    ProcessJoinTieBreak.BranchIdentity), j.Next) : node)], d.RecoveryPolicy);
        Assert.Contains(ProcessDefinitionValidator.Validate(malformed).Diagnostics,
            item => item.Code == ProcessDefinitionDiagnosticCodes.EventScopeInvalid);
        var result = DurableTaskProcessRealizationCompiler.Compile(plan);
        Assert.Null(result.Plan);
        var gap = Assert.Single(result.Realization.Diagnostics, item =>
            item.Requirement == ProcessInterpreterGuarantees.ScopedEventHandlers);
        Assert.Equal(new ExecutionNodeId("join"), Assert.Single(gap.Nodes));
    }

    [Fact]
    public void EventScope_RequiresExactLiveRegistrationAndArbitratesBeforeBodyCompletion()
    {
        var controls = ProcessControlTestFixture.Create();
        var (plan, start) = ReviewScope(controls);
        var host = new RecordingHost(ProcessOperationResult.Completed(ProcessDurabilityTestFixture.StringValue("unused")));
        var context = SignalActivationContext();
        var attempt = start.Request.InitialContinuation;
        var state = ProcessReferenceInterpreter.Create(plan, attempt, ProcessDurabilityTestFixture.StringValue("start"));
        var now = ProcessDurabilityTestFixture.ActivatedAtUtc;
        for (var i = 0; i < 5; i++)
            state = ProcessReferenceInterpreter.Activate(plan, state, new(new($"arm/{i}"),
                i == 0 ? ProcessActivationCause.Start : ProcessActivationCause.Continue, now, context), host).State;

        var wait = state.Waits.Single(w => w.Node.Value == "update");
        var target = new ProcessTokenInteractionTarget(attempt, wait.Token, wait.RegistrationId);
        ProcessActivationInput Notice(ProcessTokenInteractionTarget address, string id) =>
            new(address, Signal(plan, controls, address, context, id));
        var stale = new ProcessTokenInteractionTarget(new(attempt.ProcessInstanceId, new("other")), wait.Token, wait.RegistrationId);
        var missing = new ProcessTokenInteractionTarget(attempt, wait.Token);
        var registered = ProcessReferenceInterpreter.Activate(plan, state, new(new("bad-address"),
            ProcessActivationCause.Interaction, now, context, [Notice(stale, "stale"), Notice(missing, "missing")]), host);
        Assert.Contains(registered.InputAdmissions, r => r.Reason == ProcessInputAdmissionReason.Stale);
        Assert.Contains(registered.InputAdmissions, r => r.Reason == ProcessInputAdmissionReason.MissingTarget);
        Assert.Empty(registered.State.BufferedInputs);

        var accepted = ProcessReferenceInterpreter.Activate(plan, registered.State, new(new("same-round"),
            ProcessActivationCause.Interaction, now.AddMinutes(5), context, [Notice(target, "update")]), host);
        Assert.Equal(ProcessInputAdmissionReason.Consumed, Assert.Single(accepted.InputAdmissions).Reason);
        var late = ProcessReferenceInterpreter.Activate(plan, accepted.State, new(new("after"),
            ProcessActivationCause.Interaction, now.AddMinutes(5), context, [Notice(target, "late")]), host);
        Assert.Equal(ProcessInputAdmissionReason.Late, Assert.Single(late.InputAdmissions).Reason);
        Assert.True(ProcessContinuationValidator.Validate(plan, late.State).IsValid);
        Assert.Single(late.State.Waits, w => w.Active && w.Node.Value == "index");
    }

    [Theory]
    [InlineData("review")]
    [InlineData("deadline")]
    [InlineData("withdraw")]
    public async Task EventScope_RestoresSubscriptionsAndDrainsOrInterruptsHandlers(string winner)
    {
        var controls = ProcessControlTestFixture.Create();
        var deadline = winner == "deadline" ? 5 : 10;
        var (plan, start) = ReviewScope(controls, deadline);
        Assert.Equal(plan.DefinitionReference, ReviewScope(controls, deadline).Plan.DefinitionReference);
        var host = new RecordingHost(ProcessOperationResult.Completed(ProcessDurabilityTestFixture.StringValue("unused")));
        var store = new InMemoryProcessDurableStore();
        var initialized = await Runtime(store, host).InitializeAsync(Context(ProcessDurabilityTestFixture.AcceptedAtUtc), plan, start);
        var checkpoint = Assert.IsType<ProcessDurableStoreSnapshot>(initialized.Snapshot).Checkpoint;
        var context = SignalActivationContext();
        var sequence = 0;
        List<ProcessTraceEvent> trace = [];
        async Task Step(int minute, ProcessActivationInput? input = null)
        {
            var now = ProcessDurabilityTestFixture.ActivatedAtUtc.AddMinutes(minute);
            var cause = sequence == 0 ? ProcessActivationCause.Start :
                input != null ? ProcessActivationCause.Interaction : ProcessActivationCause.Continue;
            if (input != null && !checkpoint.Continuation.InputReceipts.Any(r => r.Emission == input.Envelope.Context.EmissionId))
            {
                var admission = await store.AdmitInputAsync(Context(now), checkpoint.ContinuationIdentity.ProcessInstanceId, input, now);
                Assert.Equal(ProcessStoreMutationDisposition.Applied, admission.Disposition);
            }
            var (decision, committed) = await ActivateAndCompareEk07Async(store, Runtime(store, host), plan, host,
                checkpoint.ContinuationIdentity.ProcessInstanceId,
                new(new($"review/{++sequence}"), cause, now, context, input == null ? [] : [input]));
            trace.AddRange(decision.Evidence.Trace);
            if (decision.Evidence.Trace.Any(t => t.Detail is "scope-draining" or "scope-interrupted"))
            {
                var normalized = ProcessExecutionTraceProjector.Project(decision);
                Assert.True(normalized.IsSuccessful);
                var explain = ProcessExecutionExplainProjector.ProjectArtifacts(plan, normalized.Trace);
                Assert.True(explain.IsSuccessful);
                Assert.NotNull(explain.Artifact?.Trace);
            }
            (store, checkpoint) = await RestoreEk07Async(plan, committed, $"restore/{sequence}", now);
        }
        ProcessActivationInput Delivery(string name, SignalContractReference contract)
        {
            var wait = checkpoint.Continuation.Waits.Single(w => w.Node.Value == name && w.Active);
            var target = new ProcessTokenInteractionTarget(checkpoint.ContinuationIdentity, wait.Token, wait.RegistrationId);
            return new(target, Signal(plan, controls, target, context, name, contract));
        }

        for (var i = 0; i < 5; ++i) await Step(0);
        Assert.Equal(5, checkpoint.Continuation.Waits.Count(w => w.Active));
        await Step(1);
        await Step(2);
        Assert.Equal(2, checkpoint.Continuation.Waits.Count(w => w.Node.Value.StartsWith("reminder", StringComparison.Ordinal)
            && w.WinnerClause != null));
        var update = Delivery("update", controls.SignalContract);
        await Step(3, update);
        await Step(4, update);
        Assert.Single(checkpoint.Continuation.Waits, w => w.Node.Value == "index");
        await Step(5, winner == "withdraw" ? Delivery("withdraw", controls.AlternateSignalContract) : null);
        if (winner != "deadline")
        {
            Assert.Equal(winner == "withdraw" ? "cleanup" : "index",
                Assert.Single(checkpoint.Continuation.Waits, w => w.Active).Node.Value);
            await Step(7);
        }
        Assert.Equal(ExecutionTerminalOutcomeKind.Completed, checkpoint.Continuation.Terminal.Kind);
        Assert.Equal($"branch/{winner}", Assert.Single(Assert.Single(checkpoint.Continuation.Forks).SelectedBranches).Value);
        Assert.DoesNotContain(checkpoint.Continuation.Waits, w => w.Active);
        Assert.Contains(trace, t => t.Detail == (winner == "review" ? "scope-draining" : "scope-interrupted"));
    }
}
