namespace Cohesive.Tests.Model;

public sealed class EntityDefinitionCreateStateTests
{
    [Fact]
    public void ValidationReadsImmutableFieldsAndRechecksTheReceivingDefinition()
    {
        var number = new ScalarTypeRef(ScalarTypeKind.Int64);
        var definition = new EntityDefinition(new("stock"),
        [
            FieldDefinition.Create(new("quantity"), number, constraints:
                [new("positive", Expr.Gt(Expr.Field("quantity"), Expr.Const(0)), "Quantity must be positive.")]),
            FieldDefinition.Create(new("optional"), number, presence: FieldPresence.Optional)
        ], [new("omitted", Expr.Eq(Expr.Field("optional"), Expr.Null()))]);

        EntityState State(int quantity) => definition.CreateState("stock", new Dictionary<string, ObservationValue>
        {
            ["quantity"] = ObservationValue.FromInt64(quantity)
        });
        var valid = State(1);
        definition.ValidateState(valid);
        Assert.False(valid.Fields.ContainsKey("optional"));
        Assert.Equal("Quantity must be positive.", Assert.Throws<SemanticRuleViolationException>(
            () => definition.ValidateState(State(0))).Message);

        var stricter = definition with { Invariants = [new("minimum", Expr.Gt(Expr.Field("quantity"), Expr.Const(1)))] };
        Assert.Throws<InvariantViolationException>(() => stricter.ValidateState(valid));
        definition.ValidateState(valid);
    }

    [Fact]
    public void ComputedValuesAreOrderedAndIsolatedAcrossConcurrentValidations()
    {
        var number = new ScalarTypeRef(ScalarTypeKind.Int64);
        var definition = new EntityDefinition(new("totals"),
        [
            FieldDefinition.Create(new("base"), number),
            FieldDefinition.Create(new("first"), number, mutability: FieldMutability.Computed,
                compute: new(Expr.Add(Expr.Field("base"), Expr.Const(1)))),
            FieldDefinition.Create(new("second"), number, mutability: FieldMutability.Computed,
                compute: new(Expr.Add(Expr.Field("first"), Expr.Const(1))))
        ]);

        Parallel.For(0, 64, i =>
        {
            var input = new Dictionary<string, ObservationValue> { ["base"] = ObservationValue.FromInt64(i) };
            var state = definition.CreateState($"row-{i}", input, version: i);
            definition.ValidateState(state);
            Assert.Single(input);
            Assert.Equal(i + 2, state.Fields["second"].Int64);
            Assert.Equal(i, state.Version);
        });

        var wrong = Observation.Create(definition.StateShape, new Dictionary<string, ObservationValue>
        {
            ["base"] = ObservationValue.FromInt64(1),
            ["first"] = ObservationValue.FromInt64(2),
            ["second"] = ObservationValue.FromInt64(99)
        });
        var invalid = new EntityState(new(new("corrupt"), 3, wrong));
        var error = Assert.Throws<SemanticRuleViolationException>(() => definition.ValidateState(invalid));
        Assert.Contains("Computed field 'second'", error.Message);
        Assert.Equal(99, invalid.Fields["second"].Int64);
    }

    [Theory]
    [InlineData(FieldPresence.Required, FieldNullability.Nullable)]
    [InlineData(FieldPresence.Required, FieldNullability.NonNullable)]
    [InlineData(FieldPresence.Optional, FieldNullability.Nullable)]
    [InlineData(FieldPresence.Optional, FieldNullability.NonNullable)]
    public void PresenceAndNullabilityRemainIndependentAcrossStateConstructionAndValidation(
        FieldPresence presence, FieldNullability nullability)
    {
        var definition = new EntityDefinition(new("nullable-state"),
            [new(new("value"), new ScalarTypeRef(ScalarTypeKind.String), presence: presence, nullability: nullability)]);
        Dictionary<string, ObservationValue> suppliedNull = new() { ["value"] = ObservationValue.Null };
        Dictionary<string, ObservationValue> absent = [];
        if (nullability == FieldNullability.Nullable)
        {
            var state = definition.CreateState("one", suppliedNull);
            Assert.Equal(ObservationValue.Null, state.Observation.GetField("value"));
            definition.ValidateObservation(state.Observation);
            definition.ValidateState(state);
            Assert.Equal(state.Snapshot, definition.CreateState(state.Snapshot).Snapshot);
            Assert.True(ValueContract.FromField(definition.Fields[0]).IsSatisfiedByConstant(ObservationValue.Null));
        }
        else
            Assert.Throws<SemanticRuleViolationException>(() => definition.CreateState("one", suppliedNull));

        if (presence == FieldPresence.Required)
            Assert.Throws<SemanticRuleViolationException>(() => definition.CreateState("one", absent));
        else
            Assert.False(definition.CreateState("one", absent).Observation.TryGetField("value", out _));
    }

