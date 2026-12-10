using System.Text.Json.Serialization;
using Cohesive.Model;
using Cohesive.Relations.Diagnostics;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Mapping;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Tests;

public sealed class TraversalMemoryTests
{
    public sealed record Load(string Id, string CustomerId, string? EquipmentId);
    public sealed record Customer([property: JsonPropertyName("id")] string Id, string Name);
    public sealed record Equipment(string Id, string Number);
    public sealed record Result(string Id, string Name, string? Number);

    static RelationDtoMapping<Result> Prepare(bool optional)
    {
        var author = RelationQuery.Expression();
        var loads = author.Source<Load>();
        var customers = author.Traverse<Load, Customer>(loads, load => load.CustomerId,
            requirement: QueryInputRequirement.Required, relationshipId: new("Load.Customer"));
        var equipment = author.Traverse(customers, loads.Binding,
            author.Relationship<Load, Equipment>(load => load.EquipmentId, id: new("Load.Equipment")),
            joinKind: optional ? JoinKind.Left : JoinKind.Inner,
            requirement: optional ? QueryInputRequirement.Optional : QueryInputRequirement.Required);
        var projection = author.Project(equipment,
            (Load load, Customer customer, Equipment unit) => new Result(load.Id, customer.Name, unit.Number),
            loads.Binding, customers.Binding);
        return RelationDtoMapping.Create(loads, projection, RelationOutputMode.OnePerRoot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedTargetsRetainOwnerLineageAndCanonicalOrder(bool optional)
    {
        var mapping = Prepare(optional);
        Customer[] customers = [new("c", "Ada")];
        Equipment[] equipment = [new("e", "123")];
        Load[] loads = [new("z", "c", "e"), new("a", "c", "e")];
        var evaluator = mapping.CreateInMemoryEvaluator(customers, equipment);
        var outcome = await mapping.EvaluateAsync(evaluator, loads, load => load.Id);
        Assert.True(outcome.IsSuccessful);
        var evidence = outcome.PhysicalExecution!.Evidence!;
        var owners = Assert.Single(evidence.Sources).Occurrences;
        Assert.Equal(new[] { "a", "z" }, owners.Select(o => o.ObservationIdentity));
        foreach (var traversal in mapping.Compilation.Plan!.InputContract.Traversals)
        {
            var links = evidence.Traversals.Where(t => t.Input == traversal.Input.Id).ToArray();
            Assert.Equal(2, links.Length);
            Assert.True(owners.Select(o => o.Id).ToHashSet().SetEquals(links.Select(link => link.From)));
            var targets = links.Select(link => Assert.Single(link.Results)).ToArray();
            Assert.Single(targets.Select(t => t.ObservationIdentity).Distinct());
            Assert.Equal(2, targets.Select(t => t.Id).Distinct().Count());
        }
        var canonical = mapping.Mapper.Map(outcome.PhysicalExecution).Rows.Select(row => row.Value).ToArray();
        Assert.Equal(canonical, await mapping.MapAsync(evaluator, loads));
        var byId = canonical.ToDictionary(row => row.Id);
        Assert.Equal(loads.Select(load => new Result(load.Id, "Ada", "123")), loads.Select(load => byId[load.Id]));
    }

    [Fact]
    public async Task MissingEquipmentHonorsExplicitNullPolicyAndMissingCustomerStillFails()
    {
        var mapping = Prepare(optional: true);
        var policy = new RelationRequirementGapPolicy(new("test/optional"),
            RelationRequirementGapPolicySource.Explicit, static (gap, impact) =>
                impact.Requirement == QueryInputRequirement.Optional
                    ? new(RelationRequirementGapDisposition.SubstituteNull, RelationRequirementGapReportingKind.Suppress, DiagnosticSeverity.Info)
                    : RelationRequirementGapPolicy.Conventional.Decide(gap, impact));
        var evaluator = mapping.CreateInMemoryEvaluator(s => s.WithRequirementGapPolicy(policy)
            .Bind(new[] { new Customer("c", "Ada") }).Bind(Array.Empty<Equipment>()));
        var rows = await mapping.MapAsync(evaluator, new[] { new Load("z", "c", null) });
        Assert.Equal(new Result("z", "Ada", null), Assert.Single(rows));
        var missing = await mapping.EvaluateAsync(evaluator, new[] { new Load("z", "missing", null) }, l => l.Id);
        Assert.False(missing.IsSuccessful);
    }

    [Fact]
    public async Task MissingRequiredTargetIsAttributedToItsOwner()
    {
        var mapping = Prepare(optional: false);
        var evaluator = mapping.CreateInMemoryEvaluator(new[] { new Customer("c", "Ada") }, Array.Empty<Equipment>());
        var outcome = await mapping.EvaluateAsync(evaluator, new[] { new Load("z", "c", "unknown") }, l => l.Id);
        Assert.False(outcome.IsSuccessful);
        Assert.Contains(outcome.Result!.RequirementGapAnalysis.Gaps, gap =>
            gap.Cause == RelationRequirementGapCause.RelatedObservationNotFound
            && gap.Occurrence?.ObservationIdentity == "z");
    }

    [Fact]
    public async Task RequiredNullReferenceStillBlocksTraversal()
    {
        var mapping = Prepare(optional: false);
        var evaluator = mapping.CreateInMemoryEvaluator(new[] { new Customer("c", "Ada") }, Array.Empty<Equipment>());
        var outcome = await mapping.EvaluateAsync(evaluator, new[] { new Load("z", "c", null) }, l => l.Id);
        Assert.False(outcome.IsSuccessful);
        Assert.Contains(outcome.Result!.RequirementGapAnalysis.Gaps, gap =>
            gap.Cause == RelationRequirementGapCause.ReferenceValueNull);
    }

    [Fact]
    public async Task SnapshotsAreBoundedUniqueAndReusable()
    {
        var mapping = Prepare(optional: false);
        Customer[] customers = [new("c", "Ada")];
        Equipment[] equipment = [new("e", "Truck")];
        Assert.Throws<ArgumentException>(() => mapping.CreateInMemoryEvaluator(customers.Concat(customers), equipment));
        Assert.Throws<ArgumentException>(() => mapping.CreateInMemoryEvaluator(customers,
            new[] { equipment[0], new Equipment("other", "Trailer") }, maximumRows: 1));
        Assert.Throws<InvalidOperationException>(() => mapping.CreateInMemoryEvaluator(s => s.Bind(customers)));
        var bounded = mapping.CreateInMemoryEvaluator(equipment, customers, maximumRows: 1);
        Load[] tooMany = [new("a", "c", "e"), new("b", "c", "e")];
        await Assert.ThrowsAsync<InvalidOperationException>(() => mapping.MapAsync(bounded, tooMany));
        var evaluator = mapping.CreateInMemoryEvaluator(equipment, customers);
        equipment[0] = new("e", "Changed");
        Load[] loads = [new("z", "c", "e")];
        Assert.Empty(await mapping.MapAsync(evaluator, Array.Empty<Load>()));
        Assert.Equal("Truck", Assert.Single(await mapping.MapAsync(evaluator, loads)).Number);
    }

    [Fact]
    public void TwoRelationshipsToTheSameShapeRequireExplicitPlacement()
    {
        var author = RelationQuery.Expression();
        var loads = author.Source<Load>();
        var first = author.Traverse<Load, Customer>(loads, load => load.CustomerId,
            requirement: QueryInputRequirement.Required, relationshipId: new("Load.First"));
        var second = author.Traverse(first, loads.Binding,
            author.Relationship<Load, Customer>(load => load.EquipmentId, id: new("Load.Second")),
            requirement: QueryInputRequirement.Required);
        var projection = author.Project(second,
            (Load load, Customer a, Customer b) => new Result(load.Id, a.Name, b.Name),
            loads.Binding, first.Binding);
        var mapping = RelationDtoMapping.Create(loads, projection, RelationOutputMode.OnePerRoot);
        var error = Assert.Throws<ArgumentException>(() => mapping.CreateInMemoryEvaluator(s => s.Bind(Array.Empty<Customer>())));
        Assert.Contains("exactly one acquired", error.Message);
    }
}
