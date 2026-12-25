using Cohesive.Execution;
using System.Collections.Immutable;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class EphemeralProcessExecutorTests
{
    static readonly ValueContract Text = new(new ScalarTypeRef(ScalarTypeKind.String));
    static readonly ExecutionProvenance Provenance = new(new("ephemeral-tests", "1"), new("tests/ephemeral"), DocumentOrigin.Generated);
    static readonly ExecutionDefinitionReference Transition = new(new("approve"), new("1"),
        new(ExecutionDefinitionFingerprinter.Algorithm, ExecutionDefinitionFingerprinter.Canonicalization, new string('a', 64)));

    [Fact]
    public async Task ExpressionsResolveCurrentTokenBindingsAcrossOperationsAndActivations()
    {
        var approved = new ProcessOutputBinding(new("approved"), Text);
        var plan = Compile([
            new InvokeTransitionProcessNode(new("first"), Transition, Expr.Const("proposal/1"),
                Expr.BoundValue(ProcessBindingIds.Input), new(new(new("next"), new("second")), approved)),
            new InvokeTransitionProcessNode(new("second"), Transition, Expr.BoundValue(ProcessBindingIds.Input),
                Expr.BoundValue(approved.Binding), new(new(new("finish"), new("return")))),
            new ReturnProcessNode(new("return"), Expr.BoundValue(approved.Binding))
        ], false);
        var executor = new EphemeralProcessExecutor(plan);
        foreach (var output in new[] { Value("first-result"), Value("second-result") })
        {
            var seen = new List<ProcessTransitionInvocation>();
            var result = await Execute(executor, new Host { Output = output, OnInvocation = seen.Add });
            Assert.Equal(ProcessActivationDisposition.Completed, result.Decision.Disposition);
            Assert.Equal(2, seen.Count);
            Assert.Equal([0L, 1L], seen.Select(call => call.Occurrence));
            var completed = Assert.Single(result.Decision.State.Tokens);
            Assert.Equal(3L, completed.Step);
            Assert.Equal(output, Assert.Single(completed.Bindings, b => b.Binding == approved.Binding).Value);
            Assert.Equal(["next", "finish"], result.Decision.Evidence.Trace
                .Where(e => e.Kind == ProcessTraceEventKind.TokenAdvanced).Select(e => e.Detail));
            Assert.Equal(Value("input"), seen[0].Input);
            Assert.Equal(Value("input").Value, seen[1].Subject.Value);
            Assert.Equal(output, seen[1].Input);
            Assert.Equal(output, result.Decision.State.Terminal.Detail?.Value);
        }
    }

    [Fact]
    public async Task SuspendedFailureLeavesTheOriginalContinuationReady()
    {
        var plan = Sequence(2);
        var initial = ProcessReferenceInterpreter.Create(plan,
            new(new("instance/1"), new("attempt/1")), Value("input"));
        var original = Assert.Single(initial.Tokens);
        var activation = new ProcessActivation(new("ephemeral/0"), ProcessActivationCause.Start, DateTimeOffset.UtcNow,
            new(new("tests", "tenant"), new("correlation/1"),
                new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), Provenance));
        var fault = new IOException("interrupted");
        var host = new Host { Suspend = true, FailSecondWrite = fault };
        Assert.Same(fault, await Assert.ThrowsAsync<IOException>(async () =>
            await ProcessReferenceInterpreter.ActivateAsync(OperationContext.Create(), plan, initial, activation, host)));
        Assert.Equal(1, host.Writes);
        Assert.Same(original, Assert.Single(initial.Tokens));
        Assert.Equal(ExecutionTokenDisposition.Ready, original.Disposition);
        Assert.Equal(0L, original.Step);

        var retry = await ProcessReferenceInterpreter.ActivateAsync(
            OperationContext.Create(), plan, initial, activation, new Host { Suspend = true });
        Assert.Equal(ProcessActivationDisposition.Completed, retry.Disposition);
        Assert.Equal([0L, 1L], retry.Evidence.Trace.Where(item => item.Kind == ProcessTraceEventKind.OperationCompleted)
            .Select(item => item.OperationOccurrence!.Value));
    }

    [Fact]
    public async Task SuspendedOperationsKeepIndependentBindingsAndOccurrenceEvidence()
    {
        var z = new ProcessOutputBinding(new("z"), Text);
        var a = new ProcessOutputBinding(new("a"), Text);
        var plan = Compile([
            new InvokeTransitionProcessNode(new("first"), Transition, Expr.Const("stock"),
                Expr.BoundValue(ProcessBindingIds.Input), new(new(new("next"), new("second")), z)),
            new InvokeTransitionProcessNode(new("second"), Transition, Expr.BoundValue(z.Binding),
                Expr.BoundValue(z.Binding), new(new(new("finish"), new("return")), a)),
            new ReturnProcessNode(new("return"), Expr.BoundValue(a.Binding))
        ], false);
        var executor = new EphemeralProcessExecutor(plan);
        await Task.WhenAll(Enumerable.Range(0, 32).Select(async i =>
        {
            var calls = new List<ProcessTransitionInvocation>();
            var expected = Value($"result-{i}");
            var result = await Execute(executor, new Host
            {
                Suspend = true, Output = expected, OnInvocation = calls.Add
            });
            Assert.Same(expected, calls[1].Input);
            Assert.Equal(expected.Value, calls[1].Subject.Value);
            Assert.NotEqual(expected.Contract, calls[1].Subject.Contract);
            var token = Assert.Single(result.Decision.State.Tokens);
            Assert.Equal(new[] { "a", "z", ProcessBindingIds.Input.Value }.Order(StringComparer.Ordinal),
                token.Bindings.Select(item => item.Binding.Value));
            Assert.Equal(expected, result.Decision.State.Terminal.Detail?.Value);
            Assert.Equal(2, result.Evidence.CompletedOperations.Count);
            Assert.Equal([0L, 1L], result.Decision.Evidence.Trace
                .Where(item => item.Kind == ProcessTraceEventKind.OperationCompleted)
                .Select(item => item.OperationOccurrence!.Value));
        }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public async Task ConcurrentEvidenceReadsMatchEagerInterpretationWithoutReplayingOperations(int count)
    {
        var plan = Sequence(count);
        var host = new Host();
        var result = await Execute(new(plan), host);
        var decision = result.Decision;
        var copy = decision with { };
        var hash = decision.GetHashCode();
        var before = decision.ReadTrace();
        var views = Enumerable.Range(0, 16).Select(_ => Task.Run(() => copy.ReadTrace())).ToArray();
        var readers = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => (i % 2 == 0 ? decision : copy).Evidence)));
        Assert.All(readers, evidence => Assert.Same(decision.Evidence, evidence));
        Assert.Equal(count, host.Writes);
        Assert.Equal(hash, decision.GetHashCode());
        Assert.Equal(copy, decision);

        var state = ProcessReferenceInterpreter.Create(plan,
            new(new("instance/1"), new("attempt/1")), Value("input"));
        var activation = new ProcessActivation(new("ephemeral/0"), ProcessActivationCause.Start, DateTimeOffset.UtcNow,
            new(new("tests", "tenant"), new("correlation/1"),
                new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), Provenance));
        var eager = await ProcessReferenceInterpreter.ActivateAsync(OperationContext.Create(), plan, state, activation, new Host());
        Assert.Equal(eager.Evidence with { Trace = decision.Evidence.Trace }, decision.Evidence);
        Assert.Equal<ProcessTraceEvent>(eager.Evidence.Trace, decision.Evidence.Trace);
        AssertTrace(before, eager.Evidence.Trace);
        AssertTrace(eager.ReadTrace(), eager.Evidence.Trace);
        AssertTrace(decision.ReadTrace(), eager.Evidence.Trace);
        foreach (var view in await Task.WhenAll(views))
            AssertTrace(view, eager.Evidence.Trace);
    }

    static void AssertTrace(ProcessTraceView view, IReadOnlyList<ProcessTraceEvent> expected)
    {
        Assert.Equal(expected.Count, view.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => view[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => view[view.Count]);
        for (var i = 0; i < view.Count; i++)
        {
            var step = view[i];
            Assert.Equal(expected[i], step.ToEvent());
            Assert.Equal(expected[i].Sequence, step.Sequence);
            Assert.Equal(expected[i].Node, step.Node);
            Assert.Equal(expected[i].Kind, step.Kind);
            Assert.Equal(expected[i].SourceReferences, step.SourceReferences);
            Assert.Equal(expected[i].OperationOccurrence, step.OperationOccurrence);
            Assert.Equal(expected[i].Detail, step.Detail);
            Assert.Equal(expected[i].BranchOrClause, step.BranchOrClause);
            Assert.Equal(expected[i].Definition, view.Definition);
            Assert.Equal(expected[i].Activation, view.Activation);
        }
    }

    [Fact]
    public void CompactViewReadsAllThirtyTwoSelectionsWithoutAllocatingOrLosingTheSnapshot()
    {
        var plan = Plan();
        ProcessContinuationIdentity id = new(new("instance"), new("attempt"));
        ProcessExecutionEvidence header = new(Transition, new("activation"), ProcessActivationCause.Start, null, []);
        var buffer = new EphemeralProcessTrace(id, plan);
        for (int i = 0; i < 32; i++)
            buffer.Append(new(ProcessTraceEventKind.OperationCompleted, new("root"), new("node"),
                null, "completed", [], i));

        long start = GC.GetAllocatedBytesForCurrentThread();
        var view = buffer.ReadTrace(header);
        long total = 0;
        for (var i = 0; i < view.Count; i++)
            total += view[i].OperationOccurrence!.Value;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(496, total);
        Assert.Equal(0, allocated);
        var full = buffer.Materialize(header);
        AssertTrace(view, full.Trace);
        AssertTrace(buffer.ReadTrace(header), full.Trace);
    }

    [Fact]
    public void DeferredTracePreservesEachOccurrenceAcrossContextChangesAndPartialRuns()
    {
        ProcessContinuationIdentity continuation = new(new("instance"), new("attempt"));
        ProcessExecutionEvidence header = new(Transition, new("activation"), ProcessActivationCause.Start, null, []);
        ImmutableArray<string> sources = ["source"];
        ProcessTraceEvent entered = new(0, ProcessTraceEventKind.NodeEntered, Transition, continuation,
            header.Activation, new("root"), new("node"), null, null, null, sources);
        var operation = entered with { Kind = ProcessTraceEventKind.OperationCompleted, OperationOccurrence = 0 };
        var advance = entered with { Kind = ProcessTraceEventKind.TokenAdvanced, Detail = "next" };
        var branch = entered with { Kind = ProcessTraceEventKind.BranchSelected, BranchOrClause = new ExecutionNodeId("choice") };
        ProcessTraceEvent[] events =
        [
            entered, operation, advance,
            entered, branch, advance,
            entered, advance,
            entered, entered, entered,
            entered, operation with { Token = new("other") }, advance,
            entered, branch with { Node = new("other") }, advance,
            entered, operation with { SourceReferences = ["other"] }, advance,
            entered with { Detail = "retain" }, operation, advance with { Detail = null },
            entered with { OperationOccurrence = 0 }, branch, advance with { BranchOrClause = default(ExecutionNodeId) },
            entered, operation with { ReceiptReference = Value("protected") }, advance,
            advance, advance, entered
        ];
        var plan = Plan();
        // Every prefix can be the endpoint of a failure or interruption.
        for (int length = 0; length <= events.Length; length++)
        {
            var buffer = new EphemeralProcessTrace(continuation, plan);
            var expected = events.Take(length).Select((e, i) => e with { Sequence = i }).ToArray();
            foreach (var e in expected)
            {
                if (e.ReceiptReference is not null)
                    buffer.Append(new() { Complete = e });
                else
                    buffer.Append(new(e.Kind, e.Token, e.Node, e.BranchOrClause, e.Detail,
                        e.SourceReferences, e.OperationOccurrence));
            }
            Assert.Equal(length, buffer.Count);
            AssertTrace(buffer.ReadTrace(header), expected);
            var result = buffer.Materialize(header);
            Assert.Equal<ProcessTraceEvent>(expected, result.Trace);
            Assert.Same(result, buffer.Materialize(header));
        }
    }

    [Fact]
    public void AnEarlyExitDoesNotForceLaterBranchesIntoPrivateBlocks()
    {
        var plan = Plan();
        ProcessContinuationIdentity id = new(new("instance"), new("attempt"));
        ProcessExecutionEvidence header = new(Transition, new("activation"), ProcessActivationCause.Start, null, []);
        ImmutableArray<string> sources = ["source"];
        var paths = Enumerable.Range(0, 5).Select(i => new EphemeralProcessTrace.Entry(
            ProcessTraceEventKind.BranchSelected, new("root"), new("choice"), new ExecutionNodeId($"path/{i}"),
            null, sources, null)).ToArray();
        foreach (var entry in paths)
        {
            var warm = new EphemeralProcessTrace(id, plan);
            for (var i = 0; i < 32; i++)
                warm.Append(entry);
        }

        // Saturation leaves the first four choices intact. The last position
        // exercises the high bits, including the fourth variant.
        var trace = new EphemeralProcessTrace(id, plan);
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 32; i++)
            trace.Append(paths[i % 4]);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(0, bytes);
        trace.Append(paths[4]);
        var events = trace.Materialize(header).Trace;
        Assert.Equal(33, events.Length);
        for (var i = 0; i < events.Length; i++)
            Assert.Equal(paths[i == 32 ? 4 : i % 4].BranchOrClause, events[i].BranchOrClause);
    }

    [Fact]
    public void ConcurrentDeferredTracesKeepLocalIdentityAndDivergentSuffixes()
    {
        var plan = Plan();
        ImmutableArray<string> sources = ["shared-source"];
        // Race first publication, then read in reverse after all appenders finish.
        var runs = Enumerable.Range(0, 64).AsParallel().AsOrdered().Select(index =>
        {
            ProcessContinuationIdentity id = new(new($"instance/{index}"), new("attempt"));
            ProcessExecutionEvidence header = new(Transition, new($"activation/{index}"),
                ProcessActivationCause.Start, null, []);
            var buffer = new EphemeralProcessTrace(id, plan);
            var expected = new List<ProcessTraceEvent>();
            for (var i = 0; i < 40; i++)
            {
                TokenId token = new($"token/{index}/{(index % 3 == 0 && i >= 7 ? 1 : 0)}");
                var occurrence = i == 10 && index % 2 == 0 ? 99 : i;
                ProcessTraceEvent item = new(i, ProcessTraceEventKind.OperationCompleted, Transition, id,
                    header.Activation, token, new("node"), null, null, "completed", sources,
                    OperationOccurrence: occurrence);
                if (i == 12 && index % 5 == 0)
                {
                    item = item with { ReceiptReference = Value($"receipt/{index}") };
                    buffer.Append(new() { Complete = item });
                }
                else
                    buffer.Append(new(item.Kind, token, item.Node, null, item.Detail, sources, occurrence));
                expected.Add(item);
            }
            return (buffer, header, expected);
        }).ToArray();

        foreach (var (buffer, header, expected) in runs.Reverse())
        {
            AssertTrace(buffer.ReadTrace(header), expected);
            var evidence = buffer.Materialize(header);
            Assert.Equal<ProcessTraceEvent>(expected, evidence.Trace);
            Assert.Same(evidence, buffer.Materialize(header));
        }
    }

    [Fact]
    public async Task SequentialMutationExecutesOnceAndReturnsCanonicalEvidence()
    {
        var executor = new EphemeralProcessExecutor(Plan(mutation: true));
        Assert.True(executor.Realization.IsRealizable);
        Assert.Equal(ProcessExecutionLifetime.Ephemeral, executor.Realization.Inventory.Lifetime);
        Assert.DoesNotContain(executor.Realization.Inventory.Requirements, r => r.Key == ProcessInterpreterGuarantees.LifecycleControl);
        var host = new Host();
        var result = await Execute(executor, host);
        Assert.Equal(ProcessActivationDisposition.Completed, result.Decision.Disposition);
        Assert.Equal(1, host.Writes);
        Assert.Equal(Value("done"), result.Decision.State.Terminal.Detail?.Value);
        Assert.Empty(result.Decision.Emissions);
        Assert.True(ProcessExecutionTraceProjector.Project(result.Decision).IsSuccessful);
        // Reusing a prepared executor does not share results or imply durable deduplication.
        await Execute(executor, host);
        Assert.Equal(2, host.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiptBindingIsDistinctFromDomainOutcomeAndMissingReceiptRetainsCommitEvidence(bool suppliesReceipt)
    {
        var receipt = Value("receipt/immutable-commit");
        var output = new ProcessOutputBinding(new("commit-receipt"), Text);
        var document = ProcessDefinitionDocuments.Create(new("receipt-example"), new("1"),
            new(Text, Text, new("write"), [
                new InvokeTransitionProcessNode(new("write"), Transition, Expr.Const("proposal/1"),
                    Expr.BoundValue(ProcessBindingIds.Input), new(new(new("next"), new("return")), new(new("domain-outcome"), Text)), output),
                new ReturnProcessNode(new("return"), Expr.BoundValue(output.Binding))
            ], ProcessRecoveryPolicy.ContinueAttempt), Provenance);
        var authored = ProcessAuthoring.Create<string, string>(
            new(new("receipt-example"), new("1"), new("write"), ProcessRecoveryPolicy.ContinueAttempt, Provenance), builder =>
            {
                var domain = builder.Output<string>(new("domain-outcome"));
                var committed = builder.Output<string>(output.Binding);
                builder.InvokeTransitionWithReceipt(new("write"), Transition, builder.Constant("proposal/1"),
                    builder.Input.Value, builder.Continuation(builder.Edge(new("next"), new("return")), domain), committed);
                builder.Return(new("return"), committed.Value);
            });
        Assert.True(authored.IsValid, string.Join("; ", authored.Validation.Diagnostics));
        Assert.Equal(document.Metadata.Fingerprint, authored.Document.Metadata.Fingerprint);
        Assert.NotEqual(new ProcessDefinitionLink(Transition, ProcessDefinitionLinkKind.Transition, Text, Text),
            new ProcessDefinitionLink(Transition, ProcessDefinitionLinkKind.Transition, Text, Text, receiptContract: Text));
        Assert.True(ProcessDefinitionDocuments.TryDeserialize(ExecutionDefinitionJsonSerializer.Serialize(document),
            out var restored, out _).IsValid);
        Assert.Equal(document.Metadata.Fingerprint, restored!.Metadata.Fingerprint);
        var unattested = ProcessStaticCompiler.Compile(document,
            new(definitions: [new(Transition, ProcessDefinitionLinkKind.Transition, Text, Text)]));
        Assert.False(unattested.IsSuccessful);
        Assert.Contains(unattested.Validation.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.OutputContractMismatch);
        var compilation = ProcessStaticCompiler.Compile(document,
            new(definitions: [new(Transition, ProcessDefinitionLinkKind.Transition, Text, Text, receiptContract: Text)]));
        Assert.True(compilation.IsSuccessful, string.Join("; ", compilation.Validation.Diagnostics));
        var host = new Host { Receipt = suppliesReceipt ? receipt : null };
        var result = await Execute(new(compilation.Plan!), host);
        Assert.Equal(1, host.Writes);
        Assert.Equal(Value("approved"), Assert.Single(result.Evidence.CompletedOperations).Value.Value);
        var completion = Assert.Single(result.Decision.Evidence.Trace,
            item => item.Kind == ProcessTraceEventKind.OperationCompleted);
        Assert.Equal(suppliesReceipt ? receipt : null, completion.ReceiptReference);
        Assert.Equal(completion, result.Decision.Evidence.Trace[completion.Sequence]);
        if (suppliesReceipt)
        {
            Assert.Equal(ProcessActivationDisposition.Completed, result.Decision.Disposition);
            Assert.Equal(receipt, result.Decision.State.Terminal.Detail?.Value);
            Assert.True(ProcessContinuationValidator.Validate(compilation.Plan!, result.Decision.State).IsValid);
            Assert.True(ProcessExecutionTraceProjector.Project(result.Decision).IsSuccessful);
        }
        else
        {
            Assert.Equal(ProcessActivationDisposition.Failed, result.Decision.Disposition);
            Assert.Contains(result.Decision.Diagnostics, d => d.Code == ProcessExecutionDiagnosticCodes.ResultContractViolated);
        }
    }

    [Fact]
    public void UnsupportedDemandsAreRejectedBeforeAnyExecution()
    {
        var waiting = Plan(cut: true);
        var diagnostics = EphemeralProcessExecutor.Validate(waiting).Diagnostics;
        Assert.Contains(diagnostics, d => d.Code == "processes.ephemeral.constructUnsupported");
        Assert.Contains(diagnostics, d => d.Message.Contains("checkpointPersistence", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Message.Contains("continuationRestoration", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => new EphemeralProcessExecutor(waiting));
        var atomic = Plan(atomic: true);
        Assert.Equal("processes.ephemeral.atomicScopeUnsupported", Assert.Single(EphemeralProcessExecutor.Validate(atomic).Diagnostics).Code);
        Assert.Throws<ArgumentException>(() => new EphemeralProcessExecutor(atomic));
    }

    [Fact]
    public async Task RawHostCannotBypassAtomicAdmission()
    {
        var plan = Plan(atomic: true);
        var host = new Host();
        var state = ProcessReferenceInterpreter.Create(plan, new(new("one"), new("attempt")), Value("input"));
        var activation = new ProcessActivation(new("start"), ProcessActivationCause.Start, DateTimeOffset.UtcNow,
            new(new("tests", "tenant"), new("one"),
                new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), Provenance));
        var failure = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ProcessReferenceInterpreter.ActivateAsync(OperationContext.Create(), plan, state, activation, host));
        Assert.Contains("atomicBindingRequired", failure.Message);
        Assert.Equal(0, host.Writes);
    }

    [Fact]
    public async Task CancellationBeforeInvocationDoesNotWrite()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var host = new Host();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Execute(new(Plan(mutation: true)), host,
            OperationContext.Create(cancellationToken: cancellation.Token)));
        Assert.Equal(0, host.Writes);
    }

    [Fact]
    public async Task CancellationAfterCommitDoesNotRollbackOrRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var host = new Host { AfterWrite = cancellation.Cancel };
        var interrupted = await Assert.ThrowsAsync<EphemeralProcessInterruptedException>(() => Execute(new(Plan(mutation: true)), host,
            OperationContext.Create(cancellationToken: cancellation.Token)));
        Assert.Equal(1, host.Writes);
        Assert.Null(interrupted.Evidence.InterruptedOperation);
        Assert.Equal(Value("approved"), Assert.Single(interrupted.Evidence.CompletedOperations).Value.Value);
    }

    [Fact]
    public async Task PhysicalFailureAfterSuspensionPreservesEarlierEvidence()
    {
        var fault = new InvalidOperationException("connection lost");
        var host = new Host { FailSecondWrite = fault };
        var error = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
            Execute(new(Sequence(3)), host));
        Assert.Same(fault, error.InnerException);
        Assert.Equal(1, host.Writes);
        Assert.Equal(new ExecutionNodeId("write1"), error.Evidence.InterruptedOperation);
        Assert.Equal(new ExecutionNodeId("write0"), Assert.Single(error.Evidence.CompletedOperations).Key);
    }

    [Fact]
    public async Task EqualDefinitionsKeepTheirOwnTraceAndFailureSources()
    {
        // Canonical node order is return, write. The scheduler enters write first.
        var mapped = Plan(mutation: true, sourceMap: new([
            new("common", new(["nodes"])),
            new("write-b", new(["nodes", "1"])),
            new("write-a", new(["nodes", "1"]))
        ]));
        var plain = Plan(mutation: true);
        Assert.Equal(mapped.DefinitionReference, plain.DefinitionReference);
        var executor = new EphemeralProcessExecutor(mapped);
        var success = await Execute(executor, new Host());
        var trace = success.Decision.Evidence.Trace;
        var entered = trace.Where(e => e.Kind == ProcessTraceEventKind.NodeEntered).ToArray();
        Assert.Equal(["write", "return"], entered.Select(e => e.Node.Value));
        Assert.Equal<string>(["write-a", "write-b"], entered[0].SourceReferences);
        Assert.Equal<string>(["common"], entered[1].SourceReferences);

        var fallback = await Execute(new(plain), new Host());
        Assert.All(fallback.Decision.Evidence.Trace, e =>
            Assert.Equal<string>([Provenance.Source.Reference], e.SourceReferences));

        var failure = await Execute(executor, new Host
        {
            Output = PortableValue.Concrete(new(new ScalarTypeRef(ScalarTypeKind.Bool)), ObservationValue.FromObject(true))
        });
        Assert.Equal(ProcessActivationDisposition.Failed, failure.Decision.Disposition);
        var diagnostic = Assert.Single(failure.Decision.Diagnostics);
        Assert.Equal(ProcessExecutionDiagnosticCodes.ResultContractViolated, diagnostic.Code);
        Assert.Equal("/definition/nodes/1", diagnostic.Location);
        Assert.Equal<string>(["write-a", "write-b"], diagnostic.Evidence!.SourceReferences);
    }

    [Fact]
    public async Task SequentialActivationDoesNotAllocateEveryPrefixAgain()
    {
        // This host completes inline, so the current-thread counter spans the whole invocation.
        // Allow slack for dictionary growth and trace capacity while excluding quadratic replay.
        var small = new EphemeralProcessExecutor(Sequence(4));
        var large = new EphemeralProcessExecutor(Sequence(16));
        await Execute(small, new Host());
        await Execute(large, new Host());
        var four = await Measure(small, 4);
        var sixteen = await Measure(large, 16);
        Assert.True(sixteen < 6 * four, $"Four operations allocated {four} bytes, sixteen allocated {sixteen}.");

        static async Task<long> Measure(EphemeralProcessExecutor executor, int count)
        {
            var host = new Host();
            var start = GC.GetAllocatedBytesForCurrentThread();
            var execution = Execute(executor, host);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.True(execution.IsCompletedSuccessfully);
            var result = await execution;
            Assert.Equal(count, result.Evidence.CompletedOperations.Count);
            Assert.Equal(count, host.Writes);
            return allocated;
        }
    }

    static CompiledProcessPlan Sequence(int count)
    {
        var nodes = new List<ProcessNode>();
        for (int i = 0; i < count; i++)
            nodes.Add(new InvokeTransitionProcessNode(new($"write{i}"), Transition, Expr.Const("proposal/1"),
                Expr.BoundValue(ProcessBindingIds.Input), new(new(new($"next{i}"), new(i + 1 == count ? "return" : $"write{i+1}")))));
        nodes.Add(new ReturnProcessNode(new("return"), Expr.Const("done")));
        return Compile(nodes, false);
    }

    [Fact]
    public async Task DeadlineCancelsHostAndWaitsForItsExit()
    {
        var clock = new DeadlineClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Host { WaitForCancellation = true, OnEntered = () => entered.SetResult() };
        var execution = Execute(new(Plan(mutation: true)), host,
            OperationContext.Create(timeProvider: clock), TimeSpan.FromMilliseconds(20));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(execution.IsCompleted);
        Assert.Equal(TimeSpan.FromMilliseconds(20), clock.DueTime);
        // Expire the registered deadline after the operation is in flight, independent of runner speed.
        clock.Expire();
        var interrupted = await Assert.ThrowsAsync<EphemeralProcessInterruptedException>(() => execution);
        Assert.Equal(new ExecutionNodeId("write"), interrupted.Evidence.InterruptedOperation);
        Assert.Empty(interrupted.Evidence.CompletedOperations);
        Assert.True(host.Exited);
        Assert.Equal(0, host.Writes);
    }

    static async Task<EphemeralProcessResult> Execute(EphemeralProcessExecutor executor, Host host,
        OperationContext? context = null, TimeSpan? timeout = null) => await executor.ExecuteAsync(
            context ?? OperationContext.Create(), new(new("instance/1"), new("attempt/1")), Value("input"),
            new(new("tests", "tenant"), new("correlation/1"),
                new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), Provenance),
            host, timeout ?? TimeSpan.FromSeconds(5));

    static PortableValue Value(string value) => PortableValue.Concrete(Text, ObservationValue.FromString(value));

    static CompiledProcessPlan Plan(bool mutation = false, bool cut = false, bool atomic = false,
        ExecutionSourceMap? sourceMap = null)
    {
        var nodes = new List<ProcessNode>();
        if (mutation)
            nodes.Add(new InvokeTransitionProcessNode(new("write"), Transition, Expr.Const("proposal/1"),
                Expr.BoundValue(ProcessBindingIds.Input), new(new(new("next"), new("return")))));
        if (cut)
            nodes.Add(new DurableCutProcessNode(new("cut"), new(new("resume"), new("return"))));
        nodes.Add(new ReturnProcessNode(new("return"), Expr.Const("done")));
        return Compile(nodes, atomic, sourceMap);
    }

    static CompiledProcessPlan Compile(List<ProcessNode> nodes, bool atomic, ExecutionSourceMap? sourceMap = null)
    {
        var document = ProcessDefinitionDocuments.Create(new("ephemeral-example"), new("1"),
            new(Text, Text, nodes[0].Id, [.. nodes], ProcessRecoveryPolicy.ContinueAttempt), Provenance, sourceMap: sourceMap);
        var compilation = ProcessStaticCompiler.Compile(document,
            new(definitions: [new(Transition, ProcessDefinitionLinkKind.Transition, Text, Text)]),
            new(atomic ? ProcessAtomicScopeDemand.WholeDefinition : ProcessAtomicScopeDemand.None));
        Assert.True(compilation.IsSuccessful, string.Join("; ", compilation.Validation.Diagnostics));
        return compilation.Plan!;
    }

    sealed class DeadlineClock : TimeProvider
    {
        DeadlineTimer? timer;
        internal TimeSpan DueTime { get; private set; }
        internal void Expire() => timer!.Expire();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Null(timer);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            DueTime = dueTime;
            return timer = new DeadlineTimer(() => callback(state));
        }

        sealed class DeadlineTimer(Action callback) : ITimer
        {
            Action? pending = callback;
            internal void Expire() => Interlocked.Exchange(ref pending, null)?.Invoke();
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref pending, null);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    sealed class Host : IAsyncProcessReferenceHost
    {
        public int Writes { get; private set; }
        public Action? AfterWrite { get; init; }
        public PortableValue? Receipt { get; init; }
        public PortableValue? Output { get; init; }
        public Exception? FailSecondWrite { get; init; }
        public bool Suspend { get; init; }
        public bool WaitForCancellation { get; init; }
        public Action<ProcessTransitionInvocation>? OnInvocation { get; init; }
        public Action? OnEntered { get; init; }
        public bool Exited { get; private set; }
        public async ValueTask<ProcessOperationResult> InvokeTransitionAsync(OperationContext context, ProcessTransitionInvocation invocation)
        {
            try
            {
                if (Suspend) await Task.Yield();
                OnInvocation?.Invoke(invocation);
                OnEntered?.Invoke();
                if (WaitForCancellation)
                    await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                if (Writes == 1 && FailSecondWrite is { } failure)
                {
                    await Task.Yield();
                    throw failure;
                }
                Writes++;
                AfterWrite?.Invoke();
                var result = ProcessOperationResult.Completed(Output ?? Value("approved"));
                return Receipt is null ? result : result.WithReceiptReference(Receipt);
            }
            finally { Exited = true; }
        }
        public ValueTask<ProcessOperationResult> EvaluateRelationAsync(OperationContext context, ProcessRelationEvaluation evaluation) => throw new InvalidOperationException();
        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(OperationContext context, ProcessSignalTargetResolution resolution) => throw new InvalidOperationException();
    }
}
