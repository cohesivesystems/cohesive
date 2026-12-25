using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;
using CanonicalProcessDefinition = Cohesive.Processes.IR.ProcessDefinition;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ProcessInterpreterRealizationTests
{
    static readonly ValueContract StringContract = new(new ScalarTypeRef(ScalarTypeKind.String));

    [Fact]
    public void RecoveryPolicyUsesCanonicalRequirementsAndRejectsMissingGuarantees()
    {
        var original = ReturnPlan();
        var options = new ProcessCompilationOptions(requiredGuarantees: ProcessRecoveryRequirements.WorkerTakeover);
        Assert.Equal(options, new ProcessCompilationOptions(requiredGuarantees: [.. ProcessRecoveryRequirements.WorkerTakeover.Reverse(), ProcessRecoveryRequirements.WorkerTakeover[0]]));
        Assert.Throws<ArgumentException>(() => new ProcessCompilationOptions(requiredGuarantees: [ProcessInterpreterRequirementKey.ForGuarantee("unknown")]));
        var plan = ProcessStaticCompiler.Compile(original.Document, original.ValidationContext, options).Plan!;
        var profile = Cohesive.Adapters.Postgres.PostgresProcessRecoveryProfile.Fenced;
        var report = ProcessRecoveryRequirements.Assess(plan, profile);
        Assert.True(report.IsRealizable);
        Assert.Equal(4, report.Decisions.Length);
        Assert.All(report.Inventory.Requirements, r => Assert.Contains(new ExecutionNodeId("return"), r.Nodes));
        foreach (var missing in ProcessRecoveryRequirements.WorkerTakeover)
        {
            var incomplete = new ProcessInterpreterCapabilityProfile(new("test/incomplete/v1"), profile.Target,
                [.. profile.Evidence.Where(e => e.Requirement != missing)]);
            var rejected = ProcessRecoveryRequirements.Assess(plan, incomplete);
            Assert.False(rejected.IsRealizable);
            Assert.Contains(rejected.Diagnostics, d => d.Requirement == missing
                && d.Code == ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing);
        }
        var scheduler = ProcessRecoveryRequirements.Assess(plan, Cohesive.Adapters.DurableTask.DurableTaskProcessTargetProfile.Executable);
        Assert.False(scheduler.IsRealizable);
        Assert.Contains(scheduler.Decisions, d => d.Requirement == ProcessInterpreterGuarantees.TransitionEffectFencing
            && d.Realization == CapabilityRealizationKind.Unavailable);
        Assert.False(ProcessRecoveryRequirements.Assess(plan, ProcessRecoveryRequirements.Unavailable).IsRealizable);
    }

    [Fact]
    public void EphemeralInventoryOmitsPersistentLifecycleButRetainsExplicitRecoveryDemands()
    {
        var plan = RequestPlan(out _);
        var durable = ProcessInterpreterRequirementCollector.Collect(plan);
        var ephemeral = ProcessInterpreterRequirementCollector.Collect(plan, ProcessExecutionLifetime.Ephemeral);
        Assert.Equal(ProcessExecutionLifetime.Ephemeral, ephemeral.Lifetime);
        Assert.Equal(ProcessExecutionLifetime.Durable, durable.Lifetime);
        Assert.Equal(new[] { ProcessInterpreterGuarantees.CheckpointPersistence, ProcessInterpreterGuarantees.ContinuationRestoration, ProcessInterpreterGuarantees.LifecycleControl, ProcessInterpreterGuarantees.DefinitionAndWorkerEvolution }.OrderBy(k => k.Name),
            durable.Requirements.Select(r => r.Key).Except(ephemeral.Requirements.Select(r => r.Key)).OrderBy(k => k.Name));
        Assert.Contains(ephemeral.Requirements, r => r.Key == ProcessInterpreterGuarantees.DurableRequestRecovery);
        Assert.Contains(ephemeral.Requirements, r => r.Key == ProcessInterpreterGuarantees.DeterministicReplay);
        Assert.Throws<ArgumentOutOfRangeException>(() => ProcessInterpreterRequirementCollector.Collect(plan, (ProcessExecutionLifetime)0));
    }

    [Fact]
    public void ConstructCatalog_IsAnExactProjectionOfTheClosedPersistedNodeUnion()
    {
        string[] expected =
        [
            ProcessWireNames.InvokeTransitionNode,
            ProcessWireNames.EvaluateRelationNode,
            ProcessWireNames.RequestNode,
            ProcessWireNames.EmitEventNode,
            ProcessWireNames.SendSignalNode,
            ProcessWireNames.ChoiceNode,
            ProcessWireNames.MatchNode,
            ProcessWireNames.ForkNode,
            ProcessWireNames.JoinNode,
            ProcessWireNames.AwaitMatchNode,
            ProcessWireNames.TimerNode,
            ProcessWireNames.ReplyNode,
            ProcessWireNames.DurableCutNode,
            ProcessWireNames.InvokeProcessNode,
            ProcessWireNames.ForEachPartitionNode,
            ProcessWireNames.RepeatAcrossActivationNode,
            ProcessWireNames.CancellationFinalizerNode,
            ProcessWireNames.ReturnNode,
            ProcessWireNames.FailNode
        ];
        var declaredDiscriminators = typeof(ProcessNode)
            .GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: false)
            .Select(static attribute => Assert.IsType<string>(attribute.TypeDiscriminator))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected.Order(StringComparer.Ordinal), declaredDiscriminators);
        Assert.Equal(
            declaredDiscriminators,
            ProcessNodeConstructCatalog.DeclaredRequirements.Select(static requirement => requirement.Name));
        Assert.All(
            ProcessNodeConstructCatalog.DeclaredRequirements,
            static requirement => Assert.Equal(ProcessInterpreterRequirementCategory.Construct, requirement.Category));
    }

    [Fact]
    public void Collector_DerivesRequestConstructGuaranteesAndExactLinkedEvidence()
    {
        var plan = RequestPlan(out var requestReference);

        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);

        Assert.Equal(plan.DefinitionReference, inventory.Definition);
        Assert.Equal(
            [ProcessWireNames.RequestNode, ProcessWireNames.ReturnNode],
            inventory.Requirements
                .Where(static requirement => requirement.Key.Category == ProcessInterpreterRequirementCategory.Construct)
                .Select(static requirement => requirement.Key.Name)
                .Order(StringComparer.Ordinal));
        var request = Assert.Single(
            inventory.Requirements,
            static requirement => requirement.Key
                == ProcessInterpreterRequirementKey.ForConstruct(ProcessWireNames.RequestNode));
        Assert.Equal(new ExecutionNodeId("request"), Assert.Single(request.Nodes));
        Assert.Equal(requestReference, Assert.Single(request.LinkedDefinitions));

        foreach (var guarantee in new[]
                 {
                     ProcessInterpreterGuarantees.InputAdmissionAndDisposition,
                     ProcessInterpreterGuarantees.DurableRequestRecovery,
                     ProcessInterpreterGuarantees.ExternalEffectDelivery
                 })
        {
            var requirement = Assert.Single(inventory.Requirements, candidate => candidate.Key == guarantee);
            Assert.Equal(new ExecutionNodeId("request"), Assert.Single(requirement.Nodes));
            Assert.Equal(requestReference, Assert.Single(requirement.LinkedDefinitions));
        }

        Assert.Contains(inventory.Requirements, static requirement =>
            requirement.Key == ProcessInterpreterGuarantees.ExactDefinitionPinning);
        Assert.DoesNotContain(inventory.Requirements, static requirement =>
            requirement.Key == ProcessInterpreterGuarantees.ForkJoinChildLineage);
        Assert.DoesNotContain(inventory.Requirements, static requirement =>
            requirement.Key == ProcessInterpreterGuarantees.WholeDefinitionAtomicity);
    }

    [Fact]
    public void RequestCollector_AcquiresTheExactExternalOperationRequirement()
    {
        var plan = RequestPlan(out var requestReference);

        var inventory = ProcessRequestRequirementCollector.Collect(plan);
        var requirement = Assert.Single(inventory.Requirements);

        Assert.Equal(plan.DefinitionReference, inventory.Definition);
        Assert.Equal(new ExecutionNodeId("request"), requirement.Node);
        Assert.Equal(ProcessRequestRequirementKind.ExternalOperation, requirement.Kind);
        Assert.Equal(new RequestContractReference(requestReference), requirement.Request);
    }

    [Fact]
    public void Collector_AccountsForEveryDeclaredGuaranteeAcrossRepresentativePlans()
    {
        var plans = new[]
        {
            RequestPlan(out _),
            RequestPlan(out _, cancellable: true),
            Postgres.PostgresAtomicProcessTests.RejectionPlan(),
            ParallelCompensationTests.Shipping().Plan,
            ParallelCompensationTests.Shipping(cancellable: true).Plan,
            ForkPlan(),
            ProcessDurableRuntimeTests.ReviewScope(ProcessControlTestFixture.Create()).Plan,
            DurableReadPlan(),
            Compile(
                new CanonicalProcessDefinition(
                    StringContract,
                    StringContract,
                    new("return"),
                    [new ReturnProcessNode(new("return"), Expr.Const("done"))],
                    ProcessRecoveryPolicy.ContinueAttempt),
                contracts: null,
                new(ProcessAtomicScopeDemand.WholeDefinition, ProcessRecoveryRequirements.WorkerTakeover))
        };

        var observed = plans
            .SelectMany(static plan => ProcessInterpreterRequirementCollector.Collect(plan).Requirements)
            .Where(static requirement => requirement.Key.Category == ProcessInterpreterRequirementCategory.Guarantee)
            .Select(static requirement => requirement.Key)
            .Distinct()
            .OrderBy(static requirement => requirement.Name, StringComparer.Ordinal);

        Assert.Equal(
            ProcessInterpreterGuarantees.All.OrderBy(static requirement => requirement.Name, StringComparer.Ordinal),
            observed);
    }

    [Fact]
    public void Compiler_ProducesExactlyOneDecisionForEveryInventoryRequirement()
    {
        var plan = ReturnPlan();
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var profile = Profile(inventory, static requirement => Native(requirement.Key));

        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);

        Assert.True(report.IsRealizable, Format(report.Diagnostics));
        Assert.Equal(ProcessInterpreterRealizationStatus.Realizable, report.Status);
        Assert.Equal(inventory.Requirements.Length, report.Decisions.Length);
        Assert.Empty(ProcessInterpreterRealizationLedger.ValidateCoverage(report.Inventory, report.Decisions));
        Assert.Equal(
            inventory.Requirements.Select(static requirement => requirement.Key),
            report.Decisions.Select(static decision => decision.Requirement));
        Assert.All(report.Decisions, static decision =>
            Assert.Equal(CapabilityRealizationKind.Native, decision.Realization));
    }

    [Fact]
    public void SettledResultRequiresAnExplicitTargetGuarantee()
    {
        var key = ProcessInterpreterGuarantees.SettledRequestResult;
        var ordinary = ProcessInterpreterRequirementCollector.Collect(RequestPlan(out _));
        Assert.DoesNotContain(ordinary.Requirements, r => r.Key == key);
        var (plan, _) = ParallelCompensationTests.Shipping();
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var profile = Profile(inventory, requirement => requirement.Key == key ? null : Native(requirement.Key));
        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);
        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, report.Status);
        var missing = Assert.Single(report.Diagnostics, d => d.Requirement == key);
        Assert.Equal(ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing, missing.Code);
        var expected = plan.Definition.Nodes.OfType<RequestProcessNode>().Where(r => r.SettledResult != null)
            .Select(r => r.Id.Value).Order(StringComparer.Ordinal);
        Assert.Equal(expected, missing.Nodes.Select(node => node.Value).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("forkJoinChildLineage")]
    [InlineData("durableRequestRecovery")]
    public void OwnedChecksAndFinalizerRequireRecoveryAndLineage(string guarantee)
    {
        var plan = OwnedChildScopeTests.ParentPlan();
        var key = ProcessInterpreterRequirementKey.ForGuarantee(guarantee);
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var profile = Profile(inventory, r => r.Key == key ? null : Native(r.Key));
        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);
        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, report.Status);
        var missing = Assert.Single(report.Diagnostics, d => d.Requirement == key);
        Assert.Equal(ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing, missing.Code);
        Assert.Equal(["checks", "withdraw"], missing.Nodes.Select(n => n.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ParallelCancellationRequiresExplicitTargetSupport()
    {
        var key = ProcessInterpreterGuarantees.ParallelReceiptCancellation;
        var ordinary = ProcessInterpreterRequirementCollector.Collect(ParallelCompensationTests.Shipping().Plan);
        Assert.DoesNotContain(ordinary.Requirements, r => r.Key == key);
        var (plan, _) = ParallelCompensationTests.Shipping(cancellable: true);
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var profile = Profile(inventory, r => r.Key == key ? null : Native(r.Key));
        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);
        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, report.Status);
        var missing = Assert.Single(report.Diagnostics, d => d.Requirement == key);
        Assert.Equal(ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing, missing.Code);
    }

    [Theory]
    [InlineData("receiptCancellation")]
    [InlineData("durableRequestRecovery")]
    [InlineData("externalEffectDelivery")]
    public void FulfillmentRequiresRecoveryGuaranteesAtAdmission(string guarantee)
    {
        var (plan, _) = ProcessCancellationCompensationTests.CancellableShippingPlan();
        var key = ProcessInterpreterRequirementKey.ForGuarantee(guarantee);
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var profile = Profile(inventory, r => r.Key == key ? null : Native(r.Key));
        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);
        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, report.Status);
        var missing = Assert.Single(report.Diagnostics, d => d.Requirement == key);
        Assert.Equal(ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing, missing.Code);
        var protocols = missing.Nodes.Select(id => Assert.IsType<RequestProcessNode>(plan.GetNode(id))
            .Contract.Definition.DefinitionId.Value).ToArray();
        Assert.Contains("reserve", protocols);
        Assert.Contains("authorize", protocols);
        Assert.Contains("book", protocols);
    }

    [Fact]
    public void ReceiptCancellationRequiresExplicitTargetSupport()
    {
        var ordinary = ProcessInterpreterRequirementCollector.Collect(RequestPlan(out _));
        var key = ProcessInterpreterGuarantees.ReceiptCancellation;
        Assert.DoesNotContain(ordinary.Requirements, r => r.Key == key);
        var plan = RequestPlan(out _, cancellable: true);
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var profile = Profile(inventory, requirement => requirement.Key == key ? null : Native(requirement.Key));
        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);
        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, report.Status);
        var diagnostic = Assert.Single(report.Diagnostics, d => d.Requirement == key);
        Assert.Equal(ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing, diagnostic.Code);
        Assert.Equal(new ExecutionNodeId("request"), Assert.Single(diagnostic.Nodes));
    }

    [Fact]
    public void Compiler_EmitsUnavailableDecisionWhenProfileOmitsARequirement()
    {
        var plan = ReturnPlan();
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var omitted = ProcessInterpreterRequirementKey.ForConstruct(ProcessWireNames.ReturnNode);
        var profile = Profile(
            inventory,
            requirement => requirement.Key == omitted ? null : Native(requirement.Key));

        var report = ProcessInterpreterRealizationCompiler.Compile(plan, profile);

        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, report.Status);
        Assert.Equal(
            CapabilityRealizationKind.Unavailable,
            Assert.Single(report.Decisions, decision => decision.Requirement == omitted).Realization);
        var diagnostic = Assert.Single(
            report.Diagnostics,
            candidate => candidate.Code == ProcessInterpreterRealizationDiagnosticCodes.RequirementMissing);
        Assert.Equal(omitted, diagnostic.Requirement);
        Assert.Equal(new ExecutionNodeId("return"), Assert.Single(diagnostic.Nodes));
        Assert.Empty(ProcessInterpreterRealizationLedger.ValidateCoverage(report.Inventory, report.Decisions));
    }

    [Fact]
    public void Compiler_DistinguishesUnavailableAmbiguousConstrainedAndInvalidEvidence()
    {
        var plan = ReturnPlan();
        var inventory = ProcessInterpreterRequirementCollector.Collect(plan);
        var selected = ProcessInterpreterRequirementKey.ForConstruct(ProcessWireNames.ReturnNode);

        var unavailable = ProcessInterpreterRealizationCompiler.Compile(
            plan,
            Profile(
                inventory,
                requirement => requirement.Key == selected
                    ? Evidence(requirement.Key, CapabilityRealizationKind.Unavailable, "unavailable")
                    : Native(requirement.Key)));
        Assert.Equal(ProcessInterpreterRealizationStatus.NotRealizable, unavailable.Status);
        Assert.Contains(unavailable.Diagnostics, static diagnostic =>
            diagnostic.Code == ProcessInterpreterRealizationDiagnosticCodes.RequirementUnavailable);

        var constrained = ProcessInterpreterRealizationCompiler.Compile(
            plan,
            Profile(
                inventory,
                requirement => requirement.Key == selected
                    ? Evidence(
                        requirement.Key,
                        CapabilityRealizationKind.Constrained,
                        "constrained",
                        boundaries: [new("limits/history-v1")])
                    : Native(requirement.Key)));
        Assert.True(constrained.IsRealizable, Format(constrained.Diagnostics));
        var constrainedDiagnostic = Assert.Single(
            constrained.Diagnostics,
            static diagnostic => diagnostic.Code
                == ProcessInterpreterRealizationDiagnosticCodes.RequirementConstrained);
        Assert.Equal(
            new ProcessInterpreterOperatingBoundaryId("limits/history-v1"),
            Assert.Single(constrainedDiagnostic.OperatingBoundaries));

        var ambiguousEvidence = Evidence(selected, CapabilityRealizationKind.Native, "ambiguous-a");
        var ambiguous = ProcessInterpreterRealizationCompiler.Compile(
            plan,
            Profile(
                inventory,
                requirement => requirement.Key == selected ? ambiguousEvidence : Native(requirement.Key),
                Evidence(selected, CapabilityRealizationKind.Native, "ambiguous-b")));
        Assert.Equal(ProcessInterpreterRealizationStatus.Invalid, ambiguous.Status);
        Assert.Contains(ambiguous.Diagnostics, static diagnostic =>
            diagnostic.Code == ProcessInterpreterRealizationDiagnosticCodes.StrategyAmbiguous);

        var invalid = ProcessInterpreterRealizationCompiler.Compile(
            plan,
            Profile(
                inventory,
                requirement => requirement.Key == selected
                    ? Evidence(requirement.Key, CapabilityRealizationKind.Composed, "invalid-composed")
                    : Native(requirement.Key)));
        Assert.Equal(ProcessInterpreterRealizationStatus.Invalid, invalid.Status);
        Assert.Contains(invalid.Diagnostics, static diagnostic =>
            diagnostic.Code == ProcessInterpreterRealizationDiagnosticCodes.CapabilityEvidenceInvalid);
    }

    [Fact]
    public void LedgerCoverageRejectsMissingDuplicatedAndUninventoriedDecisions()
    {
        var plan = ReturnPlan();
        var report = ProcessInterpreterRealizationCompiler.Compile(
            plan,
            Profile(
                ProcessInterpreterRequirementCollector.Collect(plan),
                static requirement => Native(requirement.Key)));
        Assert.True(report.IsRealizable, Format(report.Diagnostics));

        var missing = report.Decisions[0];
        var duplicated = report.Decisions[1];
        var extra = new ProcessInterpreterRealizationDecision(
            ProcessInterpreterRequirementKey.ForConstruct("futureNode"),
            CapabilityRealizationKind.Native,
            new("evidence/future-node"));
        var candidate = report.Decisions
            .Where(decision => decision.Requirement != missing.Requirement)
            .Append(duplicated)
            .Append(extra)
            .ToImmutableArray();

        var diagnostics = ProcessInterpreterRealizationLedger.ValidateCoverage(report.Inventory, candidate);

        Assert.Equal(3, diagnostics.Length);
        Assert.All(diagnostics, static diagnostic =>
            Assert.Equal(ProcessInterpreterRealizationDiagnosticCodes.LedgerCoverageMismatch, diagnostic.Code));
        Assert.Contains(diagnostics, diagnostic => diagnostic.Requirement == missing.Requirement);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Requirement == duplicated.Requirement);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Requirement == extra.Requirement);
    }

    [Fact]
    public void TargetNeutralContracts_DoNotReferenceDurableTaskAssemblies()
    {
        Assert.DoesNotContain(
            typeof(ProcessInterpreterCapabilityProfile).Assembly.GetReferencedAssemblies(),
            static assembly => assembly.Name?.Contains("DurableTask", StringComparison.OrdinalIgnoreCase) == true);
    }

    static CompiledProcessPlan DurableReadPlan()
    {
        var read = new ExecutionDefinitionReference(new("query/read"), new("1"),
            new(ExecutionDefinitionFingerprinter.Algorithm, ExecutionDefinitionFingerprinter.Canonicalization, new string('a', 64)));
        return Compile(new CanonicalProcessDefinition(StringContract, StringContract, new("read"), [
            new EvaluateRelationProcessNode(new("read"), read, Expr.BoundValue(ProcessBindingIds.Input),
                new(Edge("read-return", "return")), new(progress: ProcessReadProgress.Durable)),
            new ReturnProcessNode(new("return"), Expr.Const("done"))
        ], ProcessRecoveryPolicy.ContinueAttempt), contracts: null,
            definitions: [new(read, ProcessDefinitionLinkKind.RelationQuery, StringContract, StringContract)]);
    }

    static CompiledProcessPlan ReturnPlan() => Compile(
        new CanonicalProcessDefinition(
            StringContract,
            StringContract,
            new("return"),
            [new ReturnProcessNode(new("return"), Expr.Const("done"))],
            ProcessRecoveryPolicy.ContinueAttempt),
        contracts: null);

    static CompiledProcessPlan RequestPlan(out ExecutionDefinitionReference requestReference, bool cancellable = false)
    {
        var requestDocument = RequestDocument();
        requestReference = Reference(requestDocument);
        return Compile(
            new CanonicalProcessDefinition(
                StringContract,
                StringContract,
                new("request"),
                [
                    new RequestProcessNode(
                        new("request"),
                        new(requestReference),
                        Expr.BoundValue(ProcessBindingIds.Input),
                        [
                            new(
                                new("request/accepted"),
                                new("accepted"),
                                new(Edge("edge/request-return", "return")),
                                cancellable ? new(Edge("edge/request-cancel", "return")) : null)
                        ]),
                    new ReturnProcessNode(new("return"), Expr.Const("done"))
                ],
                ProcessRecoveryPolicy.ContinueAttempt),
            Catalog(requestDocument));
    }

    static CompiledProcessPlan ForkPlan() => Compile(
        new CanonicalProcessDefinition(
            StringContract,
            StringContract,
            new("fork"),
            [
                new ForkProcessNode(
                    new("fork"),
                    [new(new("fork/branch"), Edge("edge/fork-branch-join", "join"))],
                    new("join")),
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
                new ReturnProcessNode(new("return"), Expr.Const("done"))
            ],
            ProcessRecoveryPolicy.ContinueAttempt),
        contracts: null);

    static CompiledProcessPlan Compile(
        CanonicalProcessDefinition definition,
        InteractionContractCatalog? contracts,
        ProcessCompilationOptions? options = null,
        IEnumerable<ProcessDefinitionLink>? definitions = null)
    {
        var document = ProcessDefinitionDocuments.Create(
            new("process/interpreter-realization-tests"),
            new("revision/1"),
            definition,
            Provenance());
        var result = ProcessStaticCompiler.Compile(
            document,
            new ProcessDefinitionValidationContext(interactionContracts: contracts, definitions: definitions),
            options ?? ProcessCompilationOptions.Default);
        Assert.True(result.IsSuccessful, Format(result.Validation));
        return Assert.IsType<CompiledProcessPlan>(result.Plan);
    }

    static ProcessInterpreterCapabilityProfile Profile(
        ProcessInterpreterRequirementInventory inventory,
        Func<ProcessInterpreterRequirement, ProcessInterpreterCapabilityEvidence?> create,
        params ReadOnlySpan<ProcessInterpreterCapabilityEvidence> additional)
    {
        var evidence = inventory.Requirements
            .Select(create)
            .Where(static candidate => candidate is not null)
            .Cast<ProcessInterpreterCapabilityEvidence>()
            .Concat(additional.ToArray())
            .ToImmutableArray();
        return new(
            new("tests/process-interpreter-profile/v1"),
            new("tests/process-interpreter"),
            evidence);
    }

    static ProcessInterpreterCapabilityEvidence Native(ProcessInterpreterRequirementKey requirement) =>
        Evidence(requirement, CapabilityRealizationKind.Native, "native");

    static ProcessInterpreterCapabilityEvidence Evidence(
        ProcessInterpreterRequirementKey requirement,
        CapabilityRealizationKind realization,
        string suffix,
        ImmutableArray<ProcessInterpreterCapabilityEvidenceId> auxiliaries = default,
        ImmutableArray<ProcessInterpreterOperatingBoundaryId> boundaries = default) => new(
            new($"evidence/{requirement.Category}/{requirement.Name}/{suffix}"),
            requirement,
            realization,
            auxiliaries,
            boundaries);

    static ExecutionDefinitionDocument RequestDocument() => InteractionContractDocuments.Create(
        new("interaction/request/interpreter-realization-tests"),
        new("revision/1"),
        new RequestContractDefinition(
            new(StringContract, new("request/v1")),
            new RequestResponseObligation(
                [
                    new RequestResultDefinition(
                        new("accepted"),
                        new(StringContract, new("accepted/v1")))
                ],
                RequestOptionalTerminalSemantics.Unsupported,
                RequestOptionalTerminalSemantics.Unsupported,
                RequestResultDisposition.Observe,
                RequestResultDisposition.Reject,
                RequestResultDisposition.ReusePriorDisposition,
                RequestRetrySemantics.StableIdentity,
                RequestResolutionSemantics.Reconcile,
                RequestResolutionSemantics.Escalate,
                TimeSpan.FromDays(30))),
        Provenance());

    static InteractionContractCatalog Catalog(params ExecutionDefinitionDocument[] documents)
    {
        var validation = InteractionContractCatalog.TryCreate(documents, out var catalog);
        Assert.True(validation.IsValid, Format(validation));
        return Assert.IsType<InteractionContractCatalog>(catalog);
    }

    static ExecutionDefinitionReference Reference(ExecutionDefinitionDocument document) => new(
        document.Metadata.DefinitionId,
        document.Metadata.RevisionId,
        document.Metadata.Fingerprint);

    static ProcessEdge Edge(string id, string target) => new(new(id), new(target));

    static ExecutionProvenance Provenance() => new(
        new("process-interpreter-realization-tests", "1"),
        new("tests/execution-kernel/process-interpreter-realization"),
        DocumentOrigin.Generated);

    static string Format(DocumentValidationResult validation) => string.Join(
        Environment.NewLine,
        validation.Diagnostics.Select(static diagnostic =>
            $"{diagnostic.Code} at {diagnostic.Location}: {diagnostic.Message}"));

    static string Format(IEnumerable<ProcessInterpreterRealizationDiagnostic> diagnostics) => string.Join(
        Environment.NewLine,
        diagnostics.Select(static diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));
}
