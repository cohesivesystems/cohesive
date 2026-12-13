using Cohesive.Relations.Migrations;
using static Cohesive.Relations.TestFixtures.MigrationFixture;

namespace Cohesive.Relations.Tests;

public sealed class MigrationReferenceTests
{
    readonly MigrationFixture fixture = new();

    [Fact]
    public void Shared_customer_preserves_both_identities_and_verification_detects_corruption()
    {
        var expected = MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related);
        var values = new[] { "17", "18" }.ToDictionary(key => key, key => ObservationValue.FromObject(new Summary(key, "WEST")));
        expected.Verify(values);
        Assert.Throws<InvalidOperationException>(() => expected.Verify(values.Take(1)));
        Assert.Throws<InvalidOperationException>(() => expected.Verify(values.Concat(values)));
        Assert.Throws<InvalidOperationException>(() => expected.Verify([new("19", values["17"]), values.Last()]));
        Assert.Throws<InvalidOperationException>(() => expected.Verify([new("17", values["18"]), values.Last()]));
        Assert.Throws<InvalidOperationException>(() => MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related, 1));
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
    public void Identity_and_composed_pullbacks_preserve_the_expected_instances()
    {
        var identity = SchemaMapping.Define<Order, Order>(new("identity"), fixture.Sales, fixture.Sales, fixture.Catalog,
            (target, source) => target.Field(t => t.CustomerId, source, s => s.CustomerId));
        MigrationReference.Evaluate(identity, fixture.Roots, fixture.Related)
            .Verify(fixture.Roots.ToDictionary(row => row.GetProperty("Id").String!));
        var direct = SchemaMapping.Define<Report, Order>(new("direct"), fixture.Reports, fixture.Sales, fixture.Catalog,
            (target, order) => target.Field(t => t.Zone, order.Via(fixture.CustomerEdge).Via(fixture.RegionEdge), r => r.Code));
        var rename = SchemaMapping.Define<Report, Summary>(new("rename"), fixture.Reports, fixture.Summaries, RelationshipCatalog.Empty,
            (target, summary) => target.Field(t => t.Zone, summary, s => s.RegionCode));
        var summaries = MigrationReference.Evaluate(fixture.Mapping, fixture.Roots, fixture.Related);
        var composed = MigrationReference.Evaluate(rename, summaries.Rows.Values, fixture.Related);
        MigrationReference.Evaluate(direct, fixture.Roots, fixture.Related).Verify(composed.Rows);
    }
}
