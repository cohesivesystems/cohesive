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
    internal static RequestProtocol<string, Decisions> Protocol(string id) =>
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

    internal static DurableRequestBinding BindShippingRequest<T>(RequestProtocol<T, Decisions> protocol,
        DurableOperationIdempotencyEvidence evidence = DurableOperationIdempotencyEvidence.TargetDeduplication) =>
        protocol.BindDurably(3, TimeSpan.FromMinutes(1), evidence,
            reconciliationTarget: new(DurableOperationTestFixture.DefinitionReference("reconcile", 'a'), new("lookup")),
            escalationTarget: new(DurableOperationTestFixture.DefinitionReference("intervention", 'b'), new("review")));

    public enum ShippingCase { Standard, ReplacePayment, ReverseBundle, RefuseLastItem }

    static (CompiledProcessPlan Plan, DurableRequestBindingCatalog Bindings) ShippingPlan(ShippingCase scenario)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var authorize = Protocol("authorize");
        var revoke = Protocol("revoke");
        var book = Protocol("book");
        var protocols = new[] { reserve, release, authorize, revoke, book };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var process = scenario switch
        {
            ShippingCase.Standard => new ShippingProcess(bindings, reserve, release, authorize, revoke, book).Definition,
            ShippingCase.ReplacePayment => new ReplacePaymentProcess(bindings, reserve, release, authorize, revoke, book).Definition,
            ShippingCase.ReverseBundle or ShippingCase.RefuseLastItem =>
                new NestedReservationProcess(bindings, reserve, release, book).Definition,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var result = process.Compile(new(interactionContracts: catalog));
        Assert.True(result.IsSuccessful, Format(result.Validation.Diagnostics));
        return (result.Plan!, bindings);
    }

    [Fact]
    public void CompensationScopeChecksReceiptTypeAndRequiresReconciliationEvenForDeduplicatingProviders()
    {
        var reserve = Protocol("reserve");
        var release = InteractionContractAuthoring.CreateRequestProtocol<int, Decisions>(
            new("release"), new("1"), new("release/input"),
            outcomes => new(outcomes.Result<string>(new("committed"), new("release/receipt")),
                outcomes.Failure<string>(new("refused"), new("release/reason"))),
            Policy(), Provenance());
        var bindings = new DurableRequestBindingCatalog([BindShippingRequest(reserve), BindShippingRequest(release)]);
        var mismatch = Assert.Throws<ArgumentException>(() =>
            new IncompatibleReceiptProcess(bindings, reserve, release).Definition);
        Assert.Contains("receipt", mismatch.Message);

        var missingLookup = reserve.BindDurably(3, TimeSpan.FromMinutes(1),
            DurableOperationIdempotencyEvidence.TargetDeduplication);
        var missing = Assert.Throws<ArgumentException>(() =>
            new ShippingProcess(new([missingLookup]), reserve, reserve, reserve, reserve, reserve).Definition);
        Assert.Contains("Invalid binding", missing.Message);
    }

    [Fact]
    public void CompensationScopeRejectsMissingOrUnsafeBindingsBeforeExecution()
    {
        var request = Protocol("reserve");
        var none = new ShippingProcess(new([]), request, request, request, request, request);
        Assert.Throws<ArgumentException>(() => none.Definition);
        var unsafeBinding = BindShippingRequest(request, DurableOperationIdempotencyEvidence.None);
        var unsafeProcess = new ShippingProcess(new([unsafeBinding]), request, request, request, request, request);
        Assert.Throws<ArgumentException>(() => unsafeProcess.Definition);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompensationScopeRejectsAtomicOrRestartScopes(bool atomic)
    {
        var metadata = new ProcessAuthoringMetadata(new("shipping"), new("1"),
            atomic ? ProcessRecoveryPolicy.ContinueAttempt : ProcessRecoveryPolicy.RestartAttempt, Provenance());
        if (atomic)
            metadata = metadata.RequireAtomicity(ProcessIsolation.ReadCommitted);
        var error = Assert.Throws<ArgumentException>(() =>
            ProcessAuthoring.Create<string, string>(metadata, builder =>
            {
                builder.CompensationScope("shipping", new([]), builder.Constant("review"));
            }));
        Assert.Contains("continuing attempt", error.Message);
    }

    [Theory]
    [InlineData("bundle", "inactive")]
    [InlineData("extra", "owns no receipts")]
    public void CompensationScopeBuilderRejectsInvalidNestedBoundaries(string name, string expected)
    {
        var metadata = new ProcessAuthoringMetadata(new("shipping"), new("1"),
            ProcessRecoveryPolicy.ContinueAttempt, Provenance());
        var error = Assert.Throws<InvalidOperationException>(() =>
            ProcessAuthoring.Create<string, string>(metadata, builder =>
            {
                var plan = builder.CompensationScope("shipping", new([]), builder.Constant("review"));
                plan.BeginNested("bundle");
                plan.BeginNested("extra");
                plan.CompensateNested(name);
            }));
        Assert.Contains(expected, error.Message);
        Assert.Contains(name, error.Message);
    }

    static Queue<string> AuthorizationReceipts(ShippingCase scenario) =>
        scenario == ShippingCase.ReplacePayment ? new(["provisional", "replacement"]) : new(["original"]);

    internal static string RecordShippingCall(string name, PortableValue payload) =>
        name is "revoke" or "release" or "unbook" or "lookup" ? $"{name}({payload.Value.GetValueOrDefault().String})" : name;

    [Theory]
    [InlineData("", "", ShippingOutcome.Completed, "reserve authorize book")]
    [InlineData("reserve", "", ShippingOutcome.Rejected, "reserve")]
    [InlineData("authorize", "", ShippingOutcome.Compensated, "reserve authorize release(stock)")]
    [InlineData("book", "", ShippingOutcome.Compensated, "reserve authorize book revoke(original) release(stock)")]
    [InlineData("book", "revoke", ShippingOutcome.InterventionRequired, "reserve authorize book revoke(original)")]
    [InlineData("book", "release", ShippingOutcome.InterventionRequired, "reserve authorize book revoke(original) release(stock)")]
    [InlineData("", "", ShippingOutcome.OutOfStock, "reserve release(short)", "short")]
    [InlineData("", "", ShippingOutcome.Withdrew, "reserve authorize revoke(original) release(stock)", "withdraw")]
    [InlineData("", "", ShippingOutcome.OutOfStock, "reserve authorize revoke(original) release(stock)", "withdraw-failed")]
    [InlineData("", "revoke", ShippingOutcome.InterventionRequired, "reserve authorize revoke(original)", "withdraw")]
    [InlineData("", "", ShippingOutcome.Completed, "reserve authorize revoke(provisional) authorize book", "order-1", ShippingCase.ReplacePayment)]
    [InlineData("", "revoke", ShippingOutcome.InterventionRequired, "reserve authorize revoke(provisional)", "order-1", ShippingCase.ReplacePayment)]
    [InlineData("authorize", "", ShippingOutcome.Compensated, "reserve authorize release(stock)", "order-1", ShippingCase.ReplacePayment)]
    [InlineData("book", "", ShippingOutcome.Compensated, "reserve authorize revoke(provisional) authorize book revoke(replacement) release(stock)", "order-1", ShippingCase.ReplacePayment)]
    [InlineData("", "", ShippingOutcome.Compensated, "reserve authorize revoke(provisional) authorize revoke(replacement) release(stock)", "stop", ShippingCase.ReplacePayment)]
    public async Task CompensationScopeUsesOnlyConfirmedReceiptsAndReplaysStableIdentities(
        string refuse, string refuseUndo, ShippingOutcome terminal, string sequence, string order = "order-1",
        ShippingCase scenario = ShippingCase.Standard)
    {
        var (plan, bindings) = ShippingPlan(scenario);
        var start = Start(plan, order);
        var calls = new List<(string Name, PortableValue Payload, DurableOperationDeduplicationKey Key)>();
        var authorizations = AuthorizationReceipts(scenario);
        var reconciled = new List<string>();
        async Task Run()
        {
            var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
                plan, start, bindings, UnexpectedOperation, Attempt, UnexpectedChildProcess,
                Reconcile, UnexpectedInteraction, TestDurableTimer, () => StartedAtUtc);
            Assert.Equal(terminal is ShippingOutcome.Completed or ShippingOutcome.Withdrew ? ProcessActivationDisposition.Completed :
                ProcessActivationDisposition.Failed, result.Disposition);
            Assert.Equal(ObservationValue.FromObject(terminal), result.State.Terminal.Detail?.Value?.Value);
            var evidence = result.InspectCompensation(plan);
            Assert.Equal(terminal == ShippingOutcome.InterventionRequired, evidence.RequiresIntervention);
            foreach (var effect in evidence.Effects.Where(e => e.Correction != null))
            {
                var trigger = order switch
                {
                    "withdraw" or "withdraw-failed" => ProcessCompensationTrigger.Explicit,
                    _ when effect.NestedScope == "provisional" => ProcessCompensationTrigger.Explicit,
                    "short" or "stop" => ProcessCompensationTrigger.Failure,
                    _ => ProcessCompensationTrigger.Refusal
                };
                Assert.Equal(trigger, effect.Trigger);
                Assert.Equal(effect.Correction!.Contract.Definition.DefinitionId.Value == refuseUndo
                    ? ProcessCorrectionStatus.InterventionRequired : ProcessCorrectionStatus.Compensated, effect.Status);
            }
            if (scenario == ShippingCase.ReplacePayment && refuse == "book")
            {
                var original = Assert.Single(evidence.Effects, e => e.NestedScope == "provisional");
                var replacement = Assert.Single(evidence.Effects, e => e.NestedScope == "replacement");
                Assert.NotEqual(original.Forward.Emission, replacement.Forward.Emission);
                Assert.NotEqual(original.Correction!.Emission, replacement.Correction!.Emission);
            }
            Assert.Equal(sequence, string.Join(" ", calls.Select(c => RecordShippingCall(c.Name, c.Payload))));
            Assert.Equal(calls.Count, calls.Select(c => c.Key).Distinct().Count());
            Assert.Equal(calls.Where(c => c.Name is "authorize" or "revoke").Select(c => c.Name), reconciled);
        }

        await Run();
        var first = calls.ToArray();
        calls.Clear();
        authorizations = AuthorizationReceipts(scenario);
        reconciled.Clear();
        await Run();
        Assert.Equal(first, calls);

        RequestTerminalOutcome Decision(string name) => name == refuse || name == refuseUndo
            ? new RequestFailureOutcome(new("refused"), StringValue("declined"))
            : new RequestResultOutcome(new("committed"), StringValue(name switch
            {
                "authorize" => authorizations.Dequeue(),
                "reserve" => order == "short" ? "short" : "stock",
                _ => "ok"
            }));

        Task<DurableTaskDurableOperationAttemptResult> Attempt(DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            calls.Add((name, invocation.Request.Payload, invocation.DeduplicationKey));
            if (name is not ("release" or "revoke"))
                Assert.Equal(StringValue(order), invocation.Request.Payload);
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
            Assert.Equal(calls[^1].Payload, state.Request.Payload);
            reconciled.Add(name);
            return Task.FromResult(new DurableTaskDurableOperationReconciliationResult(
                new DurableOperationReconciledOutcome(Decision(name)), deadlineElapsed: false));
        }
    }

    const string StandardTrace = "reserve authorize book revoke(original) lookup(original)";
    const string ReplacementTrace = "reserve authorize revoke(provisional) lookup(provisional)";
    const string ReplacementFailure = ReplacementTrace +
        " authorize book revoke(replacement) lookup(replacement) release(stock)";
    const string BundlePrefix = "reserve reserve reserve reserve";
    const string BundleRefusal = BundlePrefix + " release(add-on) release(item) release(stock)";
    const string BundleReversal = BundlePrefix +
        " release(last) release(add-on) release(item) reserve book release(replacement) release(stock)";

    [Theory]
    [InlineData(true, ShippingCase.Standard, StandardTrace + " release(stock)")]
    [InlineData(false, ShippingCase.Standard, StandardTrace)]
    [InlineData(true, ShippingCase.ReplacePayment, ReplacementFailure)]
    [InlineData(false, ShippingCase.ReplacePayment, ReplacementTrace)]
    [InlineData(true, ShippingCase.RefuseLastItem, BundleRefusal)]
    [InlineData(true, ShippingCase.ReverseBundle, BundleReversal)]
    public async Task CompensationScopeResumesInNativeRuntimeWithOnlyDurableEvidence(
        bool resolved, ShippingCase scenario, string expected)
    {
        var (plan, bindings) = ShippingPlan(scenario);
        var start = Start(plan, "order-1").Receipt;
        var store = new InMemoryProcessDurableStore();
        var provider = new ShippingProvider(plan, scenario, resolved);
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
        Assert.Equal(expected, string.Join(" ", provider.Calls));
        var evidence = final.InspectCompensation(plan);
        Assert.Equal(!resolved, evidence.RequiresIntervention);
        if (!resolved) Assert.Contains(evidence.Effects, e => e.Status == ProcessCorrectionStatus.Unresolved);
        if (resolved)
        {
            Assert.Equal(ExecutionTerminalOutcomeKind.Failed, terminal.Kind);
            Assert.Equal(ObservationValue.FromObject(ShippingOutcome.Compensated), terminal.Detail?.Value?.Value);
            Assert.All(final.Inbox, item => Assert.NotNull(item.Receipt));
        }
        else
        {
            Assert.Equal(ExecutionTerminalOutcomeKind.None, terminal.Kind);
            Assert.Contains(final.DurableOperations, op => op.Status == DurableOperationStatus.EscalationRequired);
        }
    }

    sealed class ShippingProvider(CompiledProcessPlan plan, ShippingCase scenario, bool resolved) : IDurableOperationAdapter
    {
        // Script only provider replies. The Process must choose which receipts to reverse and when.
        readonly Queue<string> authorizations = AuthorizationReceipts(scenario);
        readonly Queue<string?> reservations = scenario switch
        {
            ShippingCase.RefuseLastItem => new(["stock", "item", "add-on", null]),
            ShippingCase.ReverseBundle => new(["stock", "item", "add-on", "last", "replacement"]),
            _ => new(["stock"])
        };
        public List<string> Calls { get; } = [];
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication, DurableOperationReconciliationCapability.Supported,
            [.. plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract).Distinct()]);

        public ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context, DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            Calls.Add(RecordShippingCall(name, invocation.Request.Payload));
            if (name == "revoke")
                return ValueTask.FromResult<DurableOperationAttemptObservation>(new DurableOperationFailureObservation(
                    new(DurableOperationFailurePhase.InCall, DurableOperationEffectEvidence.Ambiguous,
                        DurableOperationFailureDisposition.Retryable, "lost-reply")));
            var receipt = name switch
            {
                "reserve" => reservations.Dequeue(),
                "authorize" => authorizations.Dequeue(),
                "release" => "released",
                "book" => null,
                _ => throw new InvalidOperationException(name)
            };
            return ValueTask.FromResult<DurableOperationAttemptObservation>(new DurableOperationOutcomeObservation(
                receipt == null ? new RequestFailureOutcome(new("refused"), StringValue("declined"))
                    : new RequestResultOutcome(new("committed"), StringValue(receipt))));
        }

        public ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request)
        {
            Assert.Equal("revoke", request.Request.Contract.Definition.DefinitionId.Value);
            Calls.Add(RecordShippingCall("lookup", request.Request.Payload));
            return ValueTask.FromResult<DurableOperationReconciliationObservation>(resolved
                ? new DurableOperationReconciledOutcome(new RequestResultOutcome(new("committed"), StringValue("reversed")))
                : new DurableOperationUnresolved());
        }
    }

    [Theory]
    [InlineData("retain", "reserve")]
    [InlineData("undo", "reserve release")]
    public async Task CompensationScopeWithoutAutomaticPolicyOnlyUnwindsOnExplicitFailureRequest(string order, string expected)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var bindings = new DurableRequestBindingCatalog([BindShippingRequest(reserve), BindShippingRequest(release)]);
        var process = new ManualRecoveryProcess(bindings, reserve, release).Definition;
        var validation = InteractionContractCatalog.TryCreate([.. reserve.Documents, .. release.Documents], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        var plan = compiled.Plan!;
        var calls = new List<string>();
        var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan, Start(plan, order), bindings, UnexpectedOperation, Attempt, UnexpectedChildProcess,
            UnexpectedReconciliation, UnexpectedInteraction, TestDurableTimer, () => StartedAtUtc);
        Assert.Equal(ProcessActivationDisposition.Failed, result.Disposition);
        Assert.Equal(expected, string.Join(" ", calls));

        Task<DurableTaskDurableOperationAttemptResult> Attempt(DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            calls.Add(name);
            Assert.Equal(StringValue(name == "release" ? "reservation" : order), invocation.Request.Payload);
            return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                new DurableOperationOutcomeObservation(new RequestResultOutcome(new("committed"),
                    StringValue("reservation"))), deadlineElapsed: false));
        }
    }

    [Theory]
    [InlineData("ship", "reserve book publish", "shipped")]
    [InlineData("refused", "reserve book release", "booking refused")]
    [InlineData("label-failed", "reserve book publish", "label failed")]
    public async Task CompensationScopeEndsBeforePublicationAndLaterFailure(
        string order, string expected, string detail)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var book = Protocol("book");
        var booked = InteractionDocument("shipping/booked",
            new DomainEventContractDefinition(new(StringContract, new("shipping/booked/v1"))));
        DomainEventContractReference notification = new(Reference(booked));
        var bindings = new DurableRequestBindingCatalog([BindShippingRequest(reserve), BindShippingRequest(release),
            BindShippingRequest(book)]);
        var process = new BookingProcess(bindings, reserve, release, book, notification).Definition;
        var validation = InteractionContractCatalog.TryCreate(
            [.. reserve.Documents, .. release.Documents, .. book.Documents, booked], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        var plan = compiled.Plan!;
        var calls = new List<string>();
        var result = await DurableTaskSequentialProcessInterpreter.RunAsync(
            plan, Start(plan, order), bindings, UnexpectedOperation, Attempt, UnexpectedChildProcess,
            UnexpectedReconciliation, UnexpectedInteraction, TestDurableTimer, () => StartedAtUtc,
            publishDomainEvent: invocation =>
            {
                calls.Add("publish");
                Assert.Equal(notification, invocation.DomainEvent.Contract);
                Assert.Equal(StringValue("reservation"), invocation.DomainEvent.Payload);
                return Task.FromResult(DurableTaskDomainEventPublication.From(
                    invocation, StartedAtUtc.AddSeconds(1), new(StringValue("published"))));
            });
        Assert.Equal(expected, string.Join(" ", calls));
        Assert.Equal(order == "ship" ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
            result.Disposition);
        Assert.Equal(ObservationValue.FromString(detail), result.State.Terminal.Detail?.Value?.Value);

        Task<DurableTaskDurableOperationAttemptResult> Attempt(DurableOperationInvocation invocation)
        {
            var name = invocation.Request.Contract.Definition.DefinitionId.Value;
            calls.Add(name);
            Assert.Equal(StringValue(name == "release" ? "reservation" : order), invocation.Request.Payload);
            RequestTerminalOutcome outcome = order == "refused" && name == "book"
                ? new RequestFailureOutcome(new("refused"), StringValue("declined"))
                : new RequestResultOutcome(new("committed"), StringValue(name == "reserve" ? "reservation" : "ok"));
            return Task.FromResult(new DurableTaskDurableOperationAttemptResult(
                new DurableOperationOutcomeObservation(outcome), deadlineElapsed: false));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void CompensationScopeReferenceExecutionAssociatesRepeatedRequestsWithTheirOwnReceipts(
        int depth, bool refuseLastItem = false)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var book = Protocol("book");
        var protocols = new[] { reserve, release, book };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var process = depth switch
        {
            0 => new ShippingProcess(bindings, reserve, release, reserve, release, book).Definition,
            1 => new ReplacePaymentProcess(bindings, reserve, release, reserve, release, book).Definition,
            2 => new NestedReservationProcess(bindings, reserve, release, book).Definition,
            _ => throw new ArgumentOutOfRangeException(nameof(depth))
        };
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        var plan = compiled.Plan!;
        var start = Start(plan, "order-1");
        if (depth == 2)
        {
            // Only the explicitly reversed bundle gets its own reversal path.
            var reversals = plan.Definition.Nodes.OfType<RequestProcessNode>()
                .Where(node => node.Id.Value.Contains("/nested/", StringComparison.Ordinal)).ToArray();
            Assert.Equal(3, reversals.Length);
            Assert.All(reversals, node => Assert.Contains("/nested/bundle/compensate/", node.Id.Value));
        }
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var decision = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        HashSet<EmissionId> emissions = [];
        List<(string Name, string Input, string Output)> expected = [("reserve", "order-1", "receipt/a")];
        if (depth > 0)
        {
            expected.Add(("reserve", "order-1", "receipt/provisional"));
            if (depth == 2)
            {
                // A completed grandchild now belongs to the child, not the root.
                expected.Add(("reserve", "order-1", "receipt/add-on"));
                expected.Add(("reserve", "order-1", refuseLastItem ? "refused" : "receipt/last"));
                if (!refuseLastItem)
                    expected.Add(("release", "receipt/last", "released/last"));
                expected.Add(("release", "receipt/add-on", "released/add-on"));
            }
            expected.Add(("release", "receipt/provisional", "released/provisional"));
        }
        if (!refuseLastItem)
        {
            expected.Add(("reserve", "order-1", "receipt/b"));
            expected.Add(("book", "order-1", "refused"));
            expected.Add(("release", "receipt/b", "released/b"));
        }
        expected.Add(("release", "receipt/a", "released/a"));
        foreach (var (name, input, output) in expected)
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
            RequestTerminalOutcome outcome = output == "refused"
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
        Assert.Equal(ObservationValue.FromObject(ShippingOutcome.Compensated), decision.State.Terminal.Detail?.Value?.Value);
        Assert.Empty(decision.Emissions);
    }

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_CompensationScopeRecoversLostReversalBeforeReleasingInventory() =>
        RunShippingRecovery(ShippingCase.Standard, StandardTrace + " release(stock)");

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_NestedCompensationScopeReconcilesBeforeReplacingPayment() =>
        RunShippingRecovery(ShippingCase.ReplacePayment, ReplacementFailure);

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_CompensationScopeUnwindsCompletedGrandchildOnRefusal() =>
        RunShippingRecovery(ShippingCase.RefuseLastItem, BundleRefusal);

    [DurableTaskSchedulerFact]
    public Task SchedulerEmulator_CompensationScopeReversesGrandchildWithImmediateParentOnly() =>
        RunShippingRecovery(ShippingCase.ReverseBundle, BundleReversal);

    static async Task RunShippingRecovery(ShippingCase scenario, string sequence)
    {
        var (plan, bindings) = ShippingPlan(scenario);
        var adapter = new ShippingProvider(plan, scenario, true);
        var catalog = new DurableTaskSequentialProcessPlanCatalog([Physical(plan)],
            plan.Definition.Nodes.OfType<RequestProcessNode>().Select(node => node.Contract).Distinct().Select(contract =>
                bindings.TryResolve(contract, out var binding) ? binding! : throw new InvalidOperationException()),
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
        Assert.Equal(sequence, string.Join(" ", adapter.Calls));
        Assert.Equal(OrchestrationRuntimeStatus.Failed, completed.RuntimeStatus);
        Assert.Contains(nameof(DurableTaskProcessFailedException), completed.FailureDetails?.ErrorType);
    }
}

public enum ShippingOutcome
{
    Completed = 1, Rejected, Compensated, InterventionRequired, OutOfStock, Withdrew
}

internal sealed record Decisions(RequestProtocolOutcome<string> Committed, RequestProtocolOutcome<string> Refused);

[Process("shipping", revision: "1")]
internal sealed partial class ShippingProcess(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> authorize,
    RequestProtocol<string, Decisions> revoke,
    RequestProtocol<string, Decisions> book) : ProcessModel<string, ShippingOutcome>
{
    protected override async ProcessTask<ShippingOutcome> Execute(ProcessContext process, string order)
    {
        var scope = process.Scope("shipping", bindings, ShippingOutcome.InterventionRequired).CompensateOnFailure();
        var reservation = await scope.Effect(reserve, order, compensate: release,
            onRefused: ShippingOutcome.Rejected, id: new("reserve"));
        if (reservation == "short")
            return process.Fail(ShippingOutcome.OutOfStock);

        var authorization = await scope.Effect(authorize, order, compensate: revoke,
            onRefused: ShippingOutcome.Compensated, id: new("authorize"));
        if (order == "withdraw")
        {
            await scope.Compensate();
            return ShippingOutcome.Withdrew;
        }

        if (order == "withdraw-failed")
        {
            await scope.Compensate();
            return process.Fail(ShippingOutcome.OutOfStock);
        }

        await scope.Effect(book, order, onRefused: ShippingOutcome.Compensated, id: new("book"));
        return ShippingOutcome.Completed;
    }
}

[Process("shipping/invalid-receipt", revision: "1")]
internal sealed partial class IncompatibleReceiptProcess(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<int, Decisions> release) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var scope = process.Scope("shipping", bindings, "review").CompensateOnFailure();
        var receipt = await scope.Effect(reserve, order, compensate: release, onRefused: "declined");
        return process.Fail("failure");
    }
}

