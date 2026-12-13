using System.Linq.Expressions;
using System.Security.Cryptography;
using Cohesive.Relations.IR;
using Cohesive.Storage.Materialization;

namespace Cohesive.Tests;

public sealed class RootedSynchronizationTests
{
    public sealed record Load(string Id);
    public sealed record Stop(string Id, string LoadId, string FacilityId);
    public sealed record Facility(string Id, string Name, string Sign);
    public sealed record Item(string Id, string? Name);
    public sealed record Route(string Id, IReadOnlyList<Item> Stops);

    static RootedRelation<Route> Routes(Expression<Func<Facility, string?>>? name = null)
    {
        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var stops = branch.Children<Stop>(s => s.LoadId);
        var facilities = branch.Optional<Stop, Facility>(stops, s => s.FacilityId);
        return branch.Project<Route>()
            .Identity(r => r.Id)
            .Collection(r => r.Stops, stops, s => s.Id, i => i.Id,
                child => child.Field(i => i.Name, facilities, name ?? (f => f.Name)))
            .BuildRelation(new("Route"));
    }

    static MaterializationSourceDescriptor Source(string source, bool before = true, bool? settle = null, int capacity = 32)
    {
        List<MaterializationGuaranteeKind> guarantees = [MaterializationGuaranteeKind.BaselinePlusCatchUp,
            MaterializationGuaranteeKind.AtLeastOnceDelivery,
            MaterializationGuaranteeKind.CompleteMutationDelivery];
        if (before) guarantees.Add(MaterializationGuaranteeKind.BeforeImage);
        List<MaterializationCapabilityEvidence> evidence = [new(new("delivery"),
            MaterializationCapabilityKind.SourceChangeDelivery, CapabilityRealizationKind.Native, [.. guarantees],
            [new(MaterializationLimitKind.ChangeItems, capacity), new(MaterializationLimitKind.ReadBytes, 4096)], [source])];
        if (settle.HasValue)
            evidence.Add(new(new("settlement"), MaterializationCapabilityKind.SourceSettlement,
                CapabilityRealizationKind.Native, settle.Value ? [MaterializationGuaranteeKind.ExplicitSettlement] : [], [], [source]));
        return new(new(source), new("test-domain"), new(new(source), MaterializationEndpointRole.Source, source, [.. evidence]));
    }

    static RootedSynchronizationBuilder<Route> Sql(RootedRelation<Route> relation) =>
        Materialization.Synchronize(new("search"), relation)
            .From<Load>(new("loads"), Source("loads", settle: true), 32, 4096)
            .From<Stop>(new("stops"), Source("stops", settle: true), 32, 4096);

    static RootedSynchronizationPlan Compile(RootedRelation<Route> relation, int batch = 16) =>
        Assert.IsType<RootedSynchronizationPlan>(Sql(relation)
            .From<Facility>(new("facilities"), Source("facilities"), batch, 4096).Compile().Artifact);

    [Fact]
    public void RoutesMatchLiveChangeAdmission()
    {
        var relation = Routes();
        var plan = Compile(relation);
        var root = plan.Inputs.Single(i => i.Feed.Value == "loads");
        Assert.Null(root.Route.Direction);
        Assert.Equal(relation.Plan.InputContract.Sources.Single().Input.Id, root.Route.Input);
        Assert.Equal(FieldPath.FromField("Id"), root.Route.Key);
        Assert.Contains(root.Decisions, d => d.Requirement.Capability == MaterializationCapabilityKind.SourceSettlement);
        var stop = plan.Inputs.Single(i => i.Feed.Value == "stops").Route;
        Assert.Equal(relation.TraversalInput<Stop>(), stop.Input);
        Assert.Equal(RelationshipTraversalDirection.Inverse, stop.Direction);
        Assert.Equal(FieldPath.FromField("LoadId"), stop.Key);
        var before = new Stop("s", "a", "f");
        var after = before with { LoadId = "b" };
        Assert.Equal(["a", "b"], relation.LookupKeys(before, after, stop.Key));
        var leaf = plan.Inputs.Single(i => i.Feed.Value == "facilities");
        Assert.Equal(relation.TraversalInput<Facility>(), leaf.Route.Input);
        Assert.Equal(RelationshipTraversalDirection.Forward, leaf.Route.Direction);
        Assert.Equal(FieldPath.FromField("Id"), leaf.Route.Key);
        Assert.Single(leaf.Decisions);
    }

