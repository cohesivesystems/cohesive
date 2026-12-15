using Cohesive.Relations.Migrations;
using Cohesive.Relations.IR;
using static Cohesive.Relations.TestFixtures.MigrationFixture;

namespace Cohesive.Relations.Tests;

public sealed class MigrationReferenceTests
{
    readonly MigrationFixture fixture = new();

    MigrationReference Evaluate(int limit = 2) =>
        MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related, limit);

    static KeyValuePair<string, ObservationValue> SummaryRow(string key, string region = "WEST") =>
        new(key, ObservationValue.FromObject(new Summary(key, region)));

    [Fact]
    public void Shared_customer_preserves_both_identities_at_the_inclusive_limit() =>
        Evaluate(limit: 2).Verify([SummaryRow("18"), SummaryRow("17")]);

    [Fact]
    public void First_root_over_limit_fails() =>
        Assert.Contains("limit", Assert.Throws<InvalidOperationException>(() => Evaluate(limit: 1)).Message);

    [Fact]
    public void Missing_candidate_fails() =>
        Assert.Contains("Missing", Assert.Throws<InvalidOperationException>(() => Evaluate().Verify([SummaryRow("17")])).Message);

    [Theory]
    [InlineData("17")]
    [InlineData("19")]
    public void Repeated_or_unexpected_candidate_fails(string key) =>
        Assert.Contains("Extra or duplicate", Assert.Throws<InvalidOperationException>(() =>
            Evaluate().Verify([SummaryRow("17"), SummaryRow(key)])).Message);

    [Fact]
    public void Changed_candidate_fails_even_with_the_right_keys() =>
        Assert.Contains("Changed", Assert.Throws<InvalidOperationException>(() =>
            Evaluate().Verify([SummaryRow("17", "SOUTH"), SummaryRow("18")])).Message);

    [Fact]
    public void Unavailable_extent_is_distinct_from_a_completed_lookup_with_no_match()
    {
        fixture.Related.Remove(fixture.Sales.GetShape<Region>());
        var failure = Assert.Throws<InvalidOperationException>(() => Evaluate());
        Assert.Contains("Missing extent", failure.Message);
        Assert.Contains(fixture.RegionEdge.Id.Value, failure.Message);
    }

    [Fact]
    public void Null_reference_reports_the_root_and_failing_hop_before_shape_admission()
    {
        fixture.Related[fixture.Sales.GetShape<Customer>()] = new Dictionary<string, ObservationValue>
        {
            ["C"] = ObservationValue.FromObject(new Customer("C", null!))
        };
        var failure = Assert.Throws<InvalidOperationException>(() => Evaluate());
        Assert.Contains("17", failure.Message);
        Assert.Contains(fixture.RegionEdge.Id.Value, failure.Message);
        Assert.Contains(nameof(Customer.RegionId), failure.Message);
    }

    [Fact]
    public void Compiler_rejects_a_second_source_before_evaluation()
    {
        var relation = fixture.Mapping.Pullback().Definition;
        var extra = new SourceQueryNode(new("second"), new("other"), fixture.Sales.GetShape<Customer>());
        var body = relation.Body with { Nodes = relation.Body.Nodes.Add(extra) };
        var failure = Assert.Throws<InvalidOperationException>(() =>
            fixture.Mapping.ValidatePullback(relation with { Body = body }));
        Assert.Contains("exactly one source", failure.Message);
    }

    [Fact]
    public void Compiler_rejects_optional_traversals()
    {
        var relation = fixture.Mapping.Pullback().Definition;
        var hop = relation.Body.Nodes.OfType<TraverseRelationshipQueryNode>().First();
        var body = relation.Body with { Nodes = relation.Body.Nodes.Replace(hop, hop with { Requirement = QueryInputRequirement.Optional }) };
        var failure = Assert.Throws<InvalidOperationException>(() =>
            fixture.Mapping.ValidatePullback(relation with { Body = body }));
        Assert.Contains(hop.Relationship.Value, failure.Message);
    }

    [Fact]
    public void Compiler_rejects_a_nested_source_read()
    {
        var relation = fixture.Mapping.Pullback().Definition;
        var project = relation.Body.Nodes.OfType<ProjectQueryNode>().Single();
        var code = project.Assignments.Single(a => a.Target == FieldPath.FromField(nameof(Summary.RegionCode)));
        var nested = ((FieldExpr)code.Value) with { Path = FieldPath.Parse("Region.Code") };
        var changed = project with { Assignments = project.Assignments.Replace(code, code with { Value = nested }) };
        var body = relation.Body with { Nodes = relation.Body.Nodes.Replace(project, changed) };
        var failure = Assert.Throws<InvalidOperationException>(() =>
            fixture.Mapping.ValidatePullback(relation with { Body = body }));
        Assert.Contains("direct field", failure.Message);
    }

    [Fact]
    public void Compiler_rejects_a_key_other_than_the_preserved_identity()
    {
        var relation = fixture.Mapping.Pullback().Definition;
        var project = relation.Body.Nodes.OfType<ProjectQueryNode>().Single();
        var output = relation.Output with { Key = Expr.Field(project.ResultBinding, nameof(Summary.RegionCode)) };
        var failure = Assert.Throws<InvalidOperationException>(() =>
            fixture.Mapping.ValidatePullback(relation with { Output = output }));
        Assert.Contains("preserve root identity", failure.Message);
    }

    [Fact]
    public void Dangling_region_is_attributed_to_both_orders_and_blocks_parity()
    {
        fixture.Related[fixture.Sales.GetShape<Region>()] = new Dictionary<string, ObservationValue>();
        var result = MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related);
        Assert.Equal(["17", "18"], result.Gaps.Select(g => g.Root));
        Assert.All(result.Gaps, gap => Assert.Equal(fixture.RegionEdge.Id, gap.Relationship));
        Assert.Throws<InvalidOperationException>(() => result.Verify([]));
    }

    [Fact]
    public void Identity_pullback_preserves_the_root_instances()
    {
        var identity = SchemaMapping.Define<Order, Order>(new("identity"), fixture.Sales, fixture.Sales, fixture.Catalog,
            (target, source) => target.Field(t => t.CustomerId, source, s => s.CustomerId));
        MigrationReference.Evaluate(identity, fixture.Roots, fixture.Related)
            .Verify(fixture.Roots.ToDictionary(row => row.GetProperty("Id").String!));
    }

    [Fact]
    public void Composition_preserves_the_root_key_under_a_different_target_name()
    {
        var direct = SchemaMapping.Define<Report, Order>(new("direct"), fixture.Reports, fixture.Sales, fixture.Catalog,
            (target, order) => target.Field(t => t.Zone, order.Via(fixture.CustomerEdge).Via(fixture.RegionEdge), r => r.Code));
        var rename = SchemaMapping.Define<Report, Summary>(new("rename"), fixture.Reports, fixture.Summaries, RelationshipCatalog.Empty,
            (target, summary) => target.Field(t => t.Zone, summary, s => s.RegionCode));
        var summaries = MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related);
        var composed = MigrationReference.Evaluate(rename, summaries.Rows.Values, fixture.Related);
        Assert.Equal("17", composed.Rows["17"].GetProperty(nameof(Report.OrderKey)).String);
        MigrationReference.Evaluate(direct, fixture.Roots, fixture.Related).Verify(composed.Rows);
    }
}
