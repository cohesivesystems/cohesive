using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Migrations;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.TestFixtures;

internal sealed class MigrationFixture
{
    public sealed record Order(string Id, string CustomerId);
    public sealed record Customer(string Id, string RegionId);
    public sealed record Region(string Id, string Code);
    public sealed record Summary(string Id, string RegionCode);
    public sealed record Report(string OrderKey, string Zone);

    sealed class Keys : IClrShapeMetadataProvider
    {
        public ClrShapeMetadata GetMetadata(ClrShapeMetadataContext context) =>
            context.Property?.Name is nameof(Order.Id) or nameof(Report.OrderKey)
                ? new() { FieldRole = FieldRole.Identity } : ClrShapeMetadata.Empty;
    }

    public readonly ClrShapeGraphBuildResult Sales = new ClrShapeGraphBuilder().AddMetadataProvider(new Keys())
        .AddShape<Order>().AddShape<Customer>().AddShape<Region>().BuildResult(new("sales"));
    public readonly ClrShapeGraphBuildResult Summaries = new ClrShapeGraphBuilder().AddMetadataProvider(new Keys())
        .AddShape<Summary>().BuildResult(new("summary"));
    public readonly ClrShapeGraphBuildResult Reports = new ClrShapeGraphBuilder().AddMetadataProvider(new Keys())
        .AddShape<Report>().BuildResult(new("report"));
    public readonly RelationQueryExpressionRelationship<Order, Customer> CustomerEdge;
    public readonly RelationQueryExpressionRelationship<Customer, Region> RegionEdge;
    public readonly RelationshipCatalog Catalog;
    public readonly SchemaMappingDocument Mapping;
    public readonly ObservationValue[] Roots = [ObservationValue.FromObject(new Order("17", "C")), ObservationValue.FromObject(new Order("18", "C"))];
    public readonly Dictionary<QualifiedShapeId, IReadOnlyDictionary<string, ObservationValue>> Related;

    public MigrationFixture()
    {
        CustomerEdge = new(Relationship.From<Order>(Sales).Reference(o => o.CustomerId).To(Sales.GetShape<Customer>()));
        RegionEdge = new(Relationship.From<Customer>(Sales).Reference(c => c.RegionId).To(Sales.GetShape<Region>()));
        Catalog = new([CustomerEdge.Definition, RegionEdge.Definition]);
        Mapping = SchemaMapping.Define<Summary, Order>(new("summary"), Summaries, Sales, Catalog,
            (summary, order) => summary.Field(s => s.RegionCode, order.Via(CustomerEdge).Via(RegionEdge), r => r.Code));
        Related = new()
        {
            [Sales.GetShape<Customer>()] = new Dictionary<string, ObservationValue> { ["C"] = ObservationValue.FromObject(new Customer("C", "R")) },
            [Sales.GetShape<Region>()] = new Dictionary<string, ObservationValue> { ["R"] = ObservationValue.FromObject(new Region("R", "WEST")) }
        };
    }
}