    [Fact]
    public void StateRetainsSnapshotFieldsButIsolatesMutableCallersAndRevalidatesTypes()
    {
        var definition = new EntityDefinition(new("Customer"), EntityShape("Customer", ScalarTypeKind.String));
        Dictionary<string, ObservationValue> supplied = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Value"] = ObservationValue.FromString("before")
        };
        var first = definition.CreateState("first", supplied, 7);
        supplied["value"] = ObservationValue.FromString("after");
        Assert.Equal("before", first.Fields["Value"].GetRequiredString());
        Assert.False(first.Fields.ContainsKey("value"));
        Assert.Equal("after", definition.CreateState("second", supplied).Fields["Value"].GetRequiredString());

        var copy = definition.CreateState("copy", first.Fields, 8);
        Assert.Same(first.Fields, copy.Fields);
        Assert.Equal("copy", copy.EntityId.Value);
        Assert.Equal(8, copy.Version);
        Assert.Equal(first.Observation, copy.Observation);
        var different = new EntityDefinition(new("Customer"), EntityShape("Customer", ScalarTypeKind.Int64));
        var error = Assert.Throws<SemanticRuleViolationException>(() => different.CreateState("copy", first.Fields));
        Assert.Contains("state field 'Value'", error.Message);
    }

    [Fact]
    public void UnknownNamesPrecedeInvalidValuesAndUseExactCase()
    {
        var definition = new EntityDefinition(new("Customer"), EntityShape("Customer", ScalarTypeKind.String));
        var input = ObservationValue.FromObject(new Dictionary<string, ObservationValue>
        {
            ["Value"] = ObservationValue.FromInt64(123),
            ["value"] = ObservationValue.FromString("wrong case")
        });
        var error = Assert.Throws<SemanticRuleViolationException>(() => definition.CreateState("id", input.Fields!));
        Assert.Contains("unknown field 'value'", error.Message);
        var projected = Assert.Throws<SemanticRuleViolationException>(() => definition.CreateSnapshot("id", input));
        Assert.Equal(error.Message, projected.Message);
    }

    [Fact]
    public void InlineStateShapeIdentity_IsDeterministicAndChangesWithShapeSemantics()
    {
        var first = new EntityDefinition(new("Customer"), EntityShape("Customer", ScalarTypeKind.String));
        var equivalent = new EntityDefinition(new("Customer"), EntityShape("Customer", ScalarTypeKind.String));
        var changed = new EntityDefinition(new("Customer"), EntityShape("Customer", ScalarTypeKind.Int64));

        Assert.Equal(first.StateShape.QualifiedId, equivalent.StateShape.QualifiedId);
        Assert.NotEqual(first.StateShape.QualifiedId, changed.StateShape.QualifiedId);
        Assert.Equal(first.Shape.Id, first.StateShape.ShapeId);
    }

    [Fact]
    public void GraphBackedStateShape_RetainsDeclaredGraphRevision()
    {
        var shape = EntityShape("Customer", ScalarTypeKind.String);
        ShapeGraph graph = new(new("customer-domain/v7"), [shape]);
        var definition = new EntityDefinition(
            new("Customer"),
            new EntityShapeGraphBinding(
                new(graph.Id, shape.Id),
                Cohesive.Model.Serialization.ShapeGraphDocument.FromGraph(graph)));

        Assert.Equal(new QualifiedShapeId(graph.Id, shape.Id), definition.StateShape.QualifiedId);
        Assert.Same(graph, definition.StateShape.Graph);
    }

    [Fact]
    public void CreateState_FromObservation_PreservesObservationInstance()
    {
        var entity = new CustomerEntity();
        var observation = Cohesive.Model.Observation.Create(
            entity.Definition.StateShape,
            new Dictionary<string, ObservationValue>(StringComparer.Ordinal)
            {
                [nameof(CustomerEntity.Id)] = ObservationValue.FromString("customer-1"),
                [nameof(CustomerEntity.Name)] = ObservationValue.FromString("Acme Freight")
            });
        EntityObservationSnapshot snapshot = new(new("customer-1"), version: 7, observation);

        var state = entity.Definition.CreateState(snapshot);

        Assert.Same(observation, state.Observation);
        Assert.Equal("customer-1", state.EntityId.Value);
        Assert.Equal(7, state.Version);
    }

    [Fact]
    public void ValidateObservation_AcceptsACompleteValidObservationWithoutConstructingState()
    {
        var entity = new CustomerEntity();
        var observation = Cohesive.Model.Observation.Create(
            entity.Definition.StateShape,
            new Dictionary<string, ObservationValue>(StringComparer.Ordinal)
            {
                [nameof(CustomerEntity.Id)] = ObservationValue.FromString("customer-1"),
                [nameof(CustomerEntity.Name)] = ObservationValue.FromString("Acme Freight")
            });

        entity.Definition.ValidateObservation(observation);
    }

    [Fact]
    public void CoreObservation_RejectsValuedUnknownFieldBeforeEntityStateConstruction()
    {
        var entity = new CustomerEntity();
        var error = Assert.Throws<ArgumentException>(() => Cohesive.Model.Observation.Create(
            entity.Definition.StateShape,
            new Dictionary<string, ObservationValue>(StringComparer.Ordinal)
            {
                [nameof(CustomerEntity.Id)] = ObservationValue.FromString("customer-1"),
                [nameof(CustomerEntity.Name)] = ObservationValue.FromString("Acme Freight"),
                ["Unexpected"] = ObservationValue.FromString("value")
            }));

        Assert.Contains("unknown field 'Unexpected'", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    sealed class Shipment
    {
        public int Quantity { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("tenant")]
        public string? Tenant { get; set; }

        public string Id { get; set; } = "first";
    }

    [Fact]
    public void CompleteScalarObjectOwnsItsSlotsAndMatchesCanonicalState()
    {
        var definition = new EntityDefinition(new("shipment"),
        [
            new(new("tenant"), new ScalarTypeRef(ScalarTypeKind.String), nullability: FieldNullability.Nullable),
            new(new("Id"), new ScalarTypeRef(ScalarTypeKind.String)),
            new(new("Quantity"), new ScalarTypeRef(ScalarTypeKind.Int32))
        ]);
        var shipment = new Shipment { Quantity = int.MinValue };
        var first = definition.CreateState("first", shipment, 7);
        var canonical = definition.CreateState("first", ObservationValue.FromObject(shipment).Fields!, 7);
        Assert.Equal(canonical.Snapshot, first.Snapshot);
        Assert.Equal(canonical.Observation.ComputeFingerprint(), first.Observation.ComputeFingerprint());
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            Assert.IsType<OrdinalObservationFields>(first.Fields);

        shipment.Id = "second";
        shipment.Quantity = int.MaxValue;
        shipment.Tenant = "west";
        var second = definition.CreateState("second", shipment, 8);
        Assert.Equal(ObservationValue.FromInt64(int.MaxValue), second.Fields["Quantity"]);
        Assert.Equal(ObservationValue.FromString("west"), second.Fields["tenant"]);
        Assert.Equal(ObservationValue.Null, first.Fields["tenant"]);
        Assert.Equal(ObservationValue.FromInt64(int.MinValue), first.Fields["Quantity"]);
        Assert.Equal("first", first.Fields["Id"].GetRequiredString());
        Assert.Throws<ArgumentOutOfRangeException>(() => definition.CreateState("second", shipment, -1));
    }

    [Fact]
    public void SnapshotOnlyMappingOwnsValuesAndValidatesFallbackState()
    {
        var definition = new EntityDefinition(new("shipment"),
        [
            new(new("Id"), new ScalarTypeRef(ScalarTypeKind.String)),
            new(new("tenant"), new ScalarTypeRef(ScalarTypeKind.String), presence: FieldPresence.Optional,
                nullability: FieldNullability.Nullable),
            new(new("Quantity"), new ScalarTypeRef(ScalarTypeKind.Int32))
        ]);
        var shipment = new Shipment { Quantity = 7 };
        var snapshot = definition.CreateSnapshot("first", shipment, 9);
        var explicitFields = ObservationValue.FromObject(shipment).Fields!;
        shipment.Quantity = 99;
        Assert.Equal(definition.CreateState("first", explicitFields, 9).Snapshot, snapshot);
        definition.ValidateObservation(snapshot.Observation);

        var sparse = definition.CreateSnapshot("first", new { Id = "first", Quantity = 7 }, 9);
        Assert.False(sparse.Observation.TryGetField("tenant", out _));
        Assert.True(snapshot.Observation.TryGetField("tenant", out var tenant));
        Assert.Equal(ObservationValue.Null, tenant);
        Assert.Throws<ArgumentOutOfRangeException>(() => definition.CreateSnapshot("first", shipment, -1));
        Assert.Throws<SemanticRuleViolationException>(() => definition.CreateSnapshot("first", new { Id = "first" }));
    }

    [Fact]
    public void OrdinalValidationUsesReceivingFieldsEvenWhenGraphIdsMatch()
    {
        var definition = new EntityDefinition(new("customer"), EntityShape("customer", ScalarTypeKind.String));
        var shape = EntityShape("customer", ScalarTypeKind.Int64);
        ShapeGraph graph = new(definition.StateShape.Graph.Id, [shape]);
        GraphShapeId foreign = new(graph, shape.Id);
        var layout = ObservationLayout.Create(foreign);
        var observation = Cohesive.Model.Observation.Create(foreign, layout,
            System.Collections.Immutable.ImmutableArray.Create(ObservationValue.FromInt64(42)));
        Assert.Equal(definition.StateShape.QualifiedId, observation.ShapeId);
        var error = Assert.Throws<SemanticRuleViolationException>(() => definition.ValidateObservation(observation));
        Assert.Contains("field 'Value'", error.Message);
    }

    [Fact]
    public void ProjectionUsesEachDefinitionAndPreservesFirstInvalidField()
    {
        var definition = new CustomerEntity().Definition;
        var row = new { Name = "Acme", Id = "42" };
        var other = new EntityDefinition(new("other"),
        [
            new(new("Name"), new ScalarTypeRef(ScalarTypeKind.Int64)),
            new(new("Id"), new ScalarTypeRef(ScalarTypeKind.Int64))
        ]);
        var invalid = row with { Id = "invalid" };
        var reference = Assert.Throws<SemanticRuleViolationException>(() =>
            other.CreateState("a", ObservationValue.FromObject(invalid).Fields!));
        Assert.Equal("42", definition.CreateState("a", row).Fields["Id"].GetRequiredString());
        var projected = Assert.Throws<SemanticRuleViolationException>(() => other.CreateState("a", invalid));
        Assert.Equal(reference.Message, projected.Message);
        Assert.Contains("'Id'", projected.Message);
        Assert.Throws<SemanticRuleViolationException>(() =>
            definition.CreateState("a", new { Id = "42", Name = "Acme", Extra = 1 }));
    }

    [Fact]
    public void ScalarObjectRejectsNullWithoutReadingItsGetterAgain()
    {
        var definition = new EntityDefinition(new("required"),
            [new(new("Value"), new ScalarTypeRef(ScalarTypeKind.String), nullability: FieldNullability.NonNullable)]);
        var source = new CountedNull();
        var error = Assert.Throws<SemanticRuleViolationException>(() => definition.CreateState("id", source));
        Assert.Contains("null for non-nullable field 'Value'", error.Message);
        Assert.Equal(1, source.Calls);
    }

    sealed class CountedNull
    {
        internal int Calls;
        public string? Value { get { Calls++; return null; } }
    }

    sealed class CustomerEntity : Entity<CustomerEntity>
    {
        public CustomerEntity()
        {
            Id = WriteOnceField<string>(nameof(Id));
            Name = MutableField<string>(nameof(Name));
        }

        public Field<string> Id { get; }

        public Field<string> Name { get; }
    }

    static Shape EntityShape(string id, ScalarTypeKind valueKind) => new(
        new(id),
        [new(new("Value"), new ScalarTypeRef(valueKind))],
        role: ShapeRoles.Entity);
}