    [Fact]
    public void CanonicalPlanIgnoresRegistrationOrderAndFencesRevisionAndBounds()
    {
        var plan = Compile(Routes());
        var reversed = Materialization.Synchronize(new("search"), Routes())
            .From<Facility>(new("facilities"), Source("facilities"), 16, 4096)
            .From<Stop>(new("stops"), Source("stops", settle: true), 32, 4096)
            .From<Load>(new("loads"), Source("loads", settle: true), 32, 4096).Compile().Artifact!;
        Assert.Equal(plan.CanonicalBytes(), reversed.CanonicalBytes());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(plan.CanonicalBytes())), reversed.Fingerprint.Value);
        var changed = Compile(Routes(f => f.Sign));
        Assert.NotEqual(plan.Revision, changed.Revision);
        Assert.NotEqual(plan.Fingerprint, changed.Fingerprint);
        Assert.NotEqual(plan.Fingerprint, Compile(Routes(), batch: 8).Fingerprint);
    }

    [Fact]
    public void EvidenceAndFeedIdentityArePartOfTheFingerprint()
    {
        var relation = Routes();
        var original = Compile(relation);
        var replacement = Sql(relation).From<Facility>(new("facilities-v2"), Source("facilities"), 16, 4096)
            .Compile().Artifact!;
        var settled = Sql(relation).From<Facility>(new("facilities"), Source("facilities", settle: true), 16, 4096)
            .Compile().Artifact!;
        Assert.Equal(original.Revision, replacement.Revision);
        Assert.NotEqual(original.Fingerprint, replacement.Fingerprint);
        Assert.NotEqual(original.Fingerprint, settled.Fingerprint);
    }

    public sealed record Transfer(string Id, string PickupId, string DropId);
    public sealed record Summary(string Id, string? Pickup, string? Drop);

    [Fact]
    public void RepeatedShapeCannotSelectASingleInputByType()
    {
        var branch = RelationQuery.Expression().Rooted<Transfer>(t => t.Id);
        var pickup = branch.Optional<Facility>(t => t.PickupId);
        var drop = branch.Optional<Facility>(t => t.DropId);
        var relation = branch.Project<Summary>().Identity(s => s.Id)
            .Field(s => s.Pickup, pickup, f => f.Name)
            .Field(s => s.Drop, drop, f => f.Name)
            .BuildRelation(new("transfers"));
        var builder = Materialization.Synchronize(new("transfers"), relation);
        var error = Assert.Throws<ArgumentException>(() =>
            builder.From<Facility>(new("facilities"), Source("facilities"), 16, 4096));
        Assert.Contains("exactly one change input", error.Message);
    }

    public sealed record Node(string Id, string ParentId);

    [Fact]
    public void SelfReferenceRequiresAnExplicitRoleForChangeRouting()
    {
        var branch = RelationQuery.Expression().Rooted<Node>(n => n.Id);
        var parent = branch.Optional<Node>(n => n.ParentId);
        var relation = branch.Project<Item>().Identity(i => i.Id)
            .Field(i => i.Name, parent, n => n.Id).BuildRelation(new("tree"));
        Assert.Equal(relation.Plan.InputContract.Traversals.Single().Input.Id, relation.TraversalInput<Node>());
        Assert.Throws<ArgumentException>(() => relation.ChangeKeys(null, new Node("child", "parent")));
        Assert.Throws<ArgumentException>(() => Materialization.Synchronize(new("tree"), relation)
            .From<Node>(new("nodes"), Source("nodes"), 16, 4096));
    }

    [Fact]
    public void OptionalSettlementEvidenceDoesNotRequireAcknowledgementOrChangeThePlan()
    {
        var relation = Routes();
        var result = Sql(relation).From<Facility>(new("facilities"), Source("facilities", settle: false),
            16, 4096).Compile();
        var plan = Assert.IsType<RootedSynchronizationPlan>(result.Artifact);
        Assert.Single(plan.Inputs.Single(i => i.Feed.Value == "facilities").Decisions);
        Assert.Equal(Compile(relation).Fingerprint, plan.Fingerprint);
    }

    [Fact]
    public void IncreasingSelectedProviderCapacityChangesTheEvidenceFenceOnly()
    {
        var relation = Routes();
        var plan = Compile(relation);
        var larger = Sql(relation).From<Facility>(new("facilities"), Source("facilities", capacity: 64),
            16, 4096).Compile().Artifact!;
        Assert.Equal(plan.Revision, larger.Revision);
        Assert.NotEqual(plan.Fingerprint, larger.Fingerprint);
    }

    [Fact]
    public void DifferentProjectionAndAdmissionKeysAreRejected()
    {
        var branch = RelationQuery.Expression().Rooted<Facility>(f => f.Sign);
        var projection = branch.Project<Item>().Identity(item => item.Id)
            .Field(item => item.Name, branch.Root, f => f.Name);
        var error = Assert.Throws<ArgumentException>(() => projection.BuildRelation(new("signs")));
        Assert.Contains("page identity", error.Message);
    }

    [Fact]
    public void MissingAndInvalidBindingsCannotYieldPartialPlans()
    {
        var relation = Routes();
        var builder = Sql(relation);
        var incomplete = builder.Compile();
        Assert.Null(incomplete.Artifact);
        Assert.Equal(relation.TraversalInput<Facility>().Value, Assert.Single(incomplete.Diagnostics).Location);
        Assert.Throws<ArgumentException>(() => builder.From<Item>(new("items"), Source("items"), 1, 1));
        Assert.Throws<ArgumentException>(() => builder.From<Load>(new("other"), Source("other"), 1, 1));
        Assert.Throws<ArgumentException>(() => builder.From<Facility>(new("loads"), Source("loads"), 1, 1));
        Assert.True(builder.From<Facility>(new("facilities"), Source("facilities"), 16, 4096).Compile().IsSuccessful);
    }

    [Fact]
    public void InsufficientEvidenceReportsBothGuaranteeAndLimit()
    {
        var result = Sql(Routes()).From<Facility>(new("facilities"), Source("facilities", before: false),
            maximumItems: 33, maximumBytes: 4096).Compile();
        Assert.Null(result.Artifact);
        Assert.Contains(result.Diagnostics, d => d.Code == MaterializationCapabilityDiagnosticCodes.GuaranteeUnavailable
            && d.Evidence?.Expected == nameof(MaterializationGuaranteeKind.BeforeImage));
        Assert.Contains(result.Diagnostics, d => d.Code == MaterializationCapabilityDiagnosticCodes.LimitExceeded);
    }
}