[Process("shipping/manual", revision: "1")]
internal sealed partial class ManualRecoveryProcess(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var scope = process.Scope("shipping", bindings, "review");
        var reservation = await scope.Effect(reserve, order, compensate: release, onRefused: "refused");
        if (order == "undo")
        {
            await scope.Compensate();
            return process.Fail("withdrawn");
        }

        return process.Fail("retain for review");
    }
}

[Process("shipping/booking", revision: "1")]
internal sealed partial class BookingProcess(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> book,
    DomainEventContractReference booked) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var scope = process.Scope("booking", bindings, "review").CompensateOnFailure();
        var reservation = await scope.Effect(reserve, order, compensate: release, onRefused: "out of stock");
        await scope.Effect(book, order, onRefused: "booking refused");
        await scope.Complete();

        await process.EmitEvent(booked, reservation);
        if (order == "label-failed")
            return process.Fail("label failed");
        return "shipped";
    }
}

[Process("shipping/replace-payment", revision: "1")]
internal sealed partial class ReplacePaymentProcess(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> authorize,
    RequestProtocol<string, Decisions> revoke,
    RequestProtocol<string, Decisions> book) : ProcessModel<string, ShippingOutcome>
{
    protected override async ProcessTask<ShippingOutcome> Execute(ProcessContext process, string order)
    {
        var shipping = process.Scope("shipping", bindings, ShippingOutcome.InterventionRequired).CompensateOnFailure();
        var stock = await shipping.Effect(reserve, order, release, ShippingOutcome.Rejected);

        var provisional = shipping.Nested("provisional");
        var initial = await provisional.Effect(authorize, order, revoke, ShippingOutcome.Compensated);
        await provisional.Compensate();

        var payment = shipping.Nested("replacement");
        var replacement = await payment.Effect(authorize, order, revoke, ShippingOutcome.Compensated);
        if (order == "stop")
            return process.Fail(ShippingOutcome.Compensated);
        await payment.Complete();

        await shipping.Effect(book, order, onRefused: ShippingOutcome.Compensated);
        return ShippingOutcome.Completed;
    }
}

[Process("shipping/nested-reservations", revision: "1")]
internal sealed partial class NestedReservationProcess(
    DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve,
    RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> book) : ProcessModel<string, ShippingOutcome>
{
    protected override async ProcessTask<ShippingOutcome> Execute(ProcessContext process, string order)
    {
        var shipping = process.Scope("shipping", bindings, ShippingOutcome.InterventionRequired);
        var original = await shipping.Effect(reserve, order, release, ShippingOutcome.Rejected);
        var bundle = shipping.Nested("bundle");
        var item = await bundle.Effect(reserve, order, release, ShippingOutcome.Compensated);
        var extra = bundle.Nested("extra");
        var addOn = await extra.Effect(reserve, order, release, ShippingOutcome.Compensated);
        await extra.Complete();
        var last = await bundle.Effect(reserve, order, release, ShippingOutcome.Compensated);
        await bundle.Compensate();
        var replacement = await shipping.Effect(reserve, order, release, ShippingOutcome.Compensated);
        await shipping.Effect(book, order, onRefused: ShippingOutcome.Compensated);
        return ShippingOutcome.Completed;
    }
}
