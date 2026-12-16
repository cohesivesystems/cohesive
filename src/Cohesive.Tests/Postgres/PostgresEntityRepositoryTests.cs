using Cohesive.Adapters.Sql;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Model;
using Npgsql;

namespace Cohesive.Tests.Postgres;

/// <summary>Contract tests for canonical entity-to-PostgreSQL repository mappings.</summary>
public sealed class PostgresEntityRepositoryTests
{
    [Fact]
    public void ReadCommandsReleaseValuesAndBoundRetentionWhenCallersOverlap()
    {
        using var source = DataSource();
        var plan = new PostgresEntityCommand(PostgresEntityRepositorySql.Create(OrderMapping()).ReadByIdentity, source);
        var held = Enumerable.Range(0, PostgresEntityCommand.Capacity + 2).Select(_ => plan.Take()).ToArray();
        Assert.Equal(held.Length, held.Distinct().Count());
        foreach (var command in held)
        {
            command.Parameters.Add(new NpgsqlParameter<string?> { TypedValue = "private id" });
            plan.Return(command);
        }
        var next = held.Select(_ => plan.Take()).ToArray();
        Assert.Equal(next.Length, next.Distinct().Count());
        Assert.Equal(PostgresEntityCommand.Capacity, next.Intersect(held).Count());
        foreach (var command in next)
        {
            using (command)
            {
                Assert.Equal(plan.Template.Text, command.CommandText);
                if (held.Contains(command))
                    Assert.Null(Assert.IsType<NpgsqlParameter<string?>>(command.Parameters[0]).TypedValue);
            }
        }
    }

    [Fact]
    public void SpareWriteCommandIsExclusiveAndReleasesInputs()
    {
        var plan = new PostgresEntityCommand(PostgresEntityRepositorySql.Create(OrderMapping()).Upsert);
        using var connection = new NpgsqlConnection();
        var first = plan.Take();
        first.Connection = connection;
        var parameter = first.Parameters.AddWithValue("private payload");
        var overlapping = plan.Take();
        Assert.NotSame(first, overlapping);
        Assert.Empty(overlapping.Parameters);
        plan.Return(first);
        plan.Return(overlapping);

        using var next = plan.Take();
        Assert.Same(first, next);
        Assert.Null(next.Connection);
        Assert.Same(parameter, next.Parameters[0]);
        Assert.Null(parameter.Value);
    }

