using System.Collections.Immutable;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using CanonicalProcessDefinition = Cohesive.Processes.IR.ProcessDefinition;
using CanonicalProcessNode = Cohesive.Processes.IR.ProcessNode;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ProcessReferenceInterpreterTests
{
    [Fact]
    public void LeafEvaluationUsesOnlyTheCurrentTokenAndPreservesBindingChecks()
    {
        var expressions = new ProcessExpressionReferenceEvaluation();
        var evaluator = new PortableExpressionReferenceEvaluator(ProcessExpressionLanguage.Capabilities, "test");
        var a = new ProcessBindingValue(new("a"), PortableValue.Concrete(StringContract, ObservationValue.FromString("first")));
        var b = new ProcessBindingValue(new("b"), PortableValue.Concrete(StringContract, ObservationValue.FromString("second")));
        var read = new BindingExpr(a.Binding);
        Assert.Equal("first", expressions.Evaluate(evaluator, read, [a, b], out var direct).Observation.String);
        Assert.Same(a.Value, direct);
        Assert.Equal(PortableValueState.Absent, expressions.Evaluate(evaluator, read, [b]).State);
        Assert.Equal("first", expressions.Evaluate(evaluator, read, [b, a]).Observation.String);
        expressions.Evaluate(evaluator, read, [a, b], out direct, a.Binding, b.Value);
        Assert.Same(b.Value, direct);
        Assert.Throws<ArgumentException>(() => expressions.Evaluate(evaluator, read, [a, b, b]));
        Assert.Throws<ArgumentException>(() => expressions.Evaluate(evaluator, read, [a, null!]));
        Assert.Throws<ArgumentNullException>(() => expressions.Evaluate(evaluator, read, [a, b with { Value = null! }]));
        var nested = a with { Value = PortableValue.Concrete(new(new JsonTypeRef(JsonTypeKind.Object)),
            ObservationValue.FromObject(new { id = "nested" })) };
        var field = new FieldExpr(FieldPath.FromField("id"), a.Binding);
        Assert.Equal("nested", expressions.Evaluate(evaluator, field, [nested, b], out direct).Observation.String);
        Assert.Null(direct);
        Assert.Equal(PortableValueState.Absent, expressions.Evaluate(evaluator, field, [b]).State);
        Assert.Equal("first", expressions.Evaluate(evaluator, read, [a]).Observation.String);
    }

    static readonly DateTimeOffset StartedAtUtc =
        new(2026, 7, 29, 12, 0, 0, TimeSpan.Zero);

    static readonly ValueContract StringContract =
        new(new ScalarTypeRef(ScalarTypeKind.String));

    [Theory]
    [InlineData("a:1;", "試行/😀", 1)]
    [InlineData("é/測", "attempt:1", 400)]
    public void RootIdentityMatchesVersionOneUtf8Framing(string unit, string attempt, int repetitions)
    {
        var instance = string.Concat(Enumerable.Repeat(unit, repetitions));
        var fields = new[] { "cohesive.processes.reference-identities/v1", "root-token", instance, attempt };
        var utf8 = System.Text.Encoding.UTF8;
        var framed = string.Concat(fields.Select(field =>
            FormattableString.Invariant($"{utf8.GetByteCount(field)}:{field};")));
        var hash = System.Security.Cryptography.SHA256.HashData(utf8.GetBytes(framed));
        var token = ProcessReferenceIdentities.RootToken(new(new(instance), new(attempt)));
        Assert.Equal("process-token:v1:sha256:" + Convert.ToHexStringLower(hash), token.Value);
    }

    [Fact]
    public void ActivationCanonicalizesOptionalObservationsAndRejectsAmbiguity()
    {
        var context = Activation("activation/start", ProcessActivationCause.Start).Context;
        ProcessActivation Create(ImmutableArray<ProcessAdmissionOperatingPoint> points,
            ImmutableArray<ProcessChildCancellationClosure> closures) =>
            new(new("start"), ProcessActivationCause.Start, StartedAtUtc, context, [], null, points, closures);
        var empty = Create(default, default);
        Assert.True(empty.AdmissionOperatingPoints.IsEmpty);
        Assert.True(empty.ChildCancellationClosures.IsEmpty);
        var point = new ProcessAdmissionOperatingPoint(new("b"), 1, 0, "authority", "evidence");
        var earlier = new ProcessAdmissionOperatingPoint(new("a"), 2, 0, "authority", "evidence");
        var closure = new ProcessChildCancellationClosure("c", Continuation(), ExecutionTerminalOutcomeKind.Cancelled, StartedAtUtc);
        var single = Create([point], [closure]);
        Assert.Equal(point, Assert.Single(single.AdmissionOperatingPoints));
        Assert.Equal(closure, Assert.Single(single.ChildCancellationClosures));
        var multiple = Create([point, earlier], [closure, closure]);
        Assert.Collection(multiple.AdmissionOperatingPoints,
            first => Assert.Equal(earlier, first), second => Assert.Equal(point, second));
        Assert.Equal(closure, Assert.Single(multiple.ChildCancellationClosures));
        Assert.Throws<ArgumentException>(() => Create([null!], []));
        Assert.Throws<ArgumentException>(() => Create([], [null!]));
        Assert.Throws<ArgumentException>(() => Create([point, point], []));
        Assert.Throws<ArgumentException>(() => Create([], [closure,
            new("c", Continuation(), ExecutionTerminalOutcomeKind.Failed, StartedAtUtc)]));
    }

    [Fact]
    public void TraceProjection_RetainsCompleteLineageWithoutProcessPayloads()
    {
        var plan = Compile(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]));
        var state = ProcessReferenceInterpreter.Create(
            plan,
            Continuation(),
            StringValue("private-process-payload"));
        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            state,
            Activation("activation/trace", ProcessActivationCause.Start),
            RejectingHost.Instance);

        var result = ProcessExecutionTraceProjector.Project(decision);

        Assert.True(result.IsSuccessful);
        var trace = Assert.IsType<NormalizedExecutionTrace>(result.Trace);
        Assert.Equal(plan.DefinitionReference, trace.Definition);
        Assert.Equal(state.Continuation, trace.Continuation);
        Assert.Equal(decision.Evidence.Activation, trace.Activation);
        Assert.Null(trace.DurableCommitSequence);
        Assert.Equal(decision.Evidence.Trace.Length, trace.Events.Length);
        Assert.All(trace.Events, static item => Assert.True(item.Token.HasValue));
        Assert.Contains(trace.Events, static item => item.Kind == "terminalReached" && item.Node.Value == "return");

        var json = ExecutionTraceJsonSerializer.Serialize(trace);
        Assert.Equal(json, ExecutionTraceJsonSerializer.Serialize(ExecutionTraceJsonSerializer.Deserialize(json)));
        Assert.DoesNotContain("private-process-payload", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainProjection_SeparatesDeterministicEffectsAndTraceFromRuntimeObservation()
    {
        var definition = Definition(
            "cut",
            [
                new DurableCutProcessNode(new("cut"), Edge("edge/resume", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]);
        var compilation = CompileResult(definition);
        var plan = Assert.IsType<CompiledProcessPlan>(compilation.Plan);
        var continuation = Continuation();
        var state = ProcessReferenceInterpreter.Create(
            plan,
            continuation,
            StringValue("private-process-explain-payload"));
        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            state,
            Activation("activation/explain", ProcessActivationCause.Start),
            RejectingHost.Instance);
        var firstDiagnostic = new DocumentValidationDiagnostic(
            "test.realization.warning",
            DiagnosticSeverity.Warning,
            "First human explanation.",
            Evidence: new(stage: ExecutionExplainStageNames.Realization, subject: "runtime/reference"));
        var secondDiagnostic = firstDiagnostic with { Message = "Different human explanation." };

        var first = ProcessExecutionExplainProjector.Project(
            compilation,
            decision,
            RuntimeStatus(plan, continuation, StartedAtUtc),
            additionalDiagnostics: [firstDiagnostic]);
        var second = ProcessExecutionExplainProjector.Project(
            compilation,
            decision,
            RuntimeStatus(plan, continuation, StartedAtUtc.AddMinutes(5)),
            additionalDiagnostics: [secondDiagnostic]);

        Assert.True(first.IsSuccessful);
        Assert.True(second.IsSuccessful);
        var artifact = Assert.IsType<ExecutionExplainArtifact>(first.Artifact);
        Assert.Contains(
            artifact.Evidence,
            static item => item.Kind == "process.effect"
                && item.Subject == "cut"
                && item.Status == nameof(ProcessEffectKind.DurableWait));
        Assert.Contains(
            artifact.Evidence,
            static item => item.Kind == "execution.runtimeStatus"
                && item.Authority == ExecutionExplainEvidenceAuthority.Measured);
        Assert.Equal(artifact.Fingerprint, second.Artifact?.Fingerprint);
        Assert.NotEqual(
            ExecutionExplainJsonSerializer.Serialize(artifact),
            ExecutionExplainJsonSerializer.Serialize(second.Artifact!));

        var json = ExecutionExplainJsonSerializer.Serialize(artifact);
        var restored = ExecutionExplainJsonSerializer.Deserialize(json);
        Assert.Equal(json, ExecutionExplainJsonSerializer.Serialize(restored));
        Assert.Equal(artifact.Fingerprint, restored.Fingerprint);
        Assert.DoesNotContain("private-process-explain-payload", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainProjection_PreservesFailedCompilationAsAPartialLifecycleArtifact()
    {
        var definition = Definition(
            "missing-entry",
            [new ReturnProcessNode(new("return"), Expr.Const("done"))]);
        var document = ProcessDefinitionDocuments.Create(
            new("process/reference-interpreter-tests"),
            new("revision/1"),
            definition,
            Provenance());
        var compilation = ProcessStaticCompiler.Compile(document, new ProcessDefinitionValidationContext());

        var projection = ProcessExecutionExplainProjector.Project(compilation);

        Assert.False(compilation.IsSuccessful);
        Assert.True(projection.IsSuccessful);
        var artifact = Assert.IsType<ExecutionExplainArtifact>(projection.Artifact);
        Assert.Null(artifact.Trace);
        Assert.Null(artifact.RuntimeStatus);
        Assert.Contains(
            artifact.Evidence,
            static item => item.Kind == "process.compilation" && item.Status == "Invalid");
        Assert.DoesNotContain(artifact.Evidence, static item => item.Kind == "process.effect");
        Assert.Contains(artifact.Diagnostics, static item => item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ExplainProjection_ProjectsAnAlreadyCompiledPlanWithoutRecompilation()
    {
        var compilation = CompileResult(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.Const("done"))]));
        var plan = Assert.IsType<CompiledProcessPlan>(compilation.Plan);

        var fromCompilation = ProcessExecutionExplainProjector.ProjectArtifacts(compilation);
        var fromPlan = ProcessExecutionExplainProjector.ProjectArtifacts(plan);

        Assert.True(fromCompilation.IsSuccessful);
        Assert.True(fromPlan.IsSuccessful);
        Assert.Equal(fromCompilation.Artifact?.Fingerprint, fromPlan.Artifact?.Fingerprint);
        Assert.Equal(
            ExecutionExplainJsonSerializer.Serialize(fromCompilation.Artifact!),
            ExecutionExplainJsonSerializer.Serialize(fromPlan.Artifact!));
    }

    [Fact]
    public void ExplainProjection_FailsClosedWhenRuntimeStatusHasDifferentDefinitionAffinity()
    {
        var compilation = CompileResult(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.Const("first"))]));
        var plan = Assert.IsType<CompiledProcessPlan>(compilation.Plan);
        var otherPlan = Compile(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.Const("second"))]));
        var continuation = Continuation();
        var state = ProcessReferenceInterpreter.Create(plan, continuation, StringValue("input"));
        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            state,
            Activation("activation/affinity", ProcessActivationCause.Start),
            RejectingHost.Instance);

        var projection = ProcessExecutionExplainProjector.Project(
            compilation,
            decision,
            RuntimeStatus(otherPlan, continuation, StartedAtUtc));

        Assert.False(projection.IsSuccessful);
        Assert.Null(projection.Artifact);
        Assert.Contains(
            projection.Validation.Diagnostics,
            static item => item.Code == ExecutionExplainDiagnosticCodes.RuntimeStatusMismatch);
    }

    [Fact]
    public void ExplainProjection_ReportsUnsupportedInterpreterProfileWithoutInventingARealization()
    {
        var compilation = CompileResult(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.Const("done"))]));
        ExecutionInterpreterProfileReference unsupported = new(
            "test.unsupported",
            "v1",
            new([ExecutionDefinitionDocument.CurrentSchemaVersion]),
            [new("test.other-definition-kind")],
            Provenance());

        var projection = ProcessExecutionExplainProjector.Project(
            compilation,
            interpreter: unsupported);

        Assert.True(projection.IsSuccessful);
        var artifact = Assert.IsType<ExecutionExplainArtifact>(projection.Artifact);
        Assert.Contains(
            artifact.Evidence,
            static item => item.Kind == "execution.interpreterProfile" && item.Status == "Unavailable");
        Assert.Contains(
            artifact.Diagnostics,
            static item => item.Code == ExecutionExplainDiagnosticCodes.ProfileUnsupported);
        Assert.DoesNotContain(
            artifact.Evidence,
            static item => item.Stage == ExecutionExplainStageNames.Realization);
    }

    [Fact]
    public void CompileAndActivate_ReturnProcess_CompletesWithPinnedDefinitionEvidence()
    {
        var plan = Compile(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))]));
        var state = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("accepted"));

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            state,
            Activation("activation/start", ProcessActivationCause.Start),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, decision.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Completed, decision.State.Terminal.Kind);
        Assert.Equal(StringValue("accepted"), decision.State.Terminal.Detail?.Value);
        Assert.Equal(plan.DefinitionReference, decision.State.Definition);
        Assert.Equal(plan.DefinitionReference, decision.Evidence.Definition);
        Assert.Equal(1, decision.State.CompletedActivationCount);
        Assert.Collection(
            decision.State.Tokens,
            token =>
            {
                Assert.Equal(new ExecutionNodeId("return"), token.Node);
                Assert.Equal(ExecutionTokenDisposition.Completed, token.Disposition);
                Assert.Equal(1, token.Step);
            });
        Assert.Contains(
            decision.Evidence.Trace,
            static item => item.Kind == ProcessTraceEventKind.TerminalReached
                           && item.Node == new ExecutionNodeId("return"));
    }

    [Fact]
    public void DurableCut_EndsTheActivationAndResumesTheSameTokenOnContinue()
    {
        var plan = Compile(Definition(
            "cut",
            [
                new DurableCutProcessNode(new("cut"), Edge("edge/resume", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ]));
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));

        var cut = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/cut", ProcessActivationCause.Start),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, cut.Disposition);
        Assert.Equal(new ExecutionNodeId("cut"), cut.Evidence.SafePointNode);
        var waiting = Assert.Single(cut.State.Tokens);
        Assert.Equal(ExecutionTokenDisposition.Waiting, waiting.Disposition);
        var wait = Assert.Single(cut.State.Waits);
        Assert.True(wait.Active);
        Assert.Equal(ProcessWaitKind.DurableCut, wait.Kind);

        var resumed = ProcessReferenceInterpreter.Activate(
            plan,
            cut.State,
            Activation("activation/continue", ProcessActivationCause.Continue, StartedAtUtc.AddMinutes(1)),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, resumed.Disposition);
        Assert.Equal(waiting.Id, Assert.Single(resumed.State.Tokens).Id);
        Assert.Equal(2, resumed.State.CompletedActivationCount);
        Assert.False(Assert.Single(resumed.State.Waits).Active);
        Assert.Equal(StringValue("done"), resumed.State.Terminal.Detail?.Value);
    }

    [Fact]
    public void TransitionReceiptSurvivesDurableCutSerializationWithoutRepeatingMutation()
    {
        var transition = DefinitionReference("receipt-transition", 'a');
        var receipt = StringValue("retained/commit-1");
        var binding = new ProcessOutputBinding(new("receipt"), StringContract);
        var plan = Compile(Definition("write", [
            new InvokeTransitionProcessNode(new("write"), transition, Expr.Const("entity/1"),
                Expr.BoundValue(ProcessBindingIds.Input), new(Edge("write/cut", "cut")), binding),
            new DurableCutProcessNode(new("cut"), Edge("cut/return", "return")),
            new ReturnProcessNode(new("return"), Expr.BoundValue(binding.Binding))
        ]), definitions: [new(transition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract,
            receiptContract: StringContract)]);
        var host = new RecordingHost { Receipt = receipt };
        var cut = ProcessReferenceInterpreter.Activate(plan,
            ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("domain-input")),
            Activation("write", ProcessActivationCause.Start), host);
        Assert.Equal(ProcessActivationDisposition.DurableCut, cut.Disposition);
        Assert.Single(host.Transitions);
        var options = InteractionEnvelopeJsonSerializer.CreateOptions();
        var restored = JsonSerializer.Deserialize<ProcessContinuationState>(JsonSerializer.Serialize(cut.State, options), options)!;
        Assert.True(ProcessContinuationValidator.Validate(plan, restored).IsValid);
        var completed = ProcessReferenceInterpreter.Activate(plan, restored,
            Activation("resume", ProcessActivationCause.Continue, StartedAtUtc.AddMinutes(1)), RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Completed, completed.Disposition);
        Assert.Equal(receipt, completed.State.Terminal.Detail?.Value);
        Assert.Single(host.Transitions);
    }

    [Fact]
    public void ForkJoinAll_ProducesAStableMultiTokenContinuationAcrossReplay()
    {
        var plan = Compile(Definition(
            "fork",
            [
                new ForkProcessNode(
                    new("fork"),
                    [
                        new(new("branch/zeta"), Edge("edge/fork-zeta", "join")),
                        new(new("branch/alpha"), Edge("edge/fork-alpha", "join"))
                    ],
                    new("join")),
                new JoinProcessNode(
                    new("join"),
                    new("fork"),
                    JoinAll(),
                    Edge("edge/join-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("joined"))
            ]));
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));
        var activation = Activation("activation/fork", ProcessActivationCause.Start);

        var first = ProcessReferenceInterpreter.Activate(plan, initial, activation, RejectingHost.Instance);
        var replay = ProcessReferenceInterpreter.Activate(plan, initial, activation, RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, first.Disposition);
        Assert.Equal(3, first.State.Tokens.Length);
        Assert.All(first.State.Tokens, static token =>
            Assert.Equal(ExecutionTokenDisposition.Completed, token.Disposition));
        var fork = Assert.Single(first.State.Forks);
        Assert.True(fork.Resolved);
        Assert.Equal(
            [new ExecutionNodeId("branch/alpha"), new ExecutionNodeId("branch/zeta")],
            fork.SelectedBranches.AsEnumerable());
        Assert.Equal(
            first.State.Tokens.Select(static token => token.Id),
            replay.State.Tokens.Select(static token => token.Id));
        var replayFork = Assert.Single(replay.State.Forks);
        Assert.Equal(fork.RegistrationId, replayFork.RegistrationId);
        Assert.Equal(fork.Owner, replayFork.Owner);
        Assert.Equal(
            fork.Branches.Select(static branch => (branch.Branch, branch.Token, branch.Disposition)),
            replayFork.Branches.Select(static branch => (branch.Branch, branch.Token, branch.Disposition)));
        Assert.Equal(
            first.Evidence.Trace.Select(static item =>
                (item.Sequence,
                    item.Kind,
                    item.Token,
                    item.Node,
                    item.BranchOrClause,
                    item.Emission,
                    item.Detail,
                    item.EmissionFingerprint,
                    item.OperationOccurrence,
                    item.InputDisposition,
                    item.InputReason,
                    item.WaitRegistrationId)),
            replay.Evidence.Trace.Select(static item =>
                (item.Sequence,
                    item.Kind,
                    item.Token,
                    item.Node,
                    item.BranchOrClause,
                    item.Emission,
                    item.Detail,
                    item.EmissionFingerprint,
                    item.OperationOccurrence,
                    item.InputDisposition,
                    item.InputReason,
                    item.WaitRegistrationId)));
    }

    [Fact]
    public void ForkJoinAll_MergesTheBranchBindingUnionProvenByDefiniteFlow()
    {
        var relation = DefinitionReference("relation/branch-value", '4');
        ValueBindingId alpha = new("branch.alpha");
        ValueBindingId beta = new("branch.beta");
        var plan = Compile(
            Definition(
                "fork",
                [
                    new ForkProcessNode(
                        new("fork"),
                        [
                            new(new("branch/alpha"), Edge("edge/fork-alpha", "relation/alpha")),
                            new(new("branch/beta"), Edge("edge/fork-beta", "relation/beta"))
                        ],
                        new("join")),
                    new EvaluateRelationProcessNode(
                        new("relation/alpha"),
                        relation,
                        Expr.Const("alpha"),
                        new(
                            Edge("edge/alpha-join", "join"),
                            new(alpha, StringContract))),
                    new EvaluateRelationProcessNode(
                        new("relation/beta"),
                        relation,
                        Expr.Const("beta"),
                        new(
                            Edge("edge/beta-join", "join"),
                            new(beta, StringContract))),
                    new JoinProcessNode(
                        new("join"),
                        new("fork"),
                        JoinAll(),
                        Edge("edge/join-return", "return")),
                    new ReturnProcessNode(new("return"), Expr.BoundValue(alpha))
                ]),
            definitions:
            [new(relation, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)]);
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/fork-bindings", ProcessActivationCause.Start),
            new RecordingHost());

        Assert.Equal(ProcessActivationDisposition.Completed, decision.Disposition);
        var owner = decision.State.Tokens.Single(static token => token.ForkMembership is null);
        Assert.Equal(
            new Dictionary<ValueBindingId, PortableValue>
            {
                [ProcessBindingIds.Input] = StringValue("input"),
                [alpha] = StringValue("alpha"),
                [beta] = StringValue("beta")
            },
            owner.Bindings.ToDictionary(static binding => binding.Binding, static binding => binding.Value));
        Assert.Equal(StringValue("alpha"), decision.State.Terminal.Detail?.Value);
    }

    [Fact]
    public void Fork_FirstDurableBoundaryStopsTheWholeActivationAndPreservesOtherReadyTokens()
    {
        var plan = Compile(Definition(
            "fork",
            [
                new ForkProcessNode(
                    new("fork"),
                    [
                        new(new("branch/alpha"), Edge("edge/fork-alpha", "cut/alpha")),
                        new(new("branch/beta"), Edge("edge/fork-beta", "cut/beta"))
                    ],
                    new("join")),
                new DurableCutProcessNode(new("cut/alpha"), Edge("edge/alpha-join", "join")),
                new DurableCutProcessNode(new("cut/beta"), Edge("edge/beta-join", "join")),
                new JoinProcessNode(
                    new("join"),
                    new("fork"),
                    JoinAll(),
                    Edge("edge/join-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("joined"))
            ]));
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));

        var cut = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/fork-cut", ProcessActivationCause.Start),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, cut.Disposition);
        Assert.True(
            cut.Evidence.SafePointNode == new ExecutionNodeId("cut/alpha")
            || cut.Evidence.SafePointNode == new ExecutionNodeId("cut/beta"));
        Assert.Equal(3, cut.State.Tokens.Length);
        Assert.Equal(
            1,
            cut.State.Tokens.Count(static token => token.Disposition == ExecutionTokenDisposition.Ready));
        Assert.Equal(
            2,
            cut.State.Tokens.Count(static token => token.Disposition == ExecutionTokenDisposition.Waiting));
        var wait = Assert.Single(cut.State.Waits);
        Assert.True(wait.Active);
        Assert.Equal(ProcessWaitKind.DurableCut, wait.Kind);
        Assert.Equal(cut.Evidence.SafePointNode, wait.Node);
        var fork = Assert.Single(cut.State.Forks);
        Assert.All(
            fork.Branches,
            branch => Assert.Equal(
                cut.State.Tokens.Single(token => token.Id == branch.Token).Disposition,
                branch.Disposition));

        var cancelled = ProcessReferenceInterpreter.Activate(
            plan,
            cut.State,
            Activation(
                "activation/fork-cancel",
                ProcessActivationCause.Control,
                StartedAtUtc.AddMinutes(1),
                new ProcessCancellationIntent(
                    cut.State.Continuation.ProcessAttemptId,
                    new("operator.cancel"))),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Cancelled, cancelled.Disposition);
        Assert.All(cancelled.State.Tokens, static token =>
            Assert.Equal(ExecutionTokenDisposition.Cancelled, token.Disposition));
        Assert.All(cancelled.State.Waits, static persistedWait => Assert.False(persistedWait.Active));
        Assert.All(Assert.Single(cancelled.State.Forks).Branches, static branch =>
            Assert.Equal(ExecutionTokenDisposition.Cancelled, branch.Disposition));
    }

    [Fact]
    public void TransitionAndRelationOperations_PreserveExactSubjectsWithoutOwningAggregateState()
    {
        var firstTransition = DefinitionReference("transition/account/first", '1');
        var secondTransition = DefinitionReference("transition/account/second", '2');
        var relation = DefinitionReference("relation/account-summary", '3');
        var plan = Compile(
            Definition(
                "transition/first",
                [
                    new InvokeTransitionProcessNode(
                        new("transition/first"),
                        firstTransition,
                        Expr.Const("account/first"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/first-second", "transition/second"))),
                    new InvokeTransitionProcessNode(
                        new("transition/second"),
                        secondTransition,
                        Expr.Const("account/second"),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/second-query", "relation/query"))),
                    new EvaluateRelationProcessNode(
                        new("relation/query"),
                        relation,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(Edge("edge/query-return", "return"))),
                    new ReturnProcessNode(new("return"), Expr.Const("coordinated"))
                ]),
            definitions:
            [
                new(firstTransition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract),
                new(secondTransition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract),
                new(relation, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)
            ]);
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("command"));
        var host = new RecordingHost();
        var activation = Activation("activation/operations", ProcessActivationCause.Start);

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            activation,
            host);

        Assert.Equal(ProcessActivationDisposition.Completed, decision.Disposition);
        Assert.Equal(
            [firstTransition, secondTransition],
            host.Transitions.Select(static invocation => invocation.Definition));
        Assert.Equal(
            [ObservationValue.FromString("account/first"), ObservationValue.FromString("account/second")],
            host.Transitions.Select(static invocation => invocation.Subject.Value));
        var query = Assert.Single(host.Relations);
        Assert.Equal(relation, query.Definition);
        Assert.All(host.Transitions, static invocation => Assert.Equal(StringValue("command"), invocation.Input));
        Assert.Equal(StringValue("command"), query.Input);
        Assert.Equal([0L, 1L], host.Transitions.Select(static invocation => invocation.Occurrence));
        Assert.Equal(2L, query.Occurrence);
        Assert.Equal(new ExecutionNodeId("return"), decision.Evidence.SafePointNode);
        Assert.True(decision.State.Waits.IsEmpty);
        Assert.All(host.Transitions, invocation =>
        {
            Assert.Equal(activation.ObservedAtUtc, invocation.ObservedAtUtc);
            Assert.Same(activation.Context, invocation.Context);
        });
        Assert.Same(activation.Context, query.Context);
        Assert.Collection(
            Assert.Single(decision.State.Tokens).Bindings,
            binding =>
            {
                Assert.Equal(ProcessBindingIds.Input, binding.Binding);
                Assert.Equal(StringValue("command"), binding.Value);
            });
        Assert.Equal(StringValue("coordinated"), decision.State.Terminal.Detail?.Value);
    }

    [Fact]
    public void RepeatedSubjectSharesOnlyTheWrapperWithinOneActivation()
    {
        var transition = DefinitionReference("transition/apply", '1');
        var input = Expr.BoundValue(ProcessBindingIds.Input);
        InvokeTransitionProcessNode Call(string id, Expr subject, string next) =>
            new(new(id), transition, subject, input, new(Edge("edge/" + id, next)));
        var plan = Compile(Definition("first",
            Call("first", input, "second"),
            Call("second", input, "other"),
            Call("other", Expr.Const("account/1"), "number"),
            Call("number", Expr.Const(1L), "last"),
            Call("last", input, "return"),
            new ReturnProcessNode(new("return"), input)),
            definitions: [new(transition, ProcessDefinitionLinkKind.Transition, StringContract, StringContract)]);

        // A distinct string with the same text must not replace the exact input object.
        var text = new string("account/1".ToCharArray());
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue(text));
        PortableValue Run(string id)
        {
            var host = new RecordingHost();
            var decision = ProcessReferenceInterpreter.Activate(
                plan, initial, Activation(id, ProcessActivationCause.Start), host);
            Assert.Equal(ProcessActivationDisposition.Completed, decision.Disposition);
            Assert.Equal([0L, 1L, 2L, 3L, 4L], host.Transitions.Select(call => call.Occurrence));
            Assert.Equal(5, decision.Evidence.Trace.Count(item => item.Kind == ProcessTraceEventKind.OperationCompleted));
            var subjects = host.Transitions.Select(call => call.Subject).ToArray();
            Assert.Same(text, subjects[0].Value?.String);
            Assert.NotEqual(StringContract, subjects[0].Contract);
            Assert.Same(subjects[0], subjects[1]);
            Assert.Equal(subjects[0], subjects[2]);
            Assert.NotSame(subjects[0], subjects[2]);
            Assert.Equal(ObservationValue.FromInt64(1), subjects[3].Value);
            Assert.Same(text, subjects[4].Value?.String);
            return subjects[0];
        }

        Assert.NotSame(Run("first-activation"), Run("second-activation"));
    }

    [Fact]
    public void HostResultContractViolationProducesTheDedicatedStructuredDiagnostic()
    {
        var relation = DefinitionReference("relation/invalid-result", '5');
        ValueBindingId result = new("relation.result");
        var plan = Compile(
            Definition(
                "relation",
                [
                    new EvaluateRelationProcessNode(
                        new("relation"),
                        relation,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        new(
                            Edge("edge/relation-return", "return"),
                            new(result, StringContract))),
                    new ReturnProcessNode(new("return"), Expr.BoundValue(result))
                ]),
            definitions:
            [new(relation, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)]);
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/invalid-result", ProcessActivationCause.Start),
            InvalidResultHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Failed, decision.Disposition);
        Assert.Contains(
            decision.Diagnostics,
            static diagnostic => diagnostic.Code == ProcessExecutionDiagnosticCodes.ResultContractViolated);
    }

    [Fact]
    public void Timer_RemainsQuiescentBeforeItsDeadlineAndResumesWhenDue()
    {
        var dueAtUtc = StartedAtUtc.AddMinutes(5);
        var plan = Compile(Definition(
            "timer",
            [
                new TimerProcessNode(
                    new("timer"),
                    Expr.Const(ObservationValue.FromDateTimeOffset(dueAtUtc)),
                    Edge("edge/timer-return", "return")),
                new ReturnProcessNode(new("return"), Expr.Const("due"))
            ]));
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));

        var registered = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/timer-register", ProcessActivationCause.Start),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, registered.Disposition);
        var wait = Assert.Single(registered.State.Waits);
        Assert.True(wait.Active);
        Assert.Equal(ProcessWaitKind.Timer, wait.Kind);
        Assert.Equal(dueAtUtc, Assert.Single(wait.Timers).DueAtUtc);

        var early = ProcessReferenceInterpreter.Activate(
            plan,
            registered.State,
            Activation(
                "activation/timer-early",
                ProcessActivationCause.Timer,
                dueAtUtc.AddTicks(-1)),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Quiescent, early.Disposition);
        Assert.Equal(wait.Node, early.Evidence.SafePointNode);
        Assert.True(Assert.Single(early.State.Waits).Active);
        Assert.Equal(ExecutionTokenDisposition.Waiting, Assert.Single(early.State.Tokens).Disposition);

        var due = ProcessReferenceInterpreter.Activate(
            plan,
            early.State,
            Activation("activation/timer-due", ProcessActivationCause.Timer, dueAtUtc),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, due.Disposition);
        Assert.False(Assert.Single(due.State.Waits).Active);
        Assert.Equal(new ExecutionNodeId("return"), due.Evidence.SafePointNode);
        Assert.Equal(StringValue("due"), due.State.Terminal.Detail?.Value);
        Assert.Contains(
            due.Evidence.Trace,
            static item => item.Kind == ProcessTraceEventKind.WaitResolved
                           && item.Node == new ExecutionNodeId("timer"));
    }

    [Fact]
    public void AwaitMatch_EarlyInputsChooseOneWinnerDeterministicallyAndRemainDeduplicated()
    {
        var lowDocument = InteractionDocument(
            "interaction/event/low-priority",
            new DomainEventContractDefinition(StringSchema("low/v1")));
        var highDocument = InteractionDocument(
            "interaction/event/high-priority",
            new DomainEventContractDefinition(StringSchema("high/v1")));
        var contracts = Catalog(lowDocument, highDocument);
        DomainEventContractReference lowContract = new(Reference(lowDocument));
        DomainEventContractReference highContract = new(Reference(highDocument));
        var plan = Compile(
            Definition(
                "await",
                [
                    new AwaitMatchProcessNode(
                        new("await"),
                        ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                        [
                            new ProcessAwaitInteractionClause(
                                new("clause/low"),
                                lowContract,
                                new(new("await.low"), StringContract),
                                requestObligation: null,
                                guard: null,
                                priority: 1,
                                new(Edge("edge/low", "return-low"))),
                            new ProcessAwaitInteractionClause(
                                new("clause/high"),
                                highContract,
                                new(new("await.high"), StringContract),
                                requestObligation: null,
                                guard: null,
                                priority: 10,
                                new(Edge("edge/high", "return-high")))
                        ],
                        ProcessAwaitInputDisposition.Observe,
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.ReusePriorDisposition,
                        ProcessAwaitMissingTargetDisposition.DeadLetter,
                        TimeSpan.FromDays(7)),
                    new ReturnProcessNode(new("return-high"), Expr.Const("high")),
                    new ReturnProcessNode(new("return-low"), Expr.Const("low"))
                ]),
            contracts);
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));
        var target = new ProcessTokenInteractionTarget(
            initial.Continuation,
            Assert.Single(initial.Tokens).Id);
        var low = new DomainEventEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(plan, initial.Continuation, target.Token, "emission/a-low"),
            lowContract,
            StringValue("low-payload"));
        var high = new DomainEventEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(plan, initial.Continuation, target.Token, "emission/z-high"),
            highContract,
            StringValue("high-payload"));
        var activation = Activation(
            "activation/await",
            ProcessActivationCause.Interaction,
            inputs:
            [
                new(target, high),
                new(target, low)
            ]);

        var first = ProcessReferenceInterpreter.Activate(plan, initial, activation, RejectingHost.Instance);
        var replay = ProcessReferenceInterpreter.Activate(plan, initial, activation, RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, first.Disposition);
        Assert.Empty(first.State.BufferedInputs);
        var wait = Assert.Single(first.State.Waits);
        Assert.False(wait.Active);
        Assert.Equal(new ExecutionNodeId("clause/high"), wait.WinnerClause);
        Assert.Equal(high.Context.EmissionId, wait.WinnerInput);
        var superseded = first.State.InputReceipts.Single(receipt => receipt.Emission == low.Context.EmissionId);
        Assert.Equal(ProcessInputAdmissionDisposition.Observed, superseded.Disposition);
        Assert.Equal(ProcessInputAdmissionReason.Superseded, superseded.Reason);
        var consumed = first.State.InputReceipts.Single(receipt => receipt.Emission == high.Context.EmissionId);
        Assert.Equal(ProcessInputAdmissionDisposition.Consumed, consumed.Disposition);
        Assert.Equal(ProcessInputAdmissionReason.Consumed, consumed.Reason);
        Assert.Equal(2, first.InputAdmissions.Length);
        Assert.Equal(
            [
                (low.Context.EmissionId, ProcessInputAdmissionDisposition.Observed, ProcessInputAdmissionReason.Superseded),
                (high.Context.EmissionId, ProcessInputAdmissionDisposition.Consumed, ProcessInputAdmissionReason.Consumed)
            ],
            first.InputAdmissions
                .OrderBy(static receipt => receipt.Emission.Value, StringComparer.Ordinal)
                .Select(static receipt => (receipt.Emission, receipt.Disposition, receipt.Reason)));
        Assert.Equal(new ExecutionNodeId("return-high"), Assert.Single(first.State.Tokens).Node);
        var replayWait = Assert.Single(replay.State.Waits);
        Assert.Equal(wait.RegistrationId, replayWait.RegistrationId);
        Assert.Equal(wait.WinnerClause, replayWait.WinnerClause);
        Assert.Equal(wait.WinnerInput, replayWait.WinnerInput);
        Assert.Equal(
            first.State.InputReceipts.Select(static receipt => (receipt.Emission, receipt.Disposition, receipt.Reason)),
            replay.State.InputReceipts.Select(static receipt => (receipt.Emission, receipt.Disposition, receipt.Reason)));

        var conflictingPayload = ProcessReferenceInterpreter.Activate(
            plan,
            first.State,
            Activation(
                "activation/await-conflicting-payload",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs:
                [
                    new(
                        target,
                        new DomainEventEnvelope(
                            InteractionEnvelope.CurrentSchemaVersion,
                            high.Context,
                            high.Contract,
                            StringValue("different-payload")))
                ]),
            RejectingHost.Instance);

        Assert.Equal(
            ProcessInputAdmissionDisposition.IdentityConflict,
            Assert.Single(conflictingPayload.InputAdmissions).Disposition);
        Assert.Equal(
            ProcessInputAdmissionReason.IdentityConflict,
            Assert.Single(conflictingPayload.InputAdmissions).Reason);
        Assert.Contains(
            conflictingPayload.Diagnostics,
            static diagnostic => diagnostic.Code == ProcessExecutionDiagnosticCodes.InputIdentityConflict);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            conflictingPayload.State.InputReceipts.Single(
                receipt => receipt.Emission == high.Context.EmissionId).Disposition);

        var conflictingTarget = ProcessReferenceInterpreter.Activate(
            plan,
            first.State,
            Activation(
                "activation/await-conflicting-target",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs:
                [
                    new(
                        new ProcessTokenInteractionTarget(
                            first.State.Continuation,
                            new("process-token/conflicting")),
                        high)
                ]),
            RejectingHost.Instance);

        Assert.Equal(
            ProcessInputAdmissionDisposition.IdentityConflict,
            Assert.Single(conflictingTarget.InputAdmissions).Disposition);
        Assert.Equal(
            ProcessInputAdmissionReason.IdentityConflict,
            Assert.Single(conflictingTarget.InputAdmissions).Reason);

        var duplicate = ProcessReferenceInterpreter.Activate(
            plan,
            first.State,
            Activation(
                "activation/await-duplicate",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs: [new(target, high)]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, duplicate.Disposition);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            Assert.Single(duplicate.InputAdmissions).Disposition);
        Assert.Equal(ProcessInputAdmissionReason.Duplicate, Assert.Single(duplicate.InputAdmissions).Reason);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            duplicate.State.InputReceipts.Single(receipt => receipt.Emission == high.Context.EmissionId).Disposition);
        Assert.Equal(StringValue("high"), duplicate.State.Terminal.Detail?.Value);
    }

    [Fact]
    public void AwaitMatch_AppliesStaleAndMissingTargetPoliciesWithoutStrandingInputs()
    {
        var awaitedDocument = InteractionDocument(
            "interaction/event/awaited",
            new DomainEventContractDefinition(StringSchema("awaited/v1")));
        var unrelatedDocument = InteractionDocument(
            "interaction/event/unrelated",
            new DomainEventContractDefinition(StringSchema("unrelated/v1")));
        DomainEventContractReference awaitedContract = new(Reference(awaitedDocument));
        DomainEventContractReference unrelatedContract = new(Reference(unrelatedDocument));
        var plan = Compile(
            Definition(
                "await",
                [
                    new AwaitMatchProcessNode(
                        new("await"),
                        ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                        [
                            new ProcessAwaitInteractionClause(
                                new("clause/awaited"),
                                awaitedContract,
                                new(new("await.input"), StringContract),
                                requestObligation: null,
                                Expr.Const(false),
                                priority: 0,
                                new(Edge("edge/awaited-return", "return")))
                        ],
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.Observe,
                        ProcessAwaitInputDisposition.ReusePriorDisposition,
                        ProcessAwaitMissingTargetDisposition.DeadLetter,
                        TimeSpan.FromDays(7)),
                    new ReturnProcessNode(new("return"), Expr.Const("unexpected"))
                ]),
            Catalog(awaitedDocument, unrelatedDocument));
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));
        var registered = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/await-register", ProcessActivationCause.Start),
            RejectingHost.Instance);
        var token = Assert.Single(registered.State.Tokens);
        var target = new ProcessTokenInteractionTarget(registered.State.Continuation, token.Id);
        var awaited = new DomainEventEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(plan, registered.State.Continuation, token.Id, "emission/a-awaited"),
            awaitedContract,
            StringValue("guard-false"));
        var unrelated = new DomainEventEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(plan, registered.State.Continuation, token.Id, "emission/z-unrelated"),
            unrelatedContract,
            StringValue("no-clause"));

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            registered.State,
            Activation(
                "activation/await-policies",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs: [new(target, unrelated), new(target, awaited)]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Quiescent, decision.Disposition);
        Assert.True(Assert.Single(decision.State.Waits).Active);
        Assert.Empty(decision.State.BufferedInputs);
        Assert.Equal(2, decision.InputAdmissions.Length);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Observed,
            decision.InputAdmissions.Single(receipt => receipt.Emission == awaited.Context.EmissionId).Disposition);
        Assert.Equal(
            ProcessInputAdmissionReason.Stale,
            decision.InputAdmissions.Single(receipt => receipt.Emission == awaited.Context.EmissionId).Reason);
        Assert.Equal(
            ProcessInputAdmissionDisposition.DeadLettered,
            decision.InputAdmissions.Single(receipt => receipt.Emission == unrelated.Context.EmissionId).Disposition);
        Assert.Equal(
            ProcessInputAdmissionReason.MissingTarget,
            decision.InputAdmissions.Single(receipt => receipt.Emission == unrelated.Context.EmissionId).Reason);
    }

    [Fact]
    public void AwaitMatch_GuardEvaluationFailureReturnsStructuredFailedState()
    {
        ValueContract integer = new(new ScalarTypeRef(ScalarTypeKind.Int64));
        var eventDocument = InteractionDocument(
            "interaction/event/division-guard",
            new DomainEventContractDefinition(new(integer, new("division-guard/v1"))));
        DomainEventContractReference eventContract = new(Reference(eventDocument));
        ValueBindingId inputBinding = new("await.divisor");
        var plan = Compile(
            Definition(
                "await",
                [
                    new AwaitMatchProcessNode(
                        new("await"),
                        ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                        [
                            new ProcessAwaitInteractionClause(
                                new("clause/division"),
                                eventContract,
                                new(inputBinding, integer),
                                requestObligation: null,
                                Expr.Eq(
                                    Expr.Div(
                                        Expr.Const(ObservationValue.FromInt64(1)),
                                        Expr.BoundValue(inputBinding)),
                                    Expr.Const(ObservationValue.FromInt64(1))),
                                priority: 0,
                                new(Edge("edge/return", "return")))
                        ],
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.Reject,
                        ProcessAwaitInputDisposition.ReusePriorDisposition,
                        ProcessAwaitMissingTargetDisposition.Reject,
                        TimeSpan.FromDays(1)),
                    new ReturnProcessNode(new("return"), Expr.Const("unexpected"))
                ]),
            Catalog(eventDocument));
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("input"));
        var registered = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation("activation/guard-register", ProcessActivationCause.Start),
            RejectingHost.Instance);
        var token = Assert.Single(registered.State.Tokens);
        var target = new ProcessTokenInteractionTarget(registered.State.Continuation, token.Id);
        var input = new DomainEventEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(plan, registered.State.Continuation, token.Id, "emission/null-guard"),
            eventContract,
            PortableValue.Concrete(integer, ObservationValue.FromInt64(0)));

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            registered.State,
            Activation(
                "activation/guard-failure",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs: [new(target, input)]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Failed, decision.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Failed, decision.State.Terminal.Kind);
        Assert.Equal(ExecutionTokenDisposition.Failed, Assert.Single(decision.State.Tokens).Disposition);
        Assert.False(Assert.Single(decision.State.Waits).Active);
        Assert.Contains(
            decision.Diagnostics,
            static diagnostic => diagnostic.Code == ProcessExecutionDiagnosticCodes.ExpressionFailed);
    }

    [Fact]
    public void Request_EmitsOneStableObligationAndAnExactReplyResumesItsOutcomeBranch()
    {
        var requestDefinition = new RequestContractDefinition(
            StringSchema("request/v1"),
            new RequestResponseObligation(
                [
                    new RequestResultDefinition(new("accepted"), StringSchema("accepted/v1")),
                    new RequestFailureDefinition(new("rejected"), StringSchema("rejected/v1"))
                ],
                RequestOptionalTerminalSemantics.Unsupported,
                RequestOptionalTerminalSemantics.Unsupported,
                RequestResultDisposition.Observe,
                RequestResultDisposition.Reject,
                RequestResultDisposition.ReusePriorDisposition,
                RequestRetrySemantics.StableIdentity,
                RequestResolutionSemantics.Reconcile,
                RequestResolutionSemantics.Escalate,
                TimeSpan.FromDays(30)));
        var requestDocument = InteractionDocument(
            "interaction/request/review",
            requestDefinition);
        RequestContractReference requestContract = new(Reference(requestDocument));
        var replyDocument = InteractionDocument(
            "interaction/reply/review-accepted",
            new ReplyContractDefinition(requestContract, new("accepted")));
        ReplyContractReference replyContract = new(Reference(replyDocument));
        var unrelatedRequestDocument = InteractionDocument(
            "interaction/request/unrelated",
            requestDefinition);
        RequestContractReference unrelatedRequestContract = new(Reference(unrelatedRequestDocument));
        var unrelatedReplyDocument = InteractionDocument(
            "interaction/reply/unrelated-accepted",
            new ReplyContractDefinition(unrelatedRequestContract, new("accepted")));
        ReplyContractReference unrelatedReplyContract = new(Reference(unrelatedReplyDocument));
        var contracts = Catalog(
            requestDocument,
            replyDocument,
            unrelatedRequestDocument,
            unrelatedReplyDocument);
        ValueBindingId accepted = new("request.accepted");
        ValueBindingId rejected = new("request.rejected");
        var plan = Compile(
            Definition(
                "request",
                [
                    new RequestProcessNode(
                        new("request"),
                        requestContract,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        [
                            new(
                                new("outcome/accepted"),
                                new("accepted"),
                                new(
                                    Edge("edge/accepted", "return"),
                                    new(accepted, StringContract))),
                            new(
                                new("outcome/rejected"),
                                new("rejected"),
                                new(
                                    Edge("edge/rejected", "fail"),
                                    new(rejected, StringContract)))
                        ]),
                    new ReturnProcessNode(new("return"), Expr.BoundValue(accepted)),
                    new FailProcessNode(new("fail"), Expr.BoundValue(rejected))
                ]),
            contracts);
        var initial = ProcessReferenceInterpreter.Create(plan, Continuation(), StringValue("review-case/1"));

        var requestActivation = Activation("activation/request", ProcessActivationCause.Start);
        var requested = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            requestActivation,
            RejectingHost.Instance);
        var requestReplay = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            requestActivation,
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, requested.Disposition);
        var request = Assert.IsType<RequestEnvelope>(Assert.Single(requested.Emissions));
        var token = Assert.Single(requested.State.Tokens);
        var requestWait = Assert.Single(requested.State.Waits);
        Assert.Equal(
            new ProcessTokenInteractionTarget(
                requested.State.Continuation,
                token.Id,
                requestWait.RegistrationId),
            request.ResponseTarget);
        Assert.Equal(request.Context.EmissionId, Assert.Single(requested.State.OutstandingRequests).Emission);
        var replayRequest = Assert.IsType<RequestEnvelope>(Assert.Single(requestReplay.Emissions));
        Assert.Equal(request.Context.EmissionId, replayRequest.Context.EmissionId);
        Assert.Equal(request.Context.IdempotencyKey, replayRequest.Context.IdempotencyKey);
        Assert.True(requestWait.Active);

        var cancelled = ProcessReferenceInterpreter.Activate(
            plan,
            requested.State,
            Activation(
                "activation/request-cancel",
                ProcessActivationCause.Control,
                StartedAtUtc.AddSeconds(30),
                new ProcessCancellationIntent(
                    requested.State.Continuation.ProcessAttemptId,
                    new("operator.cancel"))),
            RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Cancelled, cancelled.Disposition);
        Assert.Empty(cancelled.State.OutstandingRequests);
        Assert.False(Assert.Single(cancelled.State.Waits).Active);

        var reply = new ReplyEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(
                plan,
                requested.State.Continuation,
                token.Id,
                "emission/reply-accepted",
                request.Context.EmissionId),
            replyContract,
            request.Context.EmissionId,
            new RequestResultOutcome(new("accepted"), StringValue("accepted-by-reviewer")));
        var invalidReply = new ReplyEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            IncomingContext(
                plan,
                requested.State.Continuation,
                token.Id,
                "emission/a-reply-invalid",
                request.Context.EmissionId),
            unrelatedReplyContract,
            request.Context.EmissionId,
            new RequestResultOutcome(new("accepted"), StringValue("wrong-request")));
        var completed = ProcessReferenceInterpreter.Activate(
            plan,
            requested.State,
            Activation(
                "activation/reply",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs:
                [
                    new(
                        new ProcessTokenInteractionTarget(requested.State.Continuation, token.Id),
                        invalidReply),
                    new(
                        new ProcessTokenInteractionTarget(requested.State.Continuation, token.Id),
                        reply)
                ]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Completed, completed.Disposition);
        Assert.Empty(completed.State.OutstandingRequests);
        var completedWait = Assert.Single(completed.State.Waits);
        Assert.False(completedWait.Active);
        Assert.Equal(new ExecutionNodeId("outcome/accepted"), completedWait.WinnerClause);
        Assert.Equal(reply.Context.EmissionId, completedWait.WinnerInput);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            completed.State.InputReceipts.Single(receipt => receipt.Emission == reply.Context.EmissionId).Disposition);
        Assert.Equal(2, completed.InputAdmissions.Length);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Rejected,
            completed.InputAdmissions.Single(
                receipt => receipt.Emission == invalidReply.Context.EmissionId).Disposition);
        Assert.Equal(
            ProcessInputAdmissionDisposition.Consumed,
            completed.InputAdmissions.Single(receipt => receipt.Emission == reply.Context.EmissionId).Disposition);
        Assert.Equal(StringValue("accepted-by-reviewer"), completed.State.Terminal.Detail?.Value);
    }

    [Fact]
    public void CancellationIntent_IsAppliedAtTheActivationSafePointBeforeNodeExecution()
    {
        var plan = Compile(Definition(
            "return",
            [new ReturnProcessNode(new("return"), Expr.Const("must-not-run"))]));
        var continuation = Continuation();
        var initial = ProcessReferenceInterpreter.Create(plan, continuation, StringValue("input"));
        var cancellation = new ProcessCancellationIntent(
            continuation.ProcessAttemptId,
            new("operator.cancel"));

        var decision = ProcessReferenceInterpreter.Activate(
            plan,
            initial,
            Activation(
                "activation/cancel",
                ProcessActivationCause.Control,
                cancellation: cancellation),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Cancelled, decision.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, decision.State.Terminal.Kind);
        Assert.Equal(ExecutionTokenDisposition.Cancelled, Assert.Single(decision.State.Tokens).Disposition);
        Assert.DoesNotContain(
            decision.Evidence.Trace,
            static item => item.Kind == ProcessTraceEventKind.NodeEntered);
        Assert.Contains(
            decision.Evidence.Trace,
            static item => item.Kind == ProcessTraceEventKind.CancellationApplied);
    }

    [Fact]
    public void AuthoredCancellationFinalizer_RequiresExactAcknowledgementBeforeCancellationCompletes()
    {
        var fixture = CreateCancellationFinalizerFixture();
        var continuation = Continuation();
        var initial = ProcessReferenceInterpreter.Create(
            fixture.Plan,
            continuation,
            StringValue("training-run/42"));
        var intent = new ProcessCancellationIntent(
            continuation.ProcessAttemptId,
            new("operator.cancel"),
            new("command/cancel-training-run-42"));

        var started = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            initial,
            Activation(
                "activation/cancel-finalized",
                ProcessActivationCause.Control,
                cancellation: intent),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, started.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.None, started.State.Terminal.Kind);
        Assert.Equal(
            ProcessCancellationFinalizationPhase.FinalizerActive,
            started.State.CancellationFinalization?.Phase);
        Assert.Equal(ExecutionTokenDisposition.Cancelled, started.State.Tokens.Single(
            token => token.Node.Value == "return").Disposition);
        var finalizerToken = started.State.Tokens.Single(token => token.Node.Value == "cancel/finalize");
        Assert.Equal(ExecutionTokenDisposition.Waiting, finalizerToken.Disposition);
        var request = Assert.IsType<RequestEnvelope>(Assert.Single(started.Emissions));
        var child = Assert.Single(started.State.Children);
        Assert.Equal(ProcessChildPurpose.Compensation, child.Purpose);
        Assert.Equal(ProcessChildCancellationPolicy.Propagate, child.Cancellation);
        var startedValidation = ProcessContinuationValidator.Validate(fixture.Plan, started.State);
        Assert.True(startedValidation.IsValid, FormatDiagnostics(startedValidation));
        var options = InteractionEnvelopeJsonSerializer.CreateOptions();
        var startedJson = JsonSerializer.Serialize(started.State, options);
        var restoredStarted = Assert.IsType<ProcessContinuationState>(
            JsonSerializer.Deserialize<ProcessContinuationState>(startedJson, options));
        Assert.Equal(startedJson, JsonSerializer.Serialize(restoredStarted, options));
        Assert.True(
            ProcessContinuationValidator.Validate(fixture.Plan, restoredStarted).IsValid,
            FormatDiagnostics(ProcessContinuationValidator.Validate(fixture.Plan, restoredStarted)));

        var acknowledgement = PortableValue.Concrete(
            ProcessCancellationFinalizationContracts.Acknowledgement,
            ObservationValue.FromObject(new Dictionary<string, ObservationValue>(StringComparer.Ordinal)
            {
                ["attemptId"] = ObservationValue.FromString(continuation.ProcessAttemptId.Value)
            }));
        var reply = new ReplyEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            new(
                new("emission/finalizer-acknowledged"),
                new ProcessInteractionOrigin(
                    child.Process,
                    child.Node,
                    child.Continuation,
                    new("activation/finalizer-child"),
                    child.Token),
                new("correlation/reference-interpreter-tests"),
                request.Context.EmissionId,
                new("authority/tests", "tenant/cohesive"),
                new("idempotency/finalizer-acknowledged"),
                ordering: null,
                new(
                    InteractionDurabilityDemand.Durable,
                    InteractionVisibilityDemand.AfterOriginCommit),
                Provenance()),
            fixture.CompletedReply,
            request.Context.EmissionId,
            new RequestResultOutcome(fixture.Mapping.Completed, acknowledgement));
        var completed = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            restoredStarted,
            Activation(
                "activation/finalizer-acknowledged",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs:
                [
                    new(
                        Assert.IsType<ProcessTokenInteractionTarget>(request.ResponseTarget),
                        reply)
                ]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Cancelled, completed.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, completed.State.Terminal.Kind);
        Assert.Equal(
            ProcessCancellationFinalizationPhase.Acknowledged,
            completed.State.CancellationFinalization?.Phase);
        Assert.Equal(ProcessChildDisposition.Completed, Assert.Single(completed.State.Children).Disposition);
        var completedValidation = ProcessContinuationValidator.Validate(fixture.Plan, completed.State);
        Assert.True(completedValidation.IsValid, FormatDiagnostics(completedValidation));
        Assert.Contains(
            completed.Evidence.Trace,
            static item => item.Kind == ProcessTraceEventKind.CancellationFinalizerResolved);
    }

    [Fact]
    public void AuthoredCancellationFinalizer_WrongAttemptAcknowledgementFailsExplicitly()
    {
        var fixture = CreateCancellationFinalizerFixture();
        var continuation = Continuation();
        var initial = ProcessReferenceInterpreter.Create(fixture.Plan, continuation, StringValue("training-run/42"));
        var started = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            initial,
            Activation(
                "activation/cancel-finalizer-failure",
                ProcessActivationCause.Control,
                cancellation: new(
                    continuation.ProcessAttemptId,
                    new("operator.cancel"),
                    new("command/cancel-finalizer-failure"))),
            RejectingHost.Instance);
        var request = Assert.IsType<RequestEnvelope>(Assert.Single(started.Emissions));
        var child = Assert.Single(started.State.Children);
        var wrongAcknowledgement = PortableValue.Concrete(
            ProcessCancellationFinalizationContracts.Acknowledgement,
            ObservationValue.FromObject(new Dictionary<string, ObservationValue>(StringComparer.Ordinal)
            {
                ["attemptId"] = ObservationValue.FromString("process-attempt/other")
            }));
        var reply = new ReplyEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            new(
                new("emission/finalizer-wrong-acknowledgement"),
                new ProcessInteractionOrigin(
                    child.Process,
                    child.Node,
                    child.Continuation,
                    new("activation/finalizer-child-failure"),
                    child.Token),
                new("correlation/reference-interpreter-tests"),
                request.Context.EmissionId,
                new("authority/tests", "tenant/cohesive"),
                new("idempotency/finalizer-wrong-acknowledgement"),
                ordering: null,
                new(
                    InteractionDurabilityDemand.Durable,
                    InteractionVisibilityDemand.AfterOriginCommit),
                Provenance()),
            fixture.CompletedReply,
            request.Context.EmissionId,
            new RequestResultOutcome(fixture.Mapping.Completed, wrongAcknowledgement));

        var failed = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            started.State,
            Activation(
                "activation/finalizer-wrong-acknowledgement",
                ProcessActivationCause.Interaction,
                StartedAtUtc.AddMinutes(1),
                inputs:
                [
                    new(
                        Assert.IsType<ProcessTokenInteractionTarget>(request.ResponseTarget),
                        reply)
                ]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Failed, failed.Disposition);
        Assert.Equal(ExecutionTerminalOutcomeKind.Failed, failed.State.Terminal.Kind);
        Assert.Equal(ProcessCancellationFinalizationPhase.Failed, failed.State.CancellationFinalization?.Phase);
        Assert.Contains(
            failed.Diagnostics,
            static diagnostic => diagnostic.Code == ProcessExecutionDiagnosticCodes.AuthoredFailure);
        var failedValidation = ProcessContinuationValidator.Validate(fixture.Plan, failed.State);
        Assert.True(failedValidation.IsValid, FormatDiagnostics(failedValidation));
    }

    [Fact]
    public void AuthoredCancellationFinalizer_WaitsForExactPropagatedChildClosure()
    {
        var fixture = CreatePropagatedChildCancellationFinalizerFixture();
        var continuation = Continuation();
        var initial = ProcessReferenceInterpreter.Create(
            fixture.Plan,
            continuation,
            StringValue("training-run/42"));
        var childActive = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            initial,
            Activation("activation/start-propagated-child", ProcessActivationCause.Start),
            RejectingHost.Instance);
        var ordinaryChild = Assert.Single(childActive.State.Children);
        Assert.Equal(ProcessChildDisposition.Active, ordinaryChild.Disposition);

        var cancellation = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            childActive.State,
            Activation(
                "activation/cancel-propagated-child",
                ProcessActivationCause.Control,
                StartedAtUtc.AddMinutes(1),
                cancellation: new(
                    continuation.ProcessAttemptId,
                    new("operator.cancel"),
                    new("command/cancel-propagated-child"))),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.Quiescent, cancellation.Disposition);
        Assert.Empty(cancellation.Emissions);
        Assert.Equal(
            ProcessCancellationFinalizationPhase.WaitingForPropagatedChildren,
            cancellation.State.CancellationFinalization?.Phase);
        var cancellationRequested = Assert.Single(cancellation.State.Children);
        Assert.Equal(ProcessChildDisposition.CancellationRequested, cancellationRequested.Disposition);
        var intent = Assert.Single(ProcessChildCancellationIntents.Project(cancellation.State));
        Assert.Equal(cancellationRequested.Continuation, intent.ChildContinuation);

        var closure = new ProcessChildCancellationClosure(
            intent.IntentId,
            intent.ChildContinuation,
            ExecutionTerminalOutcomeKind.Cancelled,
            StartedAtUtc.AddMinutes(2));
        var finalizerStarted = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            cancellation.State,
            Activation(
                "activation/propagated-child-closed",
                ProcessActivationCause.Control,
                StartedAtUtc.AddMinutes(2),
                childCancellationClosures: [closure]),
            RejectingHost.Instance);

        Assert.Equal(ProcessActivationDisposition.DurableCut, finalizerStarted.Disposition);
        Assert.Equal(
            ProcessCancellationFinalizationPhase.FinalizerActive,
            finalizerStarted.State.CancellationFinalization?.Phase);
        Assert.Single(finalizerStarted.Emissions);
        var settled = finalizerStarted.State.Children.Single(child => child.Node.Value == "child/run");
        Assert.Equal(ProcessChildDisposition.CancellationSettled, settled.Disposition);
        Assert.Equal(closure, settled.CancellationClosure);
        Assert.Equal(
            ProcessChildDisposition.Active,
            finalizerStarted.State.Children.Single(child => child.Node.Value == "cancel/finalize").Disposition);
        Assert.Empty(ProcessChildCancellationIntents.Project(finalizerStarted.State));
        Assert.True(
            ProcessContinuationValidator.Validate(fixture.Plan, finalizerStarted.State).IsValid,
            FormatDiagnostics(ProcessContinuationValidator.Validate(fixture.Plan, finalizerStarted.State)));
        var options = InteractionEnvelopeJsonSerializer.CreateOptions();
        var finalizerStartedJson = JsonSerializer.Serialize(finalizerStarted.State, options);
        var restoredFinalizerStarted = Assert.IsType<ProcessContinuationState>(
            JsonSerializer.Deserialize<ProcessContinuationState>(finalizerStartedJson, options));
        Assert.Equal(finalizerStartedJson, JsonSerializer.Serialize(restoredFinalizerStarted, options));
        Assert.True(
            ProcessContinuationValidator.Validate(fixture.Plan, restoredFinalizerStarted).IsValid,
            FormatDiagnostics(ProcessContinuationValidator.Validate(fixture.Plan, restoredFinalizerStarted)));

        var conflict = ProcessReferenceInterpreter.Activate(
            fixture.Plan,
            restoredFinalizerStarted,
            Activation(
                "activation/propagated-child-conflict",
                ProcessActivationCause.Control,
                StartedAtUtc.AddMinutes(3),
                childCancellationClosures:
                [
                    new(
                        closure.IntentId,
                        closure.ChildContinuation,
                        ExecutionTerminalOutcomeKind.Failed,
                        StartedAtUtc.AddMinutes(3))
                ]),
            RejectingHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Rejected, conflict.Disposition);
        Assert.Contains(conflict.Diagnostics, static diagnostic =>
            diagnostic.Code == ProcessExecutionDiagnosticCodes.InputIdentityConflict);
    }

    static CancellationFinalizerFixture CreateCancellationFinalizerFixture()
    {
        var finalizerInput = ProcessCancellationFinalizationContracts.Input(StringContract);
        var mapping = new ProcessChildOutcomeMapping(
            new("completed"),
            new("failed"),
            new("cancelled"),
            new("terminated"));
        var requestDocument = InteractionDocument(
            "interaction/request/cancellation-finalizer",
            new RequestContractDefinition(
                new(finalizerInput, new("cancellation-finalizer-input/v1")),
                new RequestResponseObligation(
                    [
                        new RequestResultDefinition(
                            mapping.Completed,
                            new(
                                ProcessCancellationFinalizationContracts.Acknowledgement,
                                new("cancellation-acknowledgement/v1"))),
                        new RequestFailureDefinition(mapping.Failed, StringSchema("finalizer-failed/v1")),
                        new RequestFailureDefinition(mapping.Cancelled, StringSchema("finalizer-cancelled/v1")),
                        new RequestFailureDefinition(mapping.Terminated, StringSchema("finalizer-terminated/v1"))
                    ],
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
        var completedReplyDocument = InteractionDocument(
            "interaction/reply/cancellation-finalizer-completed",
            new ReplyContractDefinition(request, mapping.Completed));
        ReplyContractReference completedReply = new(Reference(completedReplyDocument));
        var contracts = Catalog(requestDocument, completedReplyDocument);
        var finalizerProcess = DefinitionReference("process/cancellation-finalizer", 'f');
        var plan = Compile(
            Definition(
                "return",
                [
                    new ReturnProcessNode(new("return"), Expr.Const("must-not-run")),
                    new CancellationFinalizerProcessNode(
                        new("cancel/finalize"),
                        finalizerProcess,
                        request,
                        mapping)
                ]),
            contracts,
            [new(
                finalizerProcess,
                ProcessDefinitionLinkKind.Process,
                finalizerInput,
                ProcessCancellationFinalizationContracts.Acknowledgement,
                [],
                ProcessRecoveryPolicy.ContinueAttempt)]);
        return new(plan, completedReply, mapping);
    }

    static PropagatedCancellationFixture CreatePropagatedChildCancellationFinalizerFixture()
    {
        var mapping = new ProcessChildOutcomeMapping(
            new("completed"),
            new("failed"),
            new("cancelled"),
            new("terminated"));
        var childRequestDocument = InteractionDocument(
            "interaction/request/cancellable-child",
            new RequestContractDefinition(
                new(StringContract, new("cancellable-child-input/v1")),
                new RequestResponseObligation(
                    [
                        new RequestResultDefinition(mapping.Completed, StringSchema("cancellable-child-result/v1")),
                        new RequestFailureDefinition(mapping.Failed, StringSchema("cancellable-child-failed/v1")),
                        new RequestFailureDefinition(mapping.Cancelled, StringSchema("cancellable-child-cancelled/v1")),
                        new RequestFailureDefinition(mapping.Terminated, StringSchema("cancellable-child-terminated/v1"))
                    ],
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestResultDisposition.Observe,
                    RequestResultDisposition.Reject,
                    RequestResultDisposition.ReusePriorDisposition,
                    RequestRetrySemantics.StableIdentity,
                    RequestResolutionSemantics.Reconcile,
                    RequestResolutionSemantics.Escalate,
                    TimeSpan.FromDays(30))));
        RequestContractReference childRequest = new(Reference(childRequestDocument));
        var finalizerInput = ProcessCancellationFinalizationContracts.Input(StringContract);
        var finalizerRequestDocument = InteractionDocument(
            "interaction/request/cancellation-finalizer-after-child",
            new RequestContractDefinition(
                new(finalizerInput, new("cancellation-finalizer-after-child-input/v1")),
                new RequestResponseObligation(
                    [
                        new RequestResultDefinition(
                            mapping.Completed,
                            new(
                                ProcessCancellationFinalizationContracts.Acknowledgement,
                                new("cancellation-finalizer-after-child-acknowledgement/v1"))),
                        new RequestFailureDefinition(mapping.Failed, StringSchema("finalizer-after-child-failed/v1")),
                        new RequestFailureDefinition(mapping.Cancelled, StringSchema("finalizer-after-child-cancelled/v1")),
                        new RequestFailureDefinition(mapping.Terminated, StringSchema("finalizer-after-child-terminated/v1"))
                    ],
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestOptionalTerminalSemantics.Unsupported,
                    RequestResultDisposition.Observe,
                    RequestResultDisposition.Reject,
                    RequestResultDisposition.ReusePriorDisposition,
                    RequestRetrySemantics.StableIdentity,
                    RequestResolutionSemantics.Reconcile,
                    RequestResolutionSemantics.Escalate,
                    TimeSpan.FromDays(30))));
        RequestContractReference finalizerRequest = new(Reference(finalizerRequestDocument));
        var childProcess = DefinitionReference("process/cancellable-child", 'e');
        var finalizerProcess = DefinitionReference("process/cancellation-finalizer-after-child", 'f');
        var terminalOutcomes = new[]
        {
            new ProcessRequestOutcomeBranch(
                new("child/completed"),
                mapping.Completed,
                new(Edge("edge/child-completed", "return"))),
            new ProcessRequestOutcomeBranch(
                new("child/failed"),
                mapping.Failed,
                new(Edge("edge/child-failed", "fail"))),
            new ProcessRequestOutcomeBranch(
                new("child/cancelled"),
                mapping.Cancelled,
                new(Edge("edge/child-cancelled", "fail"))),
            new ProcessRequestOutcomeBranch(
                new("child/terminated"),
                mapping.Terminated,
                new(Edge("edge/child-terminated", "fail")))
        };
        var plan = Compile(
            Definition(
                "child/run",
                [
                    new InvokeProcessProcessNode(
                        new("child/run"),
                        childProcess,
                        childRequest,
                        mapping,
                        Expr.BoundValue(ProcessBindingIds.Input),
                        ProcessChildPurpose.Work,
                        ProcessChildCancellationPolicy.Propagate,
                        [.. terminalOutcomes]),
                    new ReturnProcessNode(new("return"), Expr.Const("done")),
                    new FailProcessNode(new("fail"), Expr.Const("failed")),
                    new CancellationFinalizerProcessNode(
                        new("cancel/finalize"),
                        finalizerProcess,
                        finalizerRequest,
                        mapping)
                ]),
            Catalog(childRequestDocument, finalizerRequestDocument),
            [
                new(
                    childProcess,
                    ProcessDefinitionLinkKind.Process,
                    StringContract,
                    StringContract,
                    [],
                    ProcessRecoveryPolicy.ContinueAttempt),
                new(
                    finalizerProcess,
                    ProcessDefinitionLinkKind.Process,
                    finalizerInput,
                    ProcessCancellationFinalizationContracts.Acknowledgement,
                    [],
                    ProcessRecoveryPolicy.ContinueAttempt)
            ]);
        return new(plan);
    }

    static CompiledProcessPlan Compile(
        CanonicalProcessDefinition definition,
        InteractionContractCatalog? contracts = null,
        ImmutableArray<ProcessDefinitionLink> definitions = default)
    {
        var result = CompileResult(definition, contracts, definitions);
        return Assert.IsType<CompiledProcessPlan>(result.Plan);
    }

    static ProcessCompilationResult CompileResult(
        CanonicalProcessDefinition definition,
        InteractionContractCatalog? contracts = null,
        ImmutableArray<ProcessDefinitionLink> definitions = default)
    {
        var document = ProcessDefinitionDocuments.Create(
            new("process/reference-interpreter-tests"),
            new("revision/1"),
            definition,
            Provenance());
        var result = ProcessStaticCompiler.Compile(
            document,
            new ProcessDefinitionValidationContext(
                definitions: definitions.IsDefault ? null : definitions,
                interactionContracts: contracts));
        Assert.True(result.IsSuccessful, FormatDiagnostics(result.Validation));
        return result;
    }

    static ExecutionStatus RuntimeStatus(
        CompiledProcessPlan plan,
        ProcessContinuationIdentity continuation,
        DateTimeOffset observedAtUtc) => new(
        schemaVersion: ExecutionStatus.CurrentSchemaVersion,
        definition: plan.DefinitionReference,
        processInstanceId: continuation.ProcessInstanceId,
        controlRevision: ProcessControlRevision.Initial,
        controlMode: ProcessControlMode.Running,
        attempts:
        [
            new(
                attemptId: continuation.ProcessAttemptId,
                startedAtUtc: observedAtUtc,
                endedAtUtc: null,
                disposition: ExecutionAttemptDisposition.Current,
                phase: ProcessControlExecutionPhase.Ready,
                completedActivationCount: 0)
        ],
        activeActivation: null,
        runtime: ExecutionRuntimeStatusDetails.Unknown,
        terminalOutcome: ExecutionTerminalOutcome.None,
        createdAtUtc: observedAtUtc,
        updatedAtUtc: observedAtUtc);

    static CanonicalProcessDefinition Definition(
        string entry,
        params ReadOnlySpan<CanonicalProcessNode> nodes) => new(
        StringContract,
        StringContract,
        new(entry),
        [.. nodes],
        ProcessRecoveryPolicy.ContinueAttempt);

    static ProcessJoinPolicy JoinAll() => new(
        ProcessJoinMode.All,
        requiredCount: 0,
        ProcessJoinFailurePolicy.FailFast,
        ProcessJoinCancellationPolicy.AwaitRemaining,
        ProcessJoinCompletionOrder.Unobservable,
        ProcessJoinTieBreak.BranchIdentity);

    static ProcessContinuationIdentity Continuation() => new(
        new("process-instance/reference-interpreter-tests"),
        new("process-attempt/1"));

    static ProcessActivation Activation(
        string id,
        ProcessActivationCause cause,
        DateTimeOffset? observedAtUtc = null,
        ProcessCancellationIntent? cancellation = null,
        ImmutableArray<ProcessActivationInput> inputs = default,
        ImmutableArray<ProcessChildCancellationClosure> childCancellationClosures = default) => new(
        new(id),
        cause,
        observedAtUtc ?? StartedAtUtc,
        new(
            new("authority/tests", "tenant/cohesive"),
            new("correlation/reference-interpreter-tests"),
            new(
                InteractionDurabilityDemand.Durable,
                InteractionVisibilityDemand.AfterOriginCommit),
            Provenance()),
        inputs,
        cancellation: cancellation,
        admissionOperatingPoints: default,
        childCancellationClosures: childCancellationClosures);

    static InteractionEnvelopeContext IncomingContext(
        CompiledProcessPlan plan,
        ProcessContinuationIdentity continuation,
        TokenId token,
        string emission,
        EmissionId? causation = null) => new(
        new(emission),
        new ProcessInteractionOrigin(
            plan.DefinitionReference,
            new("source/interaction"),
            continuation,
            new("activation/source"),
            token),
        new("correlation/reference-interpreter-tests"),
        causation,
        new("authority/tests", "tenant/cohesive"),
        new($"idempotency/{emission}"),
        ordering: null,
        new(
            InteractionDurabilityDemand.Durable,
            InteractionVisibilityDemand.AfterOriginCommit),
        Provenance());

    static ExecutionDefinitionDocument InteractionDocument(
        string id,
        InteractionContractDefinition definition) =>
        InteractionContractDocuments.Create(
            new(id),
            new("revision/1"),
            definition,
            Provenance());

    static InteractionContractCatalog Catalog(params ExecutionDefinitionDocument[] documents)
    {
        var validation = InteractionContractCatalog.TryCreate(documents, out var catalog);
        Assert.True(validation.IsValid, FormatDiagnostics(validation));
        return Assert.IsType<InteractionContractCatalog>(catalog);
    }

    static ExecutionDefinitionReference Reference(ExecutionDefinitionDocument document) => new(
        document.Metadata.DefinitionId,
        document.Metadata.RevisionId,
        document.Metadata.Fingerprint);

    static ExecutionDefinitionReference DefinitionReference(
        string definition,
        char fingerprintDigit) => new(
        new(definition),
        new("revision/1"),
        new(
            ExecutionDefinitionFingerprinter.Algorithm,
            ExecutionDefinitionFingerprinter.Canonicalization,
            new string(fingerprintDigit, 64)));

    static InteractionValueSchema StringSchema(string revision) =>
        new(StringContract, new(revision));

    static ProcessEdge Edge(string id, string target) => new(new(id), new(target));

    static PortableValue StringValue(string value) =>
        PortableValue.Concrete(StringContract, ObservationValue.FromString(value));

    static PortableValue BooleanValue(bool value) => PortableValue.Concrete(
        new(new ScalarTypeRef(ScalarTypeKind.Bool)),
        ObservationValue.FromBool(value));

    static ExecutionProvenance Provenance() => new(
        new("process-reference-interpreter-tests", "1"),
        new("tests/execution-kernel/process-reference-interpreter"),
        DocumentOrigin.Generated);

    static string FormatDiagnostics(DocumentValidationResult validation) => string.Join(
        Environment.NewLine,
        validation.Diagnostics.Select(static diagnostic =>
            $"{diagnostic.Code} at {diagnostic.Location}: {diagnostic.Message}"));

    sealed class RejectingHost : IProcessReferenceHost
    {
        public static RejectingHost Instance { get; } = new();

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            throw new InvalidOperationException($"Unexpected Transition invocation at '{invocation.Node.Value}'.");

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            throw new InvalidOperationException($"Unexpected Relation evaluation at '{evaluation.Node.Value}'.");

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException($"Unexpected Signal resolution at '{resolution.Node.Value}'.");
    }

    sealed class RecordingHost : IProcessReferenceHost
    {
        public PortableValue? Receipt { get; init; }

        public List<ProcessTransitionInvocation> Transitions { get; } = [];

        public List<ProcessRelationEvaluation> Relations { get; } = [];

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation)
        {
            Transitions.Add(invocation);
            var result = ProcessOperationResult.Completed(invocation.Input);
            return Receipt is null ? result : result.WithReceiptReference(Receipt);
        }

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation)
        {
            Relations.Add(evaluation);
            return ProcessOperationResult.Completed(evaluation.Input);
        }

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException($"Unexpected Signal resolution at '{resolution.Node.Value}'.");
    }

    sealed class InvalidResultHost : IProcessReferenceHost
    {
        public static InvalidResultHost Instance { get; } = new();

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) =>
            throw new InvalidOperationException($"Unexpected Transition invocation at '{invocation.Node.Value}'.");

        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) =>
            ProcessOperationResult.Completed(BooleanValue(true));

        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) =>
            throw new InvalidOperationException($"Unexpected Signal resolution at '{resolution.Node.Value}'.");
    }

    sealed record CancellationFinalizerFixture(
        CompiledProcessPlan Plan,
        ReplyContractReference CompletedReply,
        ProcessChildOutcomeMapping Mapping);

    sealed record PropagatedCancellationFixture(CompiledProcessPlan Plan);
}
