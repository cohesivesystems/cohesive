using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Model;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresEntityRepositoryMappingBuilderTests
{
    sealed record Order([property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("partition")] string Partition);
    static readonly EntityDefinition Entity = ObjectEntityDefinition.For<Order>(new("test/order"));
    static PostgresEntityRepositoryMapping Mapping() => PostgresEntityRepositoryMapping.For<Order>(Entity)
        .Table("public", "orders").Identity(order => order.Id, "order_id")
        .Partition(order => order.Partition, "partition_key").Build();
    public sealed record GuidEntity(Guid Id, string Partition);

    public sealed record Stock(string Sku, string Tenant, int MaxPerOrder);
    public sealed record Unsupported(string Id, string Partition, int[] Quantities);
    public sealed record Collision(string Id, string Partition, int FooBar, int Foo_Bar);

    [Fact]
    public void Conventions_validate_inferred_and_explicit_names_before_database_access()
    {
        var domain = new DomainModelBuilder();
        var policy = new PostgresEntityMappingConvention(JsonNamingPolicy.SnakeCaseLower, "Id", "Partition");
        var stock = domain.Entity<Stock>("test/stock");
        var builder = policy.For(stock, "public", "stock").Identity(x => x.Sku, "product")
            .Partition(x => x.Tenant, "tenant_id");
        var inferred = builder.Build("revision");
        Assert.Equal("max_per_order", inferred.Fields.Single(f => f.FieldName == "MaxPerOrder").Column.Value);
        Assert.Equal("revision", inferred.VersionColumn.Value);
        Assert.Throws<ArgumentException>(() => builder.Build("max_per_order"));
        var custom = builder.Column(x => x.MaxPerOrder, "quota").Build();
        Assert.Contains(custom.Fields, f => f.Column.Value == "quota");
        Assert.DoesNotContain(inferred.Fields, f => f.Column.Value == "quota");
        var collision = policy.For(domain.Entity<Collision>("test/collision"), "public", "collision");
        Assert.Throws<ArgumentException>(() => collision.Build());
        Assert.NotNull(collision.Column(x => x.Foo_Bar, "other").Build());
        var unsupported = policy.For(domain.Entity<Unsupported>("test/unsupported"), "public", "unsupported");
        Assert.Throws<ArgumentException>(() => unsupported.Build());
    }

    [Fact]
    public void Native_uuid_key_remains_rejected_by_the_existing_mapping_boundary()
    {
        var entity = new DomainModelBuilder().Entity<GuidEntity>("test/guid-entity");
        var error = Assert.Throws<ArgumentException>(() => PostgresEntityRepositoryMapping.For(entity)
            .Table("public", "guid_entities").Identity(value => value.Id, "id")
            .Partition(value => value.Partition, "partition").Build());
        Assert.Contains("required non-null text", error.Message);
    }

    [Fact]
    public void Fluent_mapping_preserves_names_encodings_and_rejects_invalid_declarations()
    {
        var mapping = Mapping();
        Assert.Equal("id", mapping.IdentityField);
        Assert.Equal("partition", mapping.PartitionField);
        Assert.Equal("order_id", mapping.Fields[0].Column.Value);
        Assert.All(mapping.Fields, field => Assert.Equal(PostgresRelationQueryScalarType.Text, field.ScalarType));
        var builder = PostgresEntityRepositoryMapping.For<Order>(Entity)
            .Table("public", "orders").Identity(order => order.Id, "id");
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Throws<ArgumentException>(() => builder.Column(order => order.Id.Length, "length"));
        Assert.Throws<ArgumentException>(() => builder.Column(order => order.Id.ToUpper(), "upper"));
        var snapshot = builder.Partition(order => order.Partition, "partition").Build();
        builder.Column(order => order.Id, "duplicate");
        Assert.Equal(2, snapshot.Fields.Length);
        Assert.Throws<ArgumentException>(() => builder.Build());
        Assert.Throws<ArgumentException>(() => PostgresEntityRepositoryMapping.For<Order>(Entity)
            .Table("public", "orders").Identity(order => order.Id, "same")
            .Partition(order => order.Partition, "same").Build());
    }

}