    [Fact]
    public void MappingRetainsCanonicalAuthorityAndProducesInjectionSafeCommands()
    {
        var entity = OrderEntity();
        var mapping = OrderMapping();
        using var dataSource = DataSource();
        var repository = new PostgresEntityRepository(entity, Runtime(dataSource), mapping);
        var sql = PostgresEntityRepositorySql.Create(mapping);

        Assert.Equal(entity, repository.EntityDefinition);
        Assert.True(repository.BatchCapabilities.SupportsNativeBatching);
        Assert.True(repository.BatchCapabilities.SupportsSamePartitionAtomicity);
        Assert.True(repository.BatchCapabilities.SupportsAllOrNothingAtomicity);
        Assert.Equal(64, repository.BatchCapabilities.MaxItemsPerBatch);
        Assert.Contains("INSERT INTO \"freight_harness\".\"orders\"", sql.Upsert.Text, StringComparison.Ordinal);
        Assert.Contains("ON CONFLICT (\"tenant_id\", \"order_id\")", sql.Upsert.Text, StringComparison.Ordinal);
        Assert.Contains("\"observation_version\"", sql.Upsert.Text, StringComparison.Ordinal);
        Assert.Contains("(\"xmin\" = $", sql.Replace.Text, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE", sql.LockByIdentityAndPartition.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("FOR UPDATE", sql.ReadByIdentityAndPartition.Text, StringComparison.Ordinal);
        Assert.Equal(sql.ReadByIdentityAndPartition.Parameters.Select(parameter => (parameter.Binding, parameter.Position, parameter.Placeholder, parameter.Kind)),
            sql.LockByIdentityAndPartition.Parameters.Select(parameter => (parameter.Binding, parameter.Position, parameter.Placeholder, parameter.Kind)));
        Assert.DoesNotContain("@", sql.ReadByIdentity.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", sql.ReadByIdentityAndPartition.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", sql.Upsert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", sql.Replace.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AtomicCreationBindsMappedFieldsInOrderAndKeepsTheInitialVersionOutOfTheWireParameters()
    {
        var mapping = OrderMapping();
        var snapshot = PostgresEntityRepositorySql.Create(mapping).CreateIfAbsent;
        var local = PostgresEntityRepositorySql.CreateLocalInsert(mapping);
        Assert.Contains("ON CONFLICT (\"tenant_id\", \"order_id\") DO NOTHING", local.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("RETURNING", local.Text, StringComparison.Ordinal);
        Assert.Contains(", 0::bigint) ON CONFLICT", local.Text, StringComparison.Ordinal);
        Assert.Equal(mapping.Fields.Length, local.Parameters.Length);
        Assert.Equal(Enumerable.Range(0, mapping.Fields.Length).Select(PostgresEntityRepositorySql.FieldBinding),
            local.Parameters.Select(slot => slot.Binding));
        Assert.Equal(mapping.Fields.Length + 1, snapshot.Parameters.Length);
        Assert.Equal(PostgresEntityRepositorySql.ObservationVersionBinding, snapshot.Parameters[^1].Binding);
        Assert.Contains("RETURNING \"xmin\"", snapshot.Text, StringComparison.Ordinal);
        Assert.Equal(snapshot.Parameters.Take(mapping.Fields.Length).Select(slot => (slot.Binding, slot.Position, slot.Placeholder, slot.Kind)),
            local.Parameters.Select(slot => (slot.Binding, slot.Position, slot.Placeholder, slot.Kind)));
    }

    [Fact]
    public void MappingRejectsMissingAndIncompatibleSemanticFields()
    {
        var entity = OrderEntity();
        using var dataSource = DataSource();
        var runtime = Runtime(dataSource);
        var missing = new PostgresEntityRepositoryMapping(
            new SqlQualifiedTable("freight_harness", "orders"),
            [
                new("id", "order_id", PostgresRelationQueryScalarType.Text),
                new("tenantId", "tenant_id", PostgresRelationQueryScalarType.Text)
            ],
            identityField: "id",
            partitionField: "tenantId");
        var incompatible = new PostgresEntityRepositoryMapping(
            OrderMapping().Table,
            [
                .. OrderMapping().Fields.Select(field => field.FieldName == "createdAt"
                    ? new PostgresEntityRepositoryFieldBinding(
                        field.FieldName,
                        field.Column.Value,
                        PostgresRelationQueryScalarType.Text)
                    : field)
            ],
            identityField: "id",
            partitionField: "tenantId");

        var missingError = Assert.Throws<ArgumentException>(() => new PostgresEntityRepository(entity, runtime, missing));
        var incompatibleError = Assert.Throws<ArgumentException>(() => new PostgresEntityRepository(entity, runtime, incompatible));

        Assert.Contains("missing entity field", missingError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("createdAt", incompatibleError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BatchRejectsCapacityAndCrossPartitionClaimsBeforeDatabaseAccess()
    {
        var entity = OrderEntity();
        using var dataSource = DataSource();
        var capacityRepository = new PostgresEntityRepository(
            entity,
            Runtime(dataSource),
            OrderMapping(maximumBatchItems: 1));
        var writes = new[]
        {
            Write(entity, id: "order-1", tenant: "tenant-a"),
            Write(entity, id: "order-2", tenant: "tenant-b")
        };

        var capacityError = await Assert.ThrowsAsync<NotSupportedException>(() => capacityRepository.UpsertBatch(
            OperationContext.Create(),
            new(writes, EntityBatchAtomicity.AllOrNothing)));

        var partitionRepository = new PostgresEntityRepository(entity, Runtime(dataSource), OrderMapping());
        var partitionError = await Assert.ThrowsAsync<NotSupportedException>(() => partitionRepository.UpsertBatch(
            OperationContext.Create(),
            new(writes, EntityBatchAtomicity.SamePartition)));

        Assert.Contains("at most 1", capacityError.Message, StringComparison.Ordinal);
        Assert.Contains("multiple partitions", partitionError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CoreObservationRejectsSchemaInvalidStateBeforeRepositoryAccess()
    {
        var entity = OrderEntity();
        var valid = Write(entity, id: "order-invalid", tenant: "tenant-a").Entity;
        var fields = valid.Observation.Fields.ToDictionary(
            static item => item.Key,
            static item => item.Value,
            StringComparer.Ordinal);
        fields.Add("unexpected", ObservationValue.FromString("invalid"));

        var error = Assert.Throws<ArgumentException>(() => Cohesive.Model.Observation.Create(
            entity.StateShape,
            fields));

        Assert.Contains("unknown field 'unexpected'", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadRejectsSchemaInvalidCompleteObservationBeforeSelectedFieldProjection()
    {
        var entity = OrderEntity();
        using var dataSource = DataSource();
        var repository = new PostgresEntityRepository(entity, Runtime(dataSource), OrderMapping());
        var invalid = ForeignSnapshot(entity, "order-invalid");

        var error = Assert.Throws<SemanticRuleViolationException>(() => repository.CreateValidatedReadSnapshot(
            complete: invalid,
            partition: "tenant-a",
            concurrencyToken: new("7"),
            selectedFields: new HashSet<string>(["id"], StringComparer.Ordinal)));

        Assert.Contains("does not match", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadValidatesCompleteObservationAndRetainsSelectionAsStorageMetadata()
    {
        var entity = OrderEntity();
        using var dataSource = DataSource();
        var repository = new PostgresEntityRepository(entity, Runtime(dataSource), OrderMapping());
        var complete = Write(entity, id: "order-1", tenant: "tenant-a").Entity;
        IReadOnlySet<string> selectedFields = new HashSet<string>(["id", "orderNumber"], StringComparer.Ordinal);

        var snapshot = repository.CreateValidatedReadSnapshot(
            complete: complete,
            partition: "tenant-a",
            concurrencyToken: new("7"),
            selectedFields: selectedFields);

        Assert.Equal(selectedFields, snapshot.LoadedFields);
        Assert.Equal("order-1", snapshot.Entity.Observation.GetField("id").GetRequiredString());
        Assert.Equal("ORD-order-1", snapshot.Entity.Observation.GetField("orderNumber").GetRequiredString());
        Assert.True(snapshot.Entity.Observation.TryGetField("tenantId", out _));
    }

    static EntityObservationSnapshot ForeignSnapshot(EntityDefinition entity, string id)
    {
        var valid = Write(entity, id: id, tenant: "tenant-a").Entity;
        ShapeGraph graph = new(new("tests/foreign-order-state/v1"), [entity.Shape]);
        var observation = Cohesive.Model.Observation.Create(
            new(graph, entity.Shape.Id),
            valid.Observation.Fields);
        return new(valid.EntityId, valid.Version, observation);
    }

    static EntityWriteRequest Write(EntityDefinition entity, string id, string tenant) => new(
        entity.CreateState(
            id,
            new RepositoryOrder
            {
                Id = id,
                TenantId = tenant,
                OrderNumber = $"ORD-{id}",
                CustomerAccountId = "customer-1",
                EquipmentClass = "DryVan",
                CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            },
            version: 1).Snapshot);

    static EntityDefinition OrderEntity()
    {
        QualifiedShapeId shapeId = new(
            new("cohesive.tests.postgres-entity-repository"),
            new("order"));
        var shape = RelationQuery.Expression().Clr.Shape<RepositoryOrder>(shapeId);
        var canonical = shape.Document.Graph.TryGetShape(shape.Id)
            ?? throw new InvalidOperationException("The repository test Order shape is absent.");
        return new(
            new("postgres-repository-test-order"),
            new Shape(
                canonical.Id,
                canonical.Fields,
                canonical.Constraints,
                canonical.Annotations,
                ShapeRoles.Entity));
    }

    static PostgresEntityRepositoryMapping OrderMapping(int maximumBatchItems = 64) => new(
        new SqlQualifiedTable("freight_harness", "orders"),
        [
            new("id", "order_id", PostgresRelationQueryScalarType.Text),
            new("tenantId", "tenant_id", PostgresRelationQueryScalarType.Text),
            new("orderNumber", "order_number", PostgresRelationQueryScalarType.Text),
            new("customerAccountId", "customer_account_id", PostgresRelationQueryScalarType.Text),
            new("equipmentClass", "equipment_class", PostgresRelationQueryScalarType.Text),
            new("createdAt", "created_at", PostgresRelationQueryScalarType.TimestampWithTimeZone)
        ],
        identityField: "id",
        partitionField: "tenantId",
        maximumBatchItems: maximumBatchItems);

    static NpgsqlDataSource DataSource() => NpgsqlDataSource.Create(
        "Host=localhost;Database=unused;Username=unused;Password=unused;Pooling=false");

    static PostgresNpgsqlRuntimeBinding Runtime(NpgsqlDataSource dataSource) => new(
        new("tests/postgres-entity-repository"),
        dataSource,
        "cohesive.tests");

    sealed record RepositoryOrder
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("tenantId")]
        public required string TenantId { get; init; }

        [JsonPropertyName("orderNumber")]
        public required string OrderNumber { get; init; }

        [JsonPropertyName("customerAccountId")]
        public required string CustomerAccountId { get; init; }

        [JsonPropertyName("equipmentClass")]
        public required string EquipmentClass { get; init; }

        [JsonPropertyName("createdAt")]
        public DateTimeOffset CreatedAt { get; init; }
    }
}
