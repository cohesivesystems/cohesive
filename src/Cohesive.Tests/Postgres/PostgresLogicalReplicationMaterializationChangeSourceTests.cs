using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Acquisition;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Physical;
using Cohesive.Storage.Materialization;
using Cohesive.Tests.Storage;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed partial class PostgresRelationQuerySourceReaderTests
{
    internal static PullChangeSourceConformanceCase CreatePullChangeSourceConformanceCase() => new(
        Adapter: "PostgreSQL logical replication",
        SettlementCapability: MaterializationCapabilityKind.SourceSettlement,
        ObserveBaselineReplayAsync: ObservePullBaselineReplayAsync,
        ObservePositionedRedeliveryAsync: ObservePullPositionedRedeliveryAsync,
        ObserveExplicitSettlementAsync: ObservePullExplicitSettlementAsync,
        ObserveCancellationAsync: ObservePullCancellationAsync,
        ObserveAffinityRejectionsAsync: ObservePullAffinityRejectionsAsync);

    static async Task<PullBaselineReplayObservation> ObservePullBaselineReplayAsync()
    {
        const int MaximumItems = 1;
        var conformance = await CreatePullConformanceFixtureAsync();
        await using var fixture = conformance.Fixture;
        var first = await fixture.Source.ReadPageAsync(
            context: OperationContext.Create(),
            request: new(
                read: fixture.Read,
                scope: fixture.Source.Scope,
                continuation: null,
                maximumItems: MaximumItems,
                maximumBytes: 1_000_000));
        var continuation = PullChangeSourceConformanceInputs.RequireContinuation(first);
        var resumed = await fixture.Source.ReadPageAsync(
            context: OperationContext.Create(),
            request: new(
                read: fixture.Read,
                scope: fixture.Source.Scope,
                continuation: continuation,
                maximumItems: MaximumItems,
                maximumBytes: 1_000_000));
        var replayed = await fixture.Source.ReadPageAsync(
            context: OperationContext.Create(),
            request: new(
                read: fixture.Read,
                scope: fixture.Source.Scope,
                continuation: continuation,
                maximumItems: MaximumItems,
                maximumBytes: 1_000_000));

        return new(
            MaximumItems: MaximumItems,
            MaximumBytes: 1_000_000,
            First: first,
            Resumed: resumed,
            Replayed: replayed,
            ProviderReadAttempts: conformance.Baseline.Commands.Count);
    }

    static async Task<PullPositionedRedeliveryObservation> ObservePullPositionedRedeliveryAsync()
    {
        const int MaximumDeliveries = 1;
        var conformance = await CreatePullConformanceFixtureAsync();
        await using var fixture = conformance.Fixture;
        var captured = await CaptureConformanceChangeStartAsync(
            fixture: fixture,
            transactionId: 90,
            subjectIdentity: "item-a");
        var settlementAttemptsBefore = fixture.Protocol.Settlements.Count;
        var request = new MaterializationChangeReadRequest(
            scope: fixture.Source.Scope,
            afterPosition: captured,
            maximumDeliveries: MaximumDeliveries,
            maximumBytes: 1_000_000);
        var initial = await fixture.Source.ReadChangesAsync(
            context: OperationContext.Create(),
            request: request);
        var redelivered = await fixture.Source.ReadChangesAsync(
            context: OperationContext.Create(),
            request: request);

        return new(
            Scope: fixture.Source.Scope,
            CapturedPosition: captured,
            MaximumDeliveries: MaximumDeliveries,
            MaximumBytes: 1_000_000,
            Initial: initial,
            Redelivered: redelivered,
            ProviderSettlementAttemptsBeforeReads: settlementAttemptsBefore,
            ProviderSettlementAttemptsAfterReads: fixture.Protocol.Settlements.Count);
    }

    static async Task<PullExplicitSettlementObservation> ObservePullExplicitSettlementAsync()
    {
        var conformance = await CreatePullConformanceFixtureAsync();
        await using var fixture = conformance.Fixture;
        var captured = await CaptureConformanceChangeStartAsync(
            fixture: fixture,
            transactionId: 91,
            subjectIdentity: "item-a");
        var page = await fixture.Source.ReadChangesAsync(
            context: OperationContext.Create(),
            request: new(
                scope: fixture.Source.Scope,
                afterPosition: captured,
                maximumDeliveries: 1,
                maximumBytes: 1_000_000));
        var settlement = (IMaterializationSettlingSource)fixture.Source;
        var checkpoint = new MaterializationCheckpointId("conformance/checkpoint");
        var context = OperationContext.Create();
        var request = new MaterializationSourceSettlementRequest(
            id: PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(
                checkpoint: checkpoint,
                position: page.ThroughPosition),
            checkpoint: checkpoint,
            position: page.ThroughPosition,
            requestedAtUtc: context.UtcNow.ToUniversalTime());
        var stateBefore = fixture.Protocol.Deployment.ConfirmedFlushPosition.ToString();

        var acknowledged = await settlement.SettleAsync(
            context: context,
            request: request);
        var replayed = await settlement.SettleAsync(
            context: context,
            request: request);

        return new(
            SettlementPortAvailable: true,
            SettlementCapabilityAdvertised: fixture.Source.Descriptor.CapabilityProfile.Evidence.Any(
                static evidence => evidence.Capability == MaterializationCapabilityKind.SourceSettlement),
            Acknowledged: acknowledged,
            Replayed: replayed,
            ProviderSettlementAttempts: fixture.Protocol.Settlements.Count,
            ProviderSettlementStateBefore: stateBefore,
            ProviderSettlementStateAfter: fixture.Protocol.Deployment.ConfirmedFlushPosition.ToString());
    }

    static async Task<PullCancellationObservation> ObservePullCancellationAsync()
    {
        var conformance = await CreatePullConformanceFixtureAsync();
        await using var fixture = conformance.Fixture;
        var captured = await CaptureConformanceChangeStartAsync(
            fixture: fixture,
            transactionId: 92,
            subjectIdentity: "item-a");
        var providerReadsBefore = fixture.Protocol.Reads.Count;
        var providerSettlementsBefore = fixture.Protocol.Settlements.Count;
        var providerSettlementStateBefore = fixture.Protocol.Deployment.ConfirmedFlushPosition.ToString();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        var canceledContext = OperationContext.Create(cancellationToken: cancellation.Token);
        var changeReadCancellationObserved = false;
        try
        {
            _ = await fixture.Source.ReadChangesAsync(
                context: canceledContext,
                request: new(
                    scope: fixture.Source.Scope,
                    afterPosition: captured,
                    maximumDeliveries: 1,
                    maximumBytes: 1_000_000));
        }
        catch (OperationCanceledException)
        {
            changeReadCancellationObserved = true;
        }

        var checkpoint = new MaterializationCheckpointId("conformance/canceled-checkpoint");
        var settlementRequest = new MaterializationSourceSettlementRequest(
            id: PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(
                checkpoint: checkpoint,
                position: captured),
            checkpoint: checkpoint,
            position: captured,
            requestedAtUtc: DateTimeOffset.UtcNow);
        var settlementCancellationObserved = false;
        try
        {
            _ = await fixture.Source.SettleAsync(
                context: canceledContext,
                request: settlementRequest);
        }
        catch (OperationCanceledException)
        {
            settlementCancellationObserved = true;
        }

        return new(
            ChangeReadCancellationObserved: changeReadCancellationObserved,
            SettlementCancellationObserved: settlementCancellationObserved,
            ProviderReadAttemptsBefore: providerReadsBefore,
            ProviderReadAttemptsAfter: fixture.Protocol.Reads.Count,
            ProviderSettlementAttemptsBefore: providerSettlementsBefore,
            ProviderSettlementAttemptsAfter: fixture.Protocol.Settlements.Count,
            ProviderSettlementStateBefore: providerSettlementStateBefore,
            ProviderSettlementStateAfter: fixture.Protocol.Deployment.ConfirmedFlushPosition.ToString());
    }

    static async Task<PullAffinityRejectionObservation> ObservePullAffinityRejectionsAsync()
    {
        var conformance = await CreatePullConformanceFixtureAsync();
        await using var fixture = conformance.Fixture;
        var first = await fixture.Source.ReadPageAsync(
            context: OperationContext.Create(),
            request: new(
                read: fixture.Read,
                scope: fixture.Source.Scope,
                continuation: null,
                maximumItems: 1,
                maximumBytes: 1_000_000));
        var continuation = PullChangeSourceConformanceInputs.RequireContinuation(first);
        var captured = await fixture.Source.CaptureCurrentPositionAsync(
            context: OperationContext.Create(),
            scope: fixture.Source.Scope);
        var foreignScope = PullChangeSourceConformanceInputs.ForeignScope(fixture.Source.Scope);
        var providerReadsBefore = PullConformanceProviderReads(conformance);
        var providerSettlementsBefore = fixture.Protocol.Settlements.Count;

        var scopeMismatchRejected = false;
        try
        {
            _ = await fixture.Source.CaptureCurrentPositionAsync(
                context: OperationContext.Create(),
                scope: foreignScope);
        }
        catch (ArgumentException)
        {
            scopeMismatchRejected = true;
        }

        var readMismatchRejected = false;
        try
        {
            _ = new MaterializationSourcePageRequest(
                read: PullChangeSourceConformanceInputs.AlternateRead(fixture.Read),
                scope: fixture.Source.Scope,
                continuation: continuation,
                maximumItems: 1,
                maximumBytes: 1_000_000);
        }
        catch (ArgumentException)
        {
            readMismatchRejected = true;
        }

        var positionMismatchRejected = false;
        try
        {
            _ = new MaterializationChangeReadRequest(
                scope: foreignScope,
                afterPosition: captured,
                maximumDeliveries: 1,
                maximumBytes: 1_000_000);
        }
        catch (ArgumentException)
        {
            positionMismatchRejected = true;
        }

        return new(
            ScopeMismatchRejected: scopeMismatchRejected,
            ReadMismatchRejected: readMismatchRejected,
            PositionMismatchRejected: positionMismatchRejected,
            ProviderReadAttemptsBefore: providerReadsBefore,
            ProviderReadAttemptsAfter: PullConformanceProviderReads(conformance),
            ProviderSettlementAttemptsBefore: providerSettlementsBefore,
            ProviderSettlementAttemptsAfter: fixture.Protocol.Settlements.Count);
    }

    static async ValueTask<(LogicalFixture Fixture, TableExecutor Baseline)> CreatePullConformanceFixtureAsync()
    {
        TableExecutor baseline = new(
        [
            new(Id: "item-a", Name: "Alpha", Optional: null, ParentId: "parent-1"),
            new(Id: "item-b", Name: "Beta", Optional: null, ParentId: "parent-1"),
            new(Id: "item-c", Name: "Gamma", Optional: null, ParentId: "parent-1")
        ]);
        var fixture = await CreateLogicalFixtureAsync(
            replicaIdentityKind: PostgresLogicalReplicationReplicaIdentityKind.Full,
            baselineExecutor: baseline.ExecuteAsync);
        return (fixture, baseline);
    }

    static async ValueTask<MaterializationSourcePosition> CaptureConformanceChangeStartAsync(
        LogicalFixture fixture,
        uint transactionId,
        string subjectIdentity)
    {
        var captured = await fixture.Source.CaptureCurrentPositionAsync(
            context: OperationContext.Create(),
            scope: fixture.Source.Scope);
        fixture.Protocol.Deployment = fixture.Protocol.Deployment with
        {
            CurrentWalPosition = new(250)
        };
        fixture.Protocol.Batch = new(
            Transactions:
            [
                Transaction(
                    transactionId: transactionId,
                    endPosition: 250,
                    mutations:
                    [
                        new PostgresLogicalReplicationMutation(
                            Ordinal: 0,
                            Kind: PostgresLogicalReplicationMutationKind.Insert,
                            ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                            OldRow: null,
                            NewRow: Row(
                                Value(columnName: "load_id", value: subjectIdentity),
                                Value(columnName: "load_name", value: "Alpha")))
                    ])
            ],
            ScannedThrough: new(250),
            ReachedUpperBoundary: true);
        return captured;
    }

    static int PullConformanceProviderReads(
        (LogicalFixture Fixture, TableExecutor Baseline) conformance) =>
        conformance.Baseline.Commands.Count
        + conformance.Fixture.Protocol.InspectCount
        + conformance.Fixture.Protocol.Reads.Count;

    [Fact]
    public async Task LogicalReplication_RootedPlanRetainsTransactionAndSettlementEvidence()
    {
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full);
        var input = Assert.Single(RootedPlan(fixture.Source.Descriptor).Inputs);
        Assert.Equal(FieldPath.FromField("id"), input.Route.Key);
        Assert.Equal(fixture.Source.Descriptor.Source, input.Source);
        var delivery = input.Decisions.Single(d => d.Requirement.Capability == MaterializationCapabilityKind.SourceChangeDelivery);
        Assert.Contains(MaterializationGuaranteeKind.TransactionAlignedDelivery, delivery.Evidence!.Guarantees);
        Assert.Contains(MaterializationGuaranteeKind.RetainedHistoryStart, delivery.Evidence.Guarantees);
        Assert.Contains(input.Decisions, d => d.Requirement.Capability == MaterializationCapabilityKind.SourceSettlement);
    }

    static RootedSynchronizationPlan RootedPlan(MaterializationSourceDescriptor descriptor)
    {
        var branch = RelationQuery.Expression().Rooted<CanonicalItem>(item => item.Id);
        var relation = branch.Project<CanonicalRow>().Identity(row => row.Id)
            .Field(row => row.Name, branch.Root, item => item.Name).BuildRelation(new("items"));
        var result = Materialization.Synchronize(new("items"), relation)
            .From<CanonicalItem>(new("items-feed"), descriptor, maximumItems: 5, maximumBytes: 4096)
            .Compile();
        return Assert.IsType<RootedSynchronizationPlan>(result.Artifact);
    }

    static RootedSubscription Subscribe(LogicalFixture fixture, RecordingTarget target)
    {
        var plan = RootedPlan(fixture.Source.Descriptor);
        return new(plan, new Dictionary<MaterializationChangeFeedId, MaterializationPartitionSourceBinding>
        {
            [plan.Inputs.Single().Feed] = new(fixture.Source.Scope.Input, fixture.Source.Scope, fixture.Source)
        }, target);
    }

    sealed class DeliveryOnly(IMaterializationPullChangeSource inner) : IMaterializationPullChangeSource
    {
        public MaterializationQuerySourceDescriptor Descriptor { get; } = new(inner.Descriptor.RelationReader,
            new(new("current"), MaterializationEndpointRole.Source, inner.Descriptor.Source.Value,
            [new(new("changes"), MaterializationCapabilityKind.SourceChangeDelivery, CapabilityRealizationKind.Native,
                [MaterializationGuaranteeKind.BaselinePlusCatchUp, MaterializationGuaranteeKind.AtLeastOnceDelivery,
                 MaterializationGuaranteeKind.CompleteMutationDelivery, MaterializationGuaranteeKind.BeforeImage],
                [new(MaterializationLimitKind.ChangeItems, 5), new(MaterializationLimitKind.ReadBytes, 4096)], ["test"])]));

        public ValueTask<MaterializationSourcePage> ReadPageAsync(OperationContext context,
            MaterializationSourcePageRequest request) => inner.ReadPageAsync(context, request);

        public ValueTask<MaterializationSourcePosition> CaptureCurrentPositionAsync(OperationContext context,
            MaterializationSourceScope scope) => inner.CaptureCurrentPositionAsync(context, scope);

        public ValueTask<MaterializationChangePage> ReadChangesAsync(OperationContext context,
            MaterializationChangeReadRequest request) => inner.ReadChangesAsync(context, request);
    }

    [Fact]
    public async Task LogicalReplication_RootedCurrentCutRequiresNoSettlement()
    {
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full);
        var source = new DeliveryOnly(fixture.Source);
        var scope = fixture.Source.Scope;
        var plan = RootedPlan(source.Descriptor);
        var bindings = new Dictionary<MaterializationChangeFeedId, MaterializationPartitionSourceBinding>
        {
            [plan.Inputs.Single().Feed] = new(scope.Input, scope, source)
        };
        var target = new RecordingTarget();
        Assert.Throws<ArgumentException>(() => new RootedSubscription(RootedPlan(fixture.Source.Descriptor), bindings, target));
        var subscription = new RootedSubscription(plan, bindings, target);
        await subscription.ProvisionAsync();
        Assert.Null(target.Saved!.Settlement);
        fixture.Protocol.Batch = new([], new(200), ReachedUpperBoundary: true);
        Assert.Equal(0, await subscription.PollAsync());
        Assert.Equal(new PostgresLogicalReplicationWalPosition(100), fixture.Protocol.Deployment.ConfirmedFlushPosition);
    }

    sealed class RecordingTarget : IRootedCheckpointTarget
    {
        internal RootedCheckpoint? Saved;
        internal int Applied;

        public Task<RootedCheckpoint?> ReadAsync(RootedSynchronizationInput input, CancellationToken ct) =>
            Task.FromResult(Saved);

        public Task<long> CommitAsync(RootedSynchronizationInput input, RootedCheckpoint? expected,
            RootedCheckpoint next, ImmutableArray<MaterializationChangeDelivery> changes, CancellationToken ct)
        {
            Assert.Equal(expected, Saved);
            Saved = next;
            Applied += changes.Length;
            if (!changes.IsEmpty) throw new IOException("Lost commit response.");
            return Task.FromResult(0L);
        }
    }

    [Fact]
    public async Task LogicalReplication_RootedRestartSettlesCommittedPageWithoutReapplying()
    {
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full);
        var target = new RecordingTarget();
        var subscription = Subscribe(fixture, target);
        await subscription.ProvisionAsync();
        var start = target.Saved;
        await subscription.ProvisionAsync();
        Assert.Same(start, target.Saved);
        fixture.Protocol.Batch = new([
            Transaction(transactionId: 31, endPosition: 200, new PostgresLogicalReplicationMutation(
                Ordinal: 0, Kind: PostgresLogicalReplicationMutationKind.Insert,
                ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full, OldRow: null,
                NewRow: Row(Value("load_id", "item-a"), Value("load_name", "Alpha"))))
        ], new(200), ReachedUpperBoundary: true);
        await Assert.ThrowsAsync<IOException>(() => subscription.PollAsync());
        Assert.Equal(1, target.Applied);
        Assert.Equal(new PostgresLogicalReplicationWalPosition(100), fixture.Protocol.Deployment.ConfirmedFlushPosition);
        var read = Assert.Single(fixture.Protocol.Reads);
        Assert.Equal(5, read.PreferredMaximumMutations);
        Assert.Equal(4096, read.PreferredMaximumBytes);

        fixture.Protocol.Batch = new([], new(200), ReachedUpperBoundary: true);
        Assert.Equal(0, await Subscribe(fixture, target).PollAsync());
        Assert.Equal(new PostgresLogicalReplicationWalPosition(200), fixture.Protocol.Deployment.ConfirmedFlushPosition);
        Assert.Equal(1, target.Applied);
    }

    [Fact]
    public async Task LogicalReplication_RootedLostHistoryCannotResetProgress()
    {
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full);
        var target = new RecordingTarget();
        var subscription = Subscribe(fixture, target);
        await subscription.ProvisionAsync();
        var start = target.Saved;
        fixture.Protocol.Deployment = fixture.Protocol.Deployment with
        {
            RestartPosition = new(120), ConfirmedFlushPosition = new(120)
        };
        var error = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(() => subscription.PollAsync());
        Assert.Equal(PostgresLogicalReplicationFailureKind.PositionUnavailable, error.FailureKind);
        Assert.Same(start, target.Saved);
        Assert.Empty(fixture.Protocol.Reads);
    }

    [Fact]
    public async Task LogicalReplication_RootedRejectsMissingFeedAndChangedSettlementBeforeReading()
    {
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full);
        var target = new RecordingTarget();
        Assert.Throws<ArgumentException>(() => new RootedSubscription(RootedPlan(fixture.Source.Descriptor),
            new Dictionary<MaterializationChangeFeedId, MaterializationPartitionSourceBinding>(), target));
        var subscription = Subscribe(fixture, target);
        await subscription.ProvisionAsync();
        target.Saved = target.Saved! with { Settlement = null };
        await Assert.ThrowsAsync<InvalidOperationException>(() => subscription.PollAsync());
        Assert.Empty(fixture.Protocol.Reads);
    }

    [Fact]
    public async Task LogicalReplication_KeyChangeRemainsAdjacentAndTransactionAligned()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        fixture.Protocol.Batch = new(
        [
            Transaction(
                transactionId: 17,
                endPosition: 200,
                new PostgresLogicalReplicationMutation(
                    Ordinal: 0,
                    Kind: PostgresLogicalReplicationMutationKind.Update,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: Row(Value("load_id", "item-old"), Value("load_name", "Old Name")),
                    NewRow: Row(Value("load_id", "item-new"), Toast("load_name"))))
        ],
            ScannedThrough: new(200),
            ReachedUpperBoundary: true);
        var context = OperationContext.Create();
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            context,
            fixture.Source.Scope);

        var page = await fixture.Source.ReadChangesAsync(
            context,
            new(
                fixture.Source.Scope,
                retained,
                maximumDeliveries: 1,
                maximumBytes: fixture.Policy.MaximumTransactionBytes));

        Assert.Equal(MaterializationChangePageState.CaughtUp, page.State);
        Assert.Equal(2, page.Deliveries.Length);
        Assert.Equal(MaterializationChangeKind.Delete, page.Deliveries[0].Change.Kind);
        Assert.Equal("item-old", page.Deliveries[0].Change.SubjectIdentity);
        Assert.Equal(MaterializationChangeKind.Create, page.Deliveries[1].Change.Kind);
        Assert.Equal("item-new", page.Deliveries[1].Change.SubjectIdentity);
        Assert.Contains(
            page.Deliveries[0].Change.Before!.Fields,
            static field => field.Value?.String == "Old Name");
        Assert.Contains(
            page.Deliveries[1].Change.After!.Fields,
            static field => field.Value?.String == "Old Name");
        Assert.NotEqual(page.Deliveries[0].Id, page.Deliveries[1].Id);
        var invocation = Assert.Single(fixture.Protocol.Reads);
        Assert.Equal(1, invocation.PreferredMaximumMutations);
        Assert.Equal(fixture.Policy.MaximumTransactionChanges, invocation.MaximumTransactionMutations);
        Assert.Empty(fixture.Protocol.Settlements);
        var deliveryEvidence = Assert.Single(
            fixture.Source.Descriptor.CapabilityProfile.Evidence,
            static evidence => evidence.Capability == MaterializationCapabilityKind.SourceChangeDelivery);
        Assert.Contains(MaterializationGuaranteeKind.TransactionAlignedDelivery, deliveryEvidence.Guarantees);
        Assert.Contains(MaterializationGuaranteeKind.BeforeImage, deliveryEvidence.Guarantees);

        var replay = await fixture.Source.ReadChangesAsync(
            context,
            new(
                fixture.Source.Scope,
                retained,
                maximumDeliveries: 1,
                maximumBytes: fixture.Policy.MaximumTransactionBytes));
        Assert.Equal(
            page.Deliveries.Select(static delivery => delivery.Id),
            replay.Deliveries.Select(static delivery => delivery.Id));
    }

    [Fact]
    public async Task LogicalReplication_DefaultDeleteRetainsIdentityWithoutClaimingBeforeImage()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Default,
            fixedWidthOnly: true);
        fixture.Protocol.Batch = new(
        [
            Transaction(
                transactionId: 18,
                endPosition: 200,
                new PostgresLogicalReplicationMutation(
                    Ordinal: 0,
                    Kind: PostgresLogicalReplicationMutationKind.Delete,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Default,
                    OldRow: Row(Value("load_id", Guid.Parse("7d2cf66e-2fb7-4fa4-af87-8fd45debc764"))),
                    NewRow: null))
        ],
            ScannedThrough: new(200),
            ReachedUpperBoundary: true);
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        var page = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(
                fixture.Source.Scope,
                retained,
                maximumDeliveries: 10,
                maximumBytes: fixture.Policy.MaximumTransactionBytes));

        var delivery = Assert.Single(page.Deliveries);
        Assert.Equal(MaterializationChangeKind.Delete, delivery.Change.Kind);
        Assert.Equal("7d2cf66e-2fb7-4fa4-af87-8fd45debc764", delivery.Change.SubjectIdentity);
        Assert.Null(delivery.Change.Before);
        Assert.Null(delivery.Change.After);
        var evidence = Assert.Single(
            fixture.Source.Descriptor.CapabilityProfile.Evidence,
            static item => item.Capability == MaterializationCapabilityKind.SourceChangeDelivery);
        Assert.DoesNotContain(MaterializationGuaranteeKind.BeforeImage, evidence.Guarantees);
    }

    [Fact]
    public async Task LogicalReplication_FixedPartitionFiltersRowsAndProjectsPartitionMoves()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            replicaIdentityKind: PostgresLogicalReplicationReplicaIdentityKind.Full,
            partitionTenant: "tenant-a");
        fixture.Protocol.Batch = new(
        [
            Transaction(
                transactionId: 181,
                endPosition: 200,
                new(
                    Ordinal: 0,
                    Kind: PostgresLogicalReplicationMutationKind.Insert,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: null,
                    NewRow: Row(Value("load_id", "outside-create"), Value("load_name", "Outside"), Value("tenant_id", "tenant-b"))),
                new(
                    Ordinal: 1,
                    Kind: PostgresLogicalReplicationMutationKind.Insert,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: null,
                    NewRow: Row(Value("load_id", "inside-create"), Value("load_name", "Inside"), Value("tenant_id", "tenant-a"))),
                new(
                    Ordinal: 2,
                    Kind: PostgresLogicalReplicationMutationKind.Update,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: Row(Value("load_id", "move-out"), Value("load_name", "Move out"), Value("tenant_id", "tenant-a")),
                    NewRow: Row(Value("load_id", "move-out"), Value("load_name", "Move out"), Value("tenant_id", "tenant-b"))),
                new(
                    Ordinal: 3,
                    Kind: PostgresLogicalReplicationMutationKind.Update,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: Row(Value("load_id", "move-in"), Value("load_name", "Move in"), Value("tenant_id", "tenant-b")),
                    NewRow: Row(Value("load_id", "move-in"), Value("load_name", "Move in"), Value("tenant_id", "tenant-a"))),
                new(
                    Ordinal: 4,
                    Kind: PostgresLogicalReplicationMutationKind.Update,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: Row(Value("load_id", "outside-update"), Value("load_name", "Before"), Value("tenant_id", "tenant-b")),
                    NewRow: Row(Value("load_id", "outside-update"), Value("load_name", "After"), Value("tenant_id", "tenant-b"))),
                new(
                    Ordinal: 5,
                    Kind: PostgresLogicalReplicationMutationKind.Delete,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: Row(Value("load_id", "outside-delete"), Value("load_name", "Outside"), Value("tenant_id", "tenant-b")),
                    NewRow: null),
                new(
                    Ordinal: 6,
                    Kind: PostgresLogicalReplicationMutationKind.Delete,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: Row(Value("load_id", "inside-delete"), Value("load_name", "Inside"), Value("tenant_id", "tenant-a")),
                    NewRow: null))
        ],
            ScannedThrough: new(200),
            ReachedUpperBoundary: true);
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        var page = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(
                fixture.Source.Scope,
                retained,
                maximumDeliveries: 10,
                maximumBytes: fixture.Policy.MaximumTransactionBytes));

        Assert.Equal(
            [
                MaterializationChangeKind.Create,
                MaterializationChangeKind.Delete,
                MaterializationChangeKind.Create,
                MaterializationChangeKind.Delete
            ],
            page.Deliveries.Select(static delivery => delivery.Change.Kind));
        Assert.Equal(
            ["inside-create", "move-out", "move-in", "inside-delete"],
            page.Deliveries.Select(static delivery => delivery.Change.SubjectIdentity));
        Assert.All(page.Deliveries, delivery => Assert.Equal(fixture.Source.Scope, delivery.Change.Scope));
    }

    [Fact]
    public async Task LogicalReplication_SettlementIsExactIdempotentAndNeverOccursDuringRead()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        fixture.Protocol.Batch = new(
        [
            Transaction(
                transactionId: 19,
                endPosition: 200,
                new PostgresLogicalReplicationMutation(
                    Ordinal: 0,
                    Kind: PostgresLogicalReplicationMutationKind.Insert,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: null,
                    NewRow: Row(Value("load_id", "item-a"), Value("load_name", "Alpha"))))
        ],
            ScannedThrough: new(200),
            ReachedUpperBoundary: true);
        var context = OperationContext.Create();
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            context,
            fixture.Source.Scope);
        var page = await fixture.Source.ReadChangesAsync(
            context,
            new(
                fixture.Source.Scope,
                retained,
                maximumDeliveries: 10,
                maximumBytes: fixture.Policy.MaximumTransactionBytes));
        Assert.Empty(fixture.Protocol.Settlements);
        var checkpoint = new MaterializationCheckpointId("checkpoint-1");
        var request = new MaterializationSourceSettlementRequest(
            PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(
                checkpoint,
                page.ThroughPosition),
            checkpoint,
            page.ThroughPosition,
            context.UtcNow.ToUniversalTime());

        var acknowledged = await fixture.Source.SettleAsync(context, request);
        var replayed = await fixture.Source.SettleAsync(context, request);

        Assert.Equal(MaterializationSourceSettlementDisposition.Acknowledged, acknowledged.Disposition);
        Assert.Equal(MaterializationSourceSettlementDisposition.Replayed, replayed.Disposition);
        Assert.Equal(acknowledged.Receipt, replayed.Receipt);
        Assert.Equal(new PostgresLogicalReplicationWalPosition(200), Assert.Single(fixture.Protocol.Settlements));

        var alreadyConfirmedPosition = fixture.Source.CreatePosition(
            PostgresLogicalReplicationPositionKind.WalCut,
            new(150));
        var alreadyConfirmedCheckpoint = new MaterializationCheckpointId("checkpoint-2");
        var alreadyConfirmed = await fixture.Source.SettleAsync(
            context,
            new(
                PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(
                    alreadyConfirmedCheckpoint,
                    alreadyConfirmedPosition),
                alreadyConfirmedCheckpoint,
                alreadyConfirmedPosition,
                context.UtcNow.ToUniversalTime()));
        Assert.Equal(MaterializationSourceSettlementDisposition.Replayed, alreadyConfirmed.Disposition);
        Assert.Equal(2, fixture.Protocol.Settlements.Count);
        Assert.Equal(new PostgresLogicalReplicationWalPosition(200), fixture.Protocol.Deployment.ConfirmedFlushPosition);
    }

    [Fact]
    public async Task LogicalReplication_BoundedReceiptsRecheckEvictedProgressAndRejectReusedIds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresLogicalReplicationSourcePolicy(maximumCachedSettlements: 0));
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full, new(maximumCachedSettlements: 1));
        var context = OperationContext.Create();
        var position = await fixture.Source.CaptureRetainedStartPositionAsync(context, fixture.Source.Scope);
        MaterializationSourceSettlementRequest Request(MaterializationCheckpointId checkpoint) =>
            new(PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(checkpoint, position),
                checkpoint, position, context.UtcNow);
        var first = Request(new("first"));
        var second = Request(new("second"));
        await fixture.Source.SettleAsync(context, first);
        await fixture.Source.SettleAsync(context, second);
        await fixture.Source.SettleAsync(context, second);
        Assert.Equal(2, fixture.Protocol.Settlements.Count);
        var conflict = await fixture.Source.SettleAsync(context,
            new(first.Id, second.Checkpoint, position, context.UtcNow));
        Assert.Equal(MaterializationSourceSettlementDisposition.IdentityConflict, conflict.Disposition);
        Assert.Equal(2, fixture.Protocol.Settlements.Count);
        var replay = await fixture.Source.SettleAsync(context, first);
        Assert.Equal(MaterializationSourceSettlementDisposition.Replayed, replay.Disposition);
        Assert.Equal(3, fixture.Protocol.Settlements.Count);
    }

    [Fact]
    public async Task LogicalReplication_SettlementReplayAcceptsConcurrentSlotAdvance()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var position = fixture.Source.CreatePosition(
            PostgresLogicalReplicationPositionKind.WalCut,
            new(150));
        fixture.Protocol.ConfirmedBeforeNextSettlement = new(175);
        var checkpoint = new MaterializationCheckpointId("concurrent-settlement-checkpoint");

        var result = await fixture.Source.SettleAsync(
            OperationContext.Create(),
            new(
                PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(checkpoint, position),
                checkpoint,
                position,
                DateTimeOffset.UtcNow));

        Assert.Equal(MaterializationSourceSettlementDisposition.Replayed, result.Disposition);
        Assert.Equal(position, result.Receipt!.Position);
        Assert.Equal(new PostgresLogicalReplicationWalPosition(175), fixture.Protocol.Deployment.ConfirmedFlushPosition);
    }

    [Fact]
    public async Task LogicalReplication_SettlementReplayAcceptsPostSendConcurrentSlotAdvance()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var position = fixture.Source.CreatePosition(
            PostgresLogicalReplicationPositionKind.WalCut,
            new(150));
        fixture.Protocol.ConfirmedAfterNextSettlement = new(175);
        var checkpoint = new MaterializationCheckpointId("post-send-concurrent-settlement-checkpoint");

        var result = await fixture.Source.SettleAsync(
            OperationContext.Create(),
            new(
                PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(checkpoint, position),
                checkpoint,
                position,
                DateTimeOffset.UtcNow));

        Assert.Equal(MaterializationSourceSettlementDisposition.Replayed, result.Disposition);
        Assert.Equal(position, result.Receipt!.Position);
        Assert.Equal(new PostgresLogicalReplicationWalPosition(175), fixture.Protocol.Deployment.ConfirmedFlushPosition);
    }

    [Fact]
    public async Task LogicalReplication_RejectsTamperingAndConfirmedAheadBeforeStreaming()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var position = fixture.Source.CreatePosition(
            PostgresLogicalReplicationPositionKind.WalCut,
            new(150));
        var tampered = new MaterializationSourcePosition(
            position.FormatVersion,
            position.Scope,
            string.Concat(position.Value.AsSpan(0, position.Value.Length - 1), "x"));
        Assert.NotEqual(position.Value, tampered.Value);
        var inspectCount = fixture.Protocol.InspectCount;

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(
                fixture.Source.Scope,
                tampered,
                maximumDeliveries: 10,
                maximumBytes: fixture.Policy.MaximumTransactionBytes)).AsTask());
        Assert.Equal(inspectCount, fixture.Protocol.InspectCount);

        fixture.Protocol.Deployment = fixture.Protocol.Deployment with
        {
            ConfirmedFlushPosition = new(160)
        };
        var exception = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(() =>
            fixture.Source.ReadChangesAsync(
                OperationContext.Create(),
                new(
                    fixture.Source.Scope,
                    position,
                    maximumDeliveries: 10,
                    maximumBytes: fixture.Policy.MaximumTransactionBytes)).AsTask());
        Assert.Equal(PostgresLogicalReplicationFailureKind.PositionUnavailable, exception.FailureKind);
        Assert.Empty(fixture.Protocol.Reads);
    }

    [Fact]
    public async Task LogicalReplication_RotatedSlotGenerationRejectsPriorPositionBeforeProviderIo()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var priorGenerationPosition = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);
        var rotatedBinding = new PostgresLogicalReplicationBinding(
            publicationName: fixture.Binding.PublicationName,
            slotName: fixture.Binding.SlotName,
            slotGeneration: "generation-2",
            expectedReplicaIdentity: fixture.Binding.ExpectedReplicaIdentity,
            beforeImageRequirement: fixture.Binding.BeforeImageRequirement);
        var rotatedSource = await PostgresLogicalReplicationMaterializationChangeSource.CreateAsync(
            reader: fixture.Reader,
            placement: fixture.Placement,
            runtimeBinding: fixture.RuntimeBinding,
            binding: rotatedBinding,
            protocol: fixture.Protocol,
            positionAuthenticationKey: ContinuationAuthenticationKey,
            policy: fixture.Policy);
        var inspectedBeforeRead = fixture.Protocol.InspectCount;

        await Assert.ThrowsAsync<ArgumentException>(() => rotatedSource.ReadChangesAsync(
            OperationContext.Create(),
            new(
                rotatedSource.Scope,
                priorGenerationPosition,
                maximumDeliveries: 10,
                maximumBytes: fixture.Policy.MaximumTransactionBytes)).AsTask());

        Assert.Equal(inspectedBeforeRead, fixture.Protocol.InspectCount);
        Assert.Empty(fixture.Protocol.Reads);
        Assert.Empty(fixture.Protocol.Settlements);
    }

    [Fact]
    public async Task LogicalReplication_PreflightRejectsPublicationAndSlotMismatchBeforeChangeIo()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var validDeployment = fixture.Protocol.Deployment;
        var inspectCount = fixture.Protocol.InspectCount;

        fixture.Protocol.Deployment = validDeployment with { IncludesTable = false };
        var publication = await Assert.ThrowsAsync<PostgresLogicalReplicationProtocolException>(() =>
            CreateSourceAsync().AsTask());

        fixture.Protocol.Deployment = validDeployment with { OutputPlugin = "test_decoding" };
        var slot = await Assert.ThrowsAsync<PostgresLogicalReplicationProtocolException>(() =>
            CreateSourceAsync().AsTask());

        Assert.Equal(PostgresLogicalReplicationFailureKind.PublicationMismatch, publication.FailureKind);
        Assert.Equal(PostgresLogicalReplicationFailureKind.SlotUnavailable, slot.FailureKind);
        Assert.Equal(inspectCount + 2, fixture.Protocol.InspectCount);
        Assert.Empty(fixture.Protocol.Reads);
        Assert.Empty(fixture.Protocol.Settlements);

        ValueTask<PostgresLogicalReplicationMaterializationChangeSource> CreateSourceAsync() =>
            PostgresLogicalReplicationMaterializationChangeSource.CreateAsync(
                reader: fixture.Reader,
                placement: fixture.Placement,
                runtimeBinding: fixture.RuntimeBinding,
                binding: fixture.Binding,
                protocol: fixture.Protocol,
                positionAuthenticationKey: ContinuationAuthenticationKey,
                policy: fixture.Policy);
    }

    [Fact]
    public async Task LogicalReplication_HealthPollingReportsRetentionDanger()
    {
        var policy = new PostgresLogicalReplicationSourcePolicy(
            maximumTransactionChanges: 10,
            maximumTransactionBytes: 1_000_000,
            maximumTransactionsPerRead: 4,
            maximumReconnectAttempts: 0,
            retentionDangerBytes: 100);
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full,
            policy);
        fixture.Protocol.Deployment = fixture.Protocol.Deployment with
        {
            RestartPosition = new(50),
            CurrentWalPosition = new(200),
            SafeWalBytes = 50
        };

        var health = await fixture.Source.InspectHealthAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        Assert.Equal(PostgresLogicalReplicationHealthState.RetentionDanger, health.State);
        Assert.Equal(150, health.RetainedWalBytes);
        Assert.Equal(100, health.EstimatedPendingWalBytes);
        Assert.Equal(50, health.RemainingSafeWalBytes);
    }

    [Theory]
    [InlineData(PostgresRelationQueryScalarType.Numeric, true)]
    [InlineData(PostgresRelationQueryScalarType.Text, true)]
    [InlineData(PostgresRelationQueryScalarType.Bytea, true)]
    [InlineData(PostgresRelationQueryScalarType.Boolean, false)]
    [InlineData(PostgresRelationQueryScalarType.Int32, false)]
    [InlineData(PostgresRelationQueryScalarType.Int64, false)]
    [InlineData(PostgresRelationQueryScalarType.Uuid, false)]
    public void LogicalReplication_ScalarCatalogIdentifiesUnchangedToastRisk(
        PostgresRelationQueryScalarType scalarType,
        bool expected) => Assert.Equal(
        expected,
        PostgresRelationQueryScalarCatalog.MayUseUnchangedToast(scalarType));

    [Fact]
    public async Task LogicalReplication_NonFullPreflightRejectsToastableProjection()
    {
        var exception = await Assert.ThrowsAsync<PostgresLogicalReplicationProtocolException>(async () =>
            await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Default));

        Assert.Equal(PostgresLogicalReplicationFailureKind.ReplicaIdentityMismatch, exception.FailureKind);
        Assert.Contains("unchanged-toast", exception.EvidenceReference, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogicalReplication_ActiveSlotAfterConfirmationRetriesWithoutResendingFeedback()
    {
        var observer = new CollectingObserver();
        var policy = new PostgresLogicalReplicationSourcePolicy(maximumReconnectAttempts: 1, reconnectDelay: TimeSpan.Zero);
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full, policy, observer: observer);
        var context = OperationContext.Create();
        var position = fixture.Source.CreatePosition(PostgresLogicalReplicationPositionKind.WalCut, new(150));
        var checkpoint = new MaterializationCheckpointId("confirmed");
        var request = new MaterializationSourceSettlementRequest(
            PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(checkpoint, position),
            checkpoint, position, context.UtcNow.ToUniversalTime());
        var result = await fixture.Source.SettleAsync(context, request);
        Assert.Equal(MaterializationSourceSettlementDisposition.Acknowledged, result.Disposition);
        fixture.Protocol.ActiveInspections = 1;
        await fixture.Source.ReadChangesAsync(context, new(fixture.Source.Scope, position, 10, 1_000_000));
        Assert.Single(fixture.Protocol.Settlements);
        Assert.Single(fixture.Protocol.Reads);
        Assert.Contains(observer.Operations, observation =>
            observation.Disposition == PostgresLogicalReplicationOperationDisposition.Retrying
            && observation.FailureKind == PostgresLogicalReplicationFailureKind.SlotBusy);
    }

    [Fact]
    public async Task LogicalReplication_ActiveSlotExhaustsRetryBudgetWithoutOpeningAnotherStream()
    {
        var policy = new PostgresLogicalReplicationSourcePolicy(maximumReconnectAttempts: 2, reconnectDelay: TimeSpan.Zero);
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full, policy);
        var context = OperationContext.Create();
        var position = await fixture.Source.CaptureRetainedStartPositionAsync(context, fixture.Source.Scope);
        fixture.Protocol.ActiveInspections = 3;
        var before = fixture.Protocol.InspectCount;
        var error = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(async () =>
            await fixture.Source.ReadChangesAsync(context, new(fixture.Source.Scope, position, 10, 1_000_000)));
        Assert.Equal(PostgresLogicalReplicationFailureKind.SlotBusy, error.FailureKind);
        Assert.Equal(3, fixture.Protocol.InspectCount - before);
        Assert.Empty(fixture.Protocol.Reads);
    }

    [Fact]
    public async Task LogicalReplication_RestartWaitsForPreviousBackendToReleaseSlot()
    {
        var policy = new PostgresLogicalReplicationSourcePolicy(maximumReconnectAttempts: 1, reconnectDelay: TimeSpan.Zero);
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full, policy);
        fixture.Protocol.ActiveInspections = 1;
        var before = fixture.Protocol.InspectCount;
        await PostgresLogicalReplicationMaterializationChangeSource.CreateAsync(
            fixture.Reader, fixture.Placement, fixture.RuntimeBinding, fixture.Binding, fixture.Protocol,
            ContinuationAuthenticationKey, policy);
        Assert.Equal(2, fixture.Protocol.InspectCount - before);
    }

    [Fact]
    public async Task LogicalReplication_WorkerResumesAfterSlotContentionAndStopsOnIncompatibleSlot()
    {
        var policy = new PostgresLogicalReplicationSourcePolicy(maximumReconnectAttempts: 0);
        await using var fixture = await CreateLogicalFixtureAsync(PostgresLogicalReplicationReplicaIdentityKind.Full, policy);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = OperationContext.Create(cancellationToken: deadline.Token);
        var position = await fixture.Source.CaptureRetainedStartPositionAsync(context, fixture.Source.Scope);
        fixture.Protocol.ActiveInspections = 1;
        var attempts = 0;
        var error = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(() =>
            PostgresRootedRowsWorker<object>.PollAsync(TimeSpan.FromMilliseconds(5), async _ =>
            {
                attempts++;
                await fixture.Source.ReadChangesAsync(context, new(fixture.Source.Scope, position, 10, 1_000_000));
                // Once the read succeeds, the next poll must propagate a permanent fault.
                fixture.Protocol.Deployment = fixture.Protocol.Deployment with { OutputPlugin = "test_decoding" };
            }, deadline.Token));
        Assert.Equal(PostgresLogicalReplicationFailureKind.SlotUnavailable, error.FailureKind);
        Assert.Equal(3, attempts);
        Assert.Single(fixture.Protocol.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogicalReplication_TransientReadRetriesFromExactAfterPosition(bool busySlot)
    {
        var observer = new CollectingObserver();
        var policy = new PostgresLogicalReplicationSourcePolicy(
            maximumTransactionChanges: 10,
            maximumTransactionBytes: 1_000_000,
            maximumTransactionsPerRead: 4,
            maximumReconnectAttempts: 1,
            reconnectDelay: TimeSpan.Zero);
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full,
            policy,
            observer: observer);
        var failure = busySlot
            ? PostgresNpgsqlLogicalReplicationProtocol.ProviderFailure("read/provider",
                new PostgresException("slot active", "ERROR", "ERROR", PostgresErrorCodes.ObjectInUse))
            : new PostgresLogicalReplicationProtocolException(
                PostgresLogicalReplicationFailureKind.Transient, isTransient: true, "tests/transient-read");
        fixture.Protocol.ReadFailures.Enqueue(failure);
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        var page = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(fixture.Source.Scope, retained, maximumDeliveries: 10, maximumBytes: 1_000_000));

        Assert.Equal(MaterializationChangePageState.CaughtUp, page.State);
        Assert.Equal(2, fixture.Protocol.Reads.Count);
        Assert.Equal(fixture.Protocol.Reads[0].AfterPosition, fixture.Protocol.Reads[1].AfterPosition);
        Assert.Contains(observer.Operations, observation =>
            observation.Disposition == PostgresLogicalReplicationOperationDisposition.Retrying
            && observation.FailureKind == failure.FailureKind);
    }

    [Fact]
    public async Task LogicalReplication_PositionAffinitySurvivesPolicyRetuning()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var position = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);
        var retuned = await PostgresLogicalReplicationMaterializationChangeSource.CreateAsync(
            fixture.Reader,
            fixture.Placement,
            fixture.RuntimeBinding,
            fixture.Binding,
            fixture.Protocol,
            ContinuationAuthenticationKey,
            new PostgresLogicalReplicationSourcePolicy(
                maximumTransactionChanges: 20,
                maximumTransactionBytes: 2_000_000,
                maximumTransactionsPerRead: 8,
                maximumReconnectAttempts: 0));

        var page = await retuned.ReadChangesAsync(
            OperationContext.Create(),
            new(retuned.Scope, position, maximumDeliveries: 10, maximumBytes: 1_000_000));

        Assert.Equal(MaterializationChangePageState.CaughtUp, page.State);
    }

    [Fact]
    public async Task LogicalReplication_CancellationCannotAdvanceReadOrSettlement()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var position = fixture.Source.CreatePosition(
            PostgresLogicalReplicationPositionKind.WalCut,
            new(150));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var context = OperationContext.Create(cancellationToken: cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Source.ReadChangesAsync(
            context,
            new(fixture.Source.Scope, position, maximumDeliveries: 10, maximumBytes: 1_000_000)).AsTask());
        var checkpoint = new MaterializationCheckpointId("canceled-checkpoint");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Source.SettleAsync(
            context,
            new(
                PostgresLogicalReplicationMaterializationChangeSource.CreateSettlementId(checkpoint, position),
                checkpoint,
                position,
                DateTimeOffset.UtcNow)).AsTask());

        Assert.Empty(fixture.Protocol.Reads);
        Assert.Empty(fixture.Protocol.Settlements);
        Assert.Equal(new PostgresLogicalReplicationWalPosition(100), fixture.Protocol.Deployment.ConfirmedFlushPosition);
    }

    [Fact]
    public async Task LogicalReplication_AffinityDriftAndRetentionExpiryFailClosed()
    {
        await using var drifted = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        drifted.Protocol.Deployment = drifted.Protocol.Deployment with
        {
            SystemIdentifier = "replacement-postgres-system"
        };
        var drift = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(() =>
            drifted.Source.CaptureCurrentPositionAsync(
                OperationContext.Create(),
                drifted.Source.Scope).AsTask());
        Assert.Equal(PostgresLogicalReplicationFailureKind.SlotGenerationMismatch, drift.FailureKind);

        await using var expired = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var retained = await expired.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            expired.Source.Scope);
        expired.Protocol.Deployment = expired.Protocol.Deployment with
        {
            RestartPosition = new(120),
            ConfirmedFlushPosition = new(120)
        };
        var retention = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(() =>
            expired.Source.ReadChangesAsync(
                OperationContext.Create(),
                new(expired.Source.Scope, retained, maximumDeliveries: 10, maximumBytes: 1_000_000)).AsTask());
        Assert.Equal(PostgresLogicalReplicationFailureKind.PositionUnavailable, retention.FailureKind);
        Assert.Empty(expired.Protocol.Reads);
    }

    [Fact]
    public async Task LogicalReplication_PaginatesTransactionsAndReportsFilteredWalProgress()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        var firstTransaction = Transaction(
            transactionId: 31,
            endPosition: 120,
            new PostgresLogicalReplicationMutation(
                Ordinal: 0,
                Kind: PostgresLogicalReplicationMutationKind.Insert,
                ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                OldRow: null,
                NewRow: Row(Value("load_id", "item-a"), Value("load_name", "Alpha"))));
        var secondTransaction = Transaction(
            transactionId: 32,
            endPosition: 160,
            new PostgresLogicalReplicationMutation(
                Ordinal: 0,
                Kind: PostgresLogicalReplicationMutationKind.Insert,
                ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                OldRow: null,
                NewRow: Row(Value("load_id", "item-b"), Value("load_name", "Beta"))));
        fixture.Protocol.Batch = new([firstTransaction, secondTransaction], new(200), ReachedUpperBoundary: true);
        var position = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        var first = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(fixture.Source.Scope, position, maximumDeliveries: 1, maximumBytes: 1_000_000));
        fixture.Protocol.Batch = new([secondTransaction], new(180), ReachedUpperBoundary: false);
        var second = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(fixture.Source.Scope, first.ThroughPosition, maximumDeliveries: 1, maximumBytes: 1_000_000));
        fixture.Protocol.Batch = new([], new(190), ReachedUpperBoundary: false);
        var filtered = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(fixture.Source.Scope, second.ThroughPosition, maximumDeliveries: 1, maximumBytes: 1_000_000));
        fixture.Protocol.Batch = new([], new(200), ReachedUpperBoundary: true);
        var caughtUp = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(fixture.Source.Scope, filtered.ThroughPosition, maximumDeliveries: 1, maximumBytes: 1_000_000));

        Assert.Equal("item-a", Assert.Single(first.Deliveries).Change.SubjectIdentity);
        Assert.Equal("item-b", Assert.Single(second.Deliveries).Change.SubjectIdentity);
        Assert.Equal(MaterializationChangePageState.MoreAvailable, first.State);
        Assert.Equal(MaterializationChangePageState.MoreAvailable, second.State);
        Assert.Empty(filtered.Deliveries);
        Assert.Equal(MaterializationChangePageState.Progressed, filtered.State);
        Assert.Equal(MaterializationChangePageState.CaughtUp, caughtUp.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogicalReplication_EnforcesProviderAndCanonicalTransactionCaps(bool canonicalProjection)
    {
        var policy = new PostgresLogicalReplicationSourcePolicy(
            maximumTransactionChanges: 1,
            maximumTransactionBytes: 1_000_000,
            maximumTransactionsPerRead: 4,
            maximumReconnectAttempts: 0);
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full,
            policy);
        var first = new PostgresLogicalReplicationMutation(
            Ordinal: 0,
            Kind: canonicalProjection
                ? PostgresLogicalReplicationMutationKind.Update
                : PostgresLogicalReplicationMutationKind.Insert,
            ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
            OldRow: canonicalProjection
                ? Row(Value("load_id", "item-old"), Value("load_name", "Old"))
                : null,
            NewRow: Row(
                Value("load_id", canonicalProjection ? "item-new" : "item-a"),
                Value("load_name", "New")));
        var mutations = canonicalProjection
            ? new[] { first }
            : new[]
            {
                first,
                new(
                    Ordinal: 1,
                    Kind: PostgresLogicalReplicationMutationKind.Insert,
                    ReplicaIdentity: PostgresLogicalReplicationReplicaIdentityKind.Full,
                    OldRow: null,
                    NewRow: Row(Value("load_id", "item-b"), Value("load_name", "Beta")))
            };
        fixture.Protocol.Batch = new(
            [Transaction(transactionId: 33, endPosition: 200, mutations)],
            new(200),
            ReachedUpperBoundary: true);
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        var exception = await Assert.ThrowsAsync<PostgresLogicalReplicationException>(() =>
            fixture.Source.ReadChangesAsync(
                OperationContext.Create(),
                new(fixture.Source.Scope, retained, maximumDeliveries: 1, maximumBytes: 1_000_000)).AsTask());

        Assert.Equal(PostgresLogicalReplicationFailureKind.TransactionLimitExceeded, exception.FailureKind);
        Assert.Empty(fixture.Protocol.Settlements);
    }

    [Fact]
    public async Task LogicalReplication_ProjectsInsertUpdateDeleteAndKeyChangeInOrder()
    {
        await using var fixture = await CreateLogicalFixtureAsync(
            PostgresLogicalReplicationReplicaIdentityKind.Full);
        fixture.Protocol.Batch = new(
        [
            Transaction(
                transactionId: 34,
                endPosition: 200,
                new(0, PostgresLogicalReplicationMutationKind.Insert,
                    PostgresLogicalReplicationReplicaIdentityKind.Full, null,
                    Row(Value("load_id", "a"), Value("load_name", "A"))),
                new(1, PostgresLogicalReplicationMutationKind.Update,
                    PostgresLogicalReplicationReplicaIdentityKind.Full,
                    Row(Value("load_id", "b"), Value("load_name", "B")),
                    Row(Value("load_id", "b"), Value("load_name", "B2"))),
                new(2, PostgresLogicalReplicationMutationKind.Delete,
                    PostgresLogicalReplicationReplicaIdentityKind.Full,
                    Row(Value("load_id", "c"), Value("load_name", "C")), null),
                new(3, PostgresLogicalReplicationMutationKind.Update,
                    PostgresLogicalReplicationReplicaIdentityKind.Full,
                    Row(Value("load_id", "d"), Value("load_name", "D")),
                    Row(Value("load_id", "e"), Toast("load_name"))))
        ],
            new(200),
            ReachedUpperBoundary: true);
        var retained = await fixture.Source.CaptureRetainedStartPositionAsync(
            OperationContext.Create(),
            fixture.Source.Scope);

        var page = await fixture.Source.ReadChangesAsync(
            OperationContext.Create(),
            new(fixture.Source.Scope, retained, maximumDeliveries: 10, maximumBytes: 1_000_000));

        Assert.Equal(
            [
                MaterializationChangeKind.Create,
                MaterializationChangeKind.Update,
                MaterializationChangeKind.Delete,
                MaterializationChangeKind.Delete,
                MaterializationChangeKind.Create
            ],
            page.Deliveries.Select(static delivery => delivery.Change.Kind));
        Assert.Equal(["a", "b", "c", "d", "e"],
            page.Deliveries.Select(static delivery => delivery.Change.SubjectIdentity));
        Assert.Contains(
            page.Deliveries[^1].Change.After!.Fields,
            static field => field.Value?.String == "D");
    }

    static async ValueTask<LogicalFixture> CreateLogicalFixtureAsync(
        PostgresLogicalReplicationReplicaIdentityKind replicaIdentityKind,
        PostgresLogicalReplicationSourcePolicy? policy = null,
        bool fixedWidthOnly = false,
        IPostgresLogicalReplicationObserver? observer = null,
        PostgresNpgsqlCommandExecutor? baselineExecutor = null,
        string? partitionTenant = null)
    {
        static ValueTask<PostgresNpgsqlCommandResult> Execute(
            PostgresNpgsqlCommand command,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PostgresNpgsqlCommandResult([]));
        }
        var canonical = fixedWidthOnly
            ? CreateFixedWidthCanonicalExecutionFixture(Execute)
            : CreateCanonicalExecutionFixture(Execute, partitionTenant: partitionTenant);
        var dataSource = NpgsqlDataSource.Create(
            "Host=localhost;Port=5432;Database=cohesive_tests;Username=postgres;Password=not-used;Timeout=1");
        try
        {
            var runtime = new PostgresNpgsqlRuntimeBinding(
                canonical.Storage.Database,
                dataSource,
                "tests/postgres/logical-replication/v1");
            var reader = new PostgresRelationQuerySourceReader(
                canonical.Plan,
                canonical.PhysicalPlan,
                canonical.Source,
                canonical.Storage,
                dataSource,
                runtime,
                partitionTenant is null ? Policy : TenantPolicy(partitionTenant));
            if (baselineExecutor is not null)
            {
                reader = reader.WithCommandExecutor(baselineExecutor);
            }
            var placement = Assert.Single(canonical.PhysicalPlan.Placement.Bindings);
            var table = canonical.Storage.ResolveTable(placement.Id);
            var replicaIdentity = new PostgresLogicalReplicationReplicaIdentityBinding(replicaIdentityKind);
            var binding = new PostgresLogicalReplicationBinding(
                publicationName: "cohesive_items",
                slotName: "cohesive_items_slot",
                slotGeneration: "generation-1",
                expectedReplicaIdentity: replicaIdentity,
                beforeImageRequirement: replicaIdentityKind == PostgresLogicalReplicationReplicaIdentityKind.Full
                    ? PostgresLogicalReplicationBeforeImageRequirement.Required
                    : PostgresLogicalReplicationBeforeImageRequirement.NotRequired);
            var protocol = new FakeLogicalReplicationProtocol(
                Deployment(table, binding));
            var effectivePolicy = policy ?? new PostgresLogicalReplicationSourcePolicy(
                maximumTransactionChanges: 10,
                maximumTransactionBytes: 1_000_000,
                maximumTransactionsPerRead: 4,
                maximumReconnectAttempts: 0);
            var source = await PostgresLogicalReplicationMaterializationChangeSource.CreateAsync(
                reader,
                placement,
                runtime,
                binding,
                protocol,
                ContinuationAuthenticationKey,
                effectivePolicy,
                observer);
            return new(
                dataSource,
                reader,
                placement,
                runtime,
                binding,
                source,
                protocol,
                effectivePolicy,
                CanonicalSourceRead(canonical));
        }
        catch
        {
            await dataSource.DisposeAsync();
            throw;
        }
    }

    static PostgresLogicalReplicationDeployment Deployment(
        PostgresRelationQueryTableBinding table,
        PostgresLogicalReplicationBinding binding)
    {
        var expected = table.Fields
            .Select(static field => (field.ColumnName, field.ScalarType))
            .Append((table.Identity!.ColumnName, table.Identity.ScalarType))
            .Concat(table.Partition is { } partition
                ? [(partition.ColumnName, partition.ScalarType)]
                : [])
            .Concat(table.RelationshipReferences.Select(static reference =>
                (reference.ColumnName, reference.ScalarType)))
            .GroupBy(static column => column.ColumnName, StringComparer.Ordinal)
            .Select(static group =>
            {
                var scalarType = group.Select(static column => column.ScalarType).Distinct().Single();
                return (ColumnName: group.Key, ScalarType: scalarType);
            });
        var columns = expected
            .Select(column => new PostgresLogicalReplicationColumn(
                Name: column.ColumnName,
                DataTypeId: PostgresTypeId(column.ScalarType),
                TypeModifier: -1,
                IsReplicaIdentity: binding.ExpectedReplicaIdentity.ProvidesCompleteBeforeImage
                    || string.Equals(column.ColumnName, table.Identity!.ColumnName, StringComparison.Ordinal)))
            .ToImmutableArray();
        return new(
            SystemIdentifier: "postgres-system-1",
            Timeline: 1,
            DatabaseName: "cohesive_tests",
            PublicationName: binding.PublicationName,
            PublishesInserts: true,
            PublishesUpdates: true,
            PublishesDeletes: true,
            PublishesTruncates: false,
            PublishesViaPartitionRoot: false,
            IncludesTable: true,
            HasRowFilter: false,
            IncludesAllTableColumns: true,
            SchemaName: table.SchemaName,
            TableName: table.TableName,
            ReplicaIdentity: binding.ExpectedReplicaIdentity,
            Columns: columns,
            SlotName: binding.SlotName,
            OutputPlugin: "pgoutput",
            IsLogicalSlot: true,
            IsTemporarySlot: false,
            IsTwoPhaseSlot: false,
            IsActive: false,
            RestartPosition: new(50),
            ConfirmedFlushPosition: new(100),
            CurrentWalPosition: new(200),
            WalState: PostgresLogicalReplicationWalState.Reserved,
            SafeWalBytes: 1_000_000,
            InactiveSinceUtc: null,
            InvalidationReason: null);
    }

    static CanonicalExecutionFixture CreateFixedWidthCanonicalExecutionFixture(
        PostgresNpgsqlCommandExecutor executor)
    {
        var author = RelationQuery.Expression();
        var itemShape = author.Clr.Shape<FixedWidthItem>();
        var items = author.Source(itemShape);
        var projected = author.Project(
            items.Node,
            (FixedWidthItem item) => new FixedWidthRow { Id = item.Id, Count = item.Count },
            items.Binding);
        var rows = author.Rows(projected.Node, projected.Binding, id: "rows");
        var query = author.BuildQuery(
            new("postgres-fixed-width-source-reader"),
            new("PostgresFixedWidthSourceReader"),
            rows);
        var compilation = RelationQueryStaticCompiler.Compile(new(
            query.CreateDocument(),
            author.ShapeDocuments));
        var plan = compilation.Plan
            ?? throw new InvalidOperationException(string.Join(Environment.NewLine, compilation.Diagnostics));

        var placementBuilder = RelationQueryPlacement.For(plan);
        var sourceHandle = placementBuilder.Source(
            "tests/postgres/fixed-items",
            PostgresRelationQuerySourceTargetProfile.Default,
            limits: new(
                maximumBatchSize: 10,
                maximumBufferedRows: 10,
                maximumFanOut: 10,
                maximumConcurrency: 2));
        var placedSource = placementBuilder.PlaceSource(sourceHandle, itemShape);
        placedSource.Identity(static item => item.Id);
        var placed = placedSource.FieldsBySemanticPath();
        var authoredPlacement = placementBuilder.Build().RequireValue();
        var placedInput = authoredPlacement.GetInput(placed);
        var identityOptions = new PostgresRelationQueryColumnOptions(
            PostgresRelationQueryScalarType.Uuid,
            ordering: PostgresRelationQueryOrderingCapability.Exact
                | PostgresRelationQueryOrderingCapability.StableUnique);
        var storage = PostgresRelationQueryBinding.For(authoredPlacement)
            .Database(new("tests-database"))
            .Table(
                placedInput,
                "fixed_items",
                table => table
                    .Schema("public")
                    .ColumnsExplicitly()
                    .Column(item => item.Id, "load_id", identityOptions)
                    .Column(item => item.Count, "load_count")
                    .Identity(item => item.Id, "load_id", identityOptions))
            .Build()
            .RequireValue();
        var realization = RelationQueryInMemoryInterpreter.Default.Realize(plan);
        var physical = RelationQueryPhysicalPlanner.Compile(
            plan,
            realization,
            authoredPlacement.Placement,
            new(
                new("tests/postgres/fixed-source-execution-policy/v1"),
                authoredPlacement.Placement.ConventionSetVersion,
                maximumBatchSize: 10,
                maximumBufferedRows: 10,
                maximumLocalRows: 10,
                maximumFanOut: 10,
                maximumReferenceKeysPerObservation: 10,
                maximumConcurrency: 2));
        var physicalPlan = physical.Plan
            ?? throw new InvalidOperationException(string.Join(Environment.NewLine, physical.Diagnostics));
        var reader = new PostgresRelationQuerySourceReader(
            plan,
            physicalPlan,
            sourceHandle.Id,
            storage,
            executor,
            Policy);
        return new(plan, realization, physicalPlan, sourceHandle.Id, storage, reader);
    }

    static PostgresLogicalReplicationTransaction Transaction(
        uint transactionId,
        ulong endPosition,
        params PostgresLogicalReplicationMutation[] mutations) => new(
            transactionId,
            FinalPosition: new(endPosition - 1),
            CommitPosition: new(endPosition - 1),
            EndPosition: new(endPosition),
            CommittedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
            Mutations: [.. mutations],
            RetainedBytes: mutations.Sum(static mutation =>
                (mutation.OldRow?.Cells.Sum(static cell => cell.EncodedBytes) ?? 0)
                + (mutation.NewRow?.Cells.Sum(static cell => cell.EncodedBytes) ?? 0)));

    static PostgresLogicalReplicationRow Row(params PostgresLogicalReplicationCell[] cells) =>
        new([.. cells]);

    static PostgresLogicalReplicationCell Value(string columnName, object value) => new(
        columnName,
        PostgresLogicalReplicationCellKind.Value,
        value,
        Encoding.UTF8.GetByteCount(value.ToString()!));

    static PostgresLogicalReplicationCell Toast(string columnName) => new(
        columnName,
        PostgresLogicalReplicationCellKind.UnchangedToast,
        Value: null,
        EncodedBytes: 1);

    static uint PostgresTypeId(PostgresRelationQueryScalarType scalarType) => scalarType switch
    {
        PostgresRelationQueryScalarType.Boolean => 16,
        PostgresRelationQueryScalarType.Bytea => 17,
        PostgresRelationQueryScalarType.Int64 => 20,
        PostgresRelationQueryScalarType.Int32 => 23,
        PostgresRelationQueryScalarType.Text => 25,
        PostgresRelationQueryScalarType.Date => 1082,
        PostgresRelationQueryScalarType.Timestamp => 1114,
        PostgresRelationQueryScalarType.TimestampWithTimeZone => 1184,
        PostgresRelationQueryScalarType.Numeric => 1700,
        PostgresRelationQueryScalarType.Uuid => 2950,
        _ => throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, null)
    };

    sealed class FixedWidthItem
    {
        [JsonPropertyName("id")]
        public required Guid Id { get; init; }

        [JsonPropertyName("count")]
        public required long Count { get; init; }
    }

    sealed class FixedWidthRow
    {
        [JsonPropertyName("id")]
        public required Guid Id { get; init; }

        [JsonPropertyName("count")]
        public required long Count { get; init; }
    }

    sealed record LogicalFixture(
        NpgsqlDataSource DataSource,
        PostgresRelationQuerySourceReader Reader,
        RelationQuerySourcePlacementBinding Placement,
        PostgresNpgsqlRuntimeBinding RuntimeBinding,
        PostgresLogicalReplicationBinding Binding,
        PostgresLogicalReplicationMaterializationChangeSource Source,
        FakeLogicalReplicationProtocol Protocol,
        PostgresLogicalReplicationSourcePolicy Policy,
        RelationQuerySourceReadRequest Read) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => DataSource.DisposeAsync();
    }

    sealed class FakeLogicalReplicationProtocol(
        PostgresLogicalReplicationDeployment deployment) : IPostgresLogicalReplicationProtocol
    {
        internal PostgresLogicalReplicationDeployment Deployment { get; set; } = deployment;

        internal PostgresLogicalReplicationReadBatch Batch { get; set; } = new(
            [],
            deployment.CurrentWalPosition,
            ReachedUpperBoundary: true);

        internal int InspectCount { get; private set; }
        internal int ActiveInspections { get; set; }

        internal List<ReadInvocation> Reads { get; } = [];

        internal List<PostgresLogicalReplicationWalPosition> Settlements { get; } = [];

        internal Queue<PostgresLogicalReplicationProtocolException> ReadFailures { get; } = [];

        internal PostgresLogicalReplicationWalPosition? ConfirmedBeforeNextSettlement { get; set; }

        internal PostgresLogicalReplicationWalPosition? ConfirmedAfterNextSettlement { get; set; }

        public ValueTask<PostgresLogicalReplicationDeployment> InspectAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InspectCount++;
            if (ActiveInspections > 0)
            {
                ActiveInspections--;
                return ValueTask.FromResult(Deployment with { IsActive = true });
            }
            return ValueTask.FromResult(Deployment);
        }

        public ValueTask<PostgresLogicalReplicationReadBatch> ReadAsync(
            PostgresLogicalReplicationWalPosition afterPosition,
            PostgresLogicalReplicationWalPosition upperBoundary,
            int maximumTransactions,
            int preferredMaximumMutations,
            long preferredMaximumBytes,
            int maximumTransactionMutations,
            long maximumTransactionBytes,
            TimeSpan inactivityTimeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads.Add(new(
                afterPosition,
                upperBoundary,
                maximumTransactions,
                preferredMaximumMutations,
                preferredMaximumBytes,
                maximumTransactionMutations,
                maximumTransactionBytes,
                inactivityTimeout));
            if (ReadFailures.TryDequeue(out var failure))
                throw failure;
            return ValueTask.FromResult(Batch);
        }

        public ValueTask<PostgresLogicalReplicationFeedback> SettleAsync(
            PostgresLogicalReplicationWalPosition position,
            TimeSpan confirmationTimeout,
            TimeSpan confirmationPollInterval,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Settlements.Add(position);
            if (ConfirmedBeforeNextSettlement is { } concurrentlyConfirmed)
            {
                Deployment = Deployment with { ConfirmedFlushPosition = concurrentlyConfirmed };
                ConfirmedBeforeNextSettlement = null;
            }
            var prior = Deployment.ConfirmedFlushPosition;
            var alreadyConfirmed = prior >= position;
            if (!alreadyConfirmed)
                Deployment = Deployment with { ConfirmedFlushPosition = position };
            if (ConfirmedAfterNextSettlement is { } postSendConfirmed)
            {
                Deployment = Deployment with { ConfirmedFlushPosition = postSendConfirmed };
                ConfirmedAfterNextSettlement = null;
            }
            var confirmed = Deployment.ConfirmedFlushPosition;
            var exactConfirmation = confirmed == position;
            return ValueTask.FromResult(new PostgresLogicalReplicationFeedback(
                alreadyConfirmed || !exactConfirmation
                    ? PostgresLogicalReplicationFeedbackDisposition.AlreadyConfirmed
                    : PostgresLogicalReplicationFeedbackDisposition.Confirmed,
                exactConfirmation ? prior : confirmed,
                confirmed));
        }

        public ValueTask<IPostgresLogicalReplicationSnapshotExport> CreateSnapshotExportAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Snapshot handoff belongs to its independent test fixture.");
    }

    sealed class CollectingObserver : IPostgresLogicalReplicationObserver
    {
        internal List<PostgresLogicalReplicationOperationObservation> Operations { get; } = [];

        internal List<PostgresLogicalReplicationHealthObservation> Health { get; } = [];

        public void Observe(PostgresLogicalReplicationOperationObservation observation) =>
            Operations.Add(observation);

        public void Observe(PostgresLogicalReplicationHealthObservation observation) =>
            Health.Add(observation);
    }

    sealed record ReadInvocation(
        PostgresLogicalReplicationWalPosition AfterPosition,
        PostgresLogicalReplicationWalPosition UpperBoundary,
        int MaximumTransactions,
        int PreferredMaximumMutations,
        long PreferredMaximumBytes,
        int MaximumTransactionMutations,
        long MaximumTransactionBytes,
        TimeSpan InactivityTimeout);
}
