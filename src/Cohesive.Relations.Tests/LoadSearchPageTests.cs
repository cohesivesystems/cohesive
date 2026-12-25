using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Tests;

public sealed class LoadSearchPageTests
{
    public sealed record Load(string Id, string CustomerId, string? CarrierId, string? EquipmentId);
    public sealed record Customer(string Id, string Name);
    public sealed record Carrier(string Id, string Name);
    public sealed record Equipment(string Id, string TypeId);
    public sealed record EquipmentType(string Id, string Name);
    public sealed record Preferences(string Id, string Name);
    public sealed record Profile(string Id, string Name);
    public sealed record Stop(string Id, string LoadId, string FacilityId);
    public sealed record Facility(string Id, string Name);
    public sealed record Shipment(string Id, string LoadId, string Name);
    public sealed record TrackingEvent(string Id, string LoadId, string Name);
    public sealed record DispatchNote(string Id, string LoadId, string Name);
    public sealed record Item(string Id, string? Name);
    public sealed record Document(string Id, string? Customer, string? Carrier, string? EquipmentType,
        string? Preferences, string? Profile, IReadOnlyList<Item> Stops, IReadOnlyList<Item> Shipments,
        IReadOnlyList<Item> Events, IReadOnlyList<Item> Notes);

    [Fact]
    public void CompiledSlotsKeepScalarBoundsPresenceAndConstraints()
    {
        ValueContract[] contracts =
        [
            new(new ScalarTypeRef(ScalarTypeKind.String)),
            new(new ScalarTypeRef(ScalarTypeKind.String), constraints: [new MaxLengthConstraint(2)]),
            new(new ScalarTypeRef(ScalarTypeKind.String), cardinality: FieldCardinality.Many),
            new(new ScalarTypeRef(ScalarTypeKind.Guid)),
            new(new ScalarTypeRef(ScalarTypeKind.Int32)),
            new(new ScalarTypeRef(ScalarTypeKind.Int64), presence: FieldPresence.Optional, nullability: FieldNullability.Nullable)
        ];
        ObservationValue[] values =
        [
            ObservationValue.Null, ObservationValue.Undefined, ObservationValue.FromString("ok"),
            ObservationValue.FromString("long"), ObservationValue.FromString(Guid.Empty.ToString()),
            ObservationValue.FromInt64(int.MaxValue), ObservationValue.FromInt64(1L + int.MaxValue),
            ObservationValue.FromDouble(1.5), ObservationValue.FromDouble(1),
            ObservationValue.FromObject(new[] { "a", "b" })
        ];
        var primary = new RootedRelation<Document>.SlotCheck(contracts[1], hasFallback: true);
        Assert.True(primary.Accepts(ObservationValue.Null));
        Assert.True(primary.Accepts(ObservationValue.Undefined));
        Assert.False(primary.Accepts(ObservationValue.FromString("long")));
        foreach (var contract in contracts)
        {
            var slot = new RootedRelation<Document>.SlotCheck(contract);
            foreach (var value in values)
                Assert.Equal(contract.IsSatisfiedByConstant(value), slot.Accepts(value));
        }
    }

    [Fact]
    public void SnapshotKeysRetainNestedOwnerPathsAndNamedFallback()
    {
        var shape = new ClrShapeGraphBuilder().UsePublicJsonContracts(System.Text.Json.JsonSerializerOptions.Default)
            .AddShape<Customer>().BuildResult().GetShape<Customer>();
        var layout = ObservationLayout.Create(shape);
        var nested = FieldPath.Capture<ShipmentOwner>(x => x.Customer.Id);
        var owner = SnapshotKey.ForPath(layout, nested);
        var row = ObservationValue.FromObject(new ShipmentOwner(new("c", "Customer")));
        Assert.True(owner.TryRead(row, nested, out var key));
        Assert.Equal("c", key.String);
        var identity = new SnapshotKey(layout, "Id");
        Assert.True(identity.TryRead(ObservationValue.FromObject(new Customer("other", "Name")), out key));
        Assert.Equal("other", key.String);
    }

    sealed record ShipmentOwner(Customer Customer);

    [Fact]
    public void SnapshotFieldOrdinalsAreScopedToTheirLayout()
    {
        var graph = new ClrShapeGraphBuilder().UsePublicJsonContracts(System.Text.Json.JsonSerializerOptions.Default)
            .AddShape<Customer>().AddShape<Shipment>().BuildResult();
        var layout = ObservationLayout.Create(graph.GetShape<Customer>());
        var ordinal = layout.GetOrdinal("Name");
        var other = graph.GetShape<Shipment>();
        Assert.NotEqual(ordinal, ObservationLayout.Create(other).GetOrdinal("Name"));
        var row = RootedInputAdmission<Shipment>.PrepareValue(other, compact: true)(new("s", "l", "Cargo"));
        Assert.True(row.TryReadSnapshot(layout, ordinal, "Name", out var name));
        Assert.Equal("Cargo", name.String);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdmittedRowsStayIndependentAcrossChunksAndCountUnderestimates(bool compact)
    {
        var shape = new ClrShapeGraphBuilder().UsePublicJsonContracts(System.Text.Json.JsonSerializerOptions.Default)
            .AddShape<Customer>().BuildResult().GetShape<Customer>();
        var admit = RootedInputAdmission<Customer>.PrepareValue(shape, 1100, compact);
        var rows = Enumerable.Range(0, 1102).Select(i => new Customer($"c{i}", $"name{i}")).ToArray();
        var snapshot = rows.Select(admit).ToArray();
        for (var i = 0; i < rows.Length; i++)
        {
            var expected = Observation.Create(shape, ObservationValue.FromObject(rows[i])).Value;
            Assert.Equal(expected, snapshot[i]);
            foreach (var (name, value) in expected.Fields!)
                Assert.Equal(value, snapshot[i].GetProperty(name));
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(1100, 1102)]
    [InlineData(2, 4)]
    public void PagePositionsAndExpandedEvidenceMatchAdmissionOrder(int capacity, int count)
    {
        var shape = new ClrShapeGraphBuilder().UsePublicJsonContracts(System.Text.Json.JsonSerializerOptions.Default)
            .AddShape<Customer>().BuildResult().GetShape<Customer>();
        var admit = RootedInputAdmission<Customer>.PrepareValue(shape, capacity, compact: true);
        var builder = new AdmittedRows.Builder(capacity, "Id");
        for (var i = 0; i < count; i++)
        {
            var id = $"c{count - i}";
            builder.Add(id, admit(new(id, $"name{i}")));
        }
        var snapshot = builder.Finish();
        var evidence = snapshot.Materialize();
        Assert.Equal(count, snapshot.Length);
        Assert.Equal(count, evidence.Length);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal($"c{count - i}", snapshot[i].Id);
            Assert.Equal($"name{i}", snapshot[i].Value.GetProperty("Name").String);
            Assert.Equal(snapshot[i], evidence[i]);
        }
        Assert.Throws<IndexOutOfRangeException>(() => snapshot[count]);
    }

    [Fact]
    public void MixedRowsRetainTheCompactPrefixAndExplicitKeys()
    {
        var shape = new ClrShapeGraphBuilder().UsePublicJsonContracts(System.Text.Json.JsonSerializerOptions.Default)
            .AddShape<Customer>().BuildResult().GetShape<Customer>();
        var admit = RootedInputAdmission<Customer>.PrepareValue(shape, 3, compact: true);
        var builder = new AdmittedRows.Builder(3, "Id");
        var first = admit(new("b", "First"));
        builder.Add("b", first);
        builder.Add("a", ObservationValue.FromObject(new Customer("a", "Second")));
        builder.Add("c", admit(new("c", "Third")));
        var evidence = builder.Finish().Materialize();
        Assert.Equal(["b", "a", "c"], evidence.Select(row => row.Id));
        Assert.Equal(["First", "Second", "Third"], evidence.Select(row => row.Value.GetProperty("Name").String));

        var custom = new AdmittedRows.Builder(1, null);
        custom.Add("external", first);
        Assert.Equal("external", custom.Finish()[0].Id);
    }

    [Fact]
    public void CompactAdmissionPreservesValidationAndPreviouslyCapturedValues()
    {
        var shape = new ClrShapeGraphBuilder().UsePublicJsonContracts(System.Text.Json.JsonSerializerOptions.Default)
            .AddShape<Customer>().BuildResult().GetShape<Customer>();
        var admit = RootedInputAdmission<Customer>.PrepareValue(shape, 4, compact: true);
        var first = admit(new("a", "Original"));
        var invalid = new Customer("b", null!);
        var expected = Assert.Throws<ArgumentException>(() => RootedInputAdmission<Customer>.PrepareValue(shape)(invalid));
        var actual = Assert.Throws<ArgumentException>(() => admit(invalid));
        Assert.Equal(expected.Message, actual.Message);
        var third = admit(new("c", "Later"));
        Assert.Equal("Original", first.GetProperty("Name").String);
        Assert.Equal("Later", third.GetProperty("Name").String);
    }

    static RootedRelation<Document> Search()
    {
        var a = RelationQuery.Expression();
        var loads = a.Source<Load>();
        var customer = a.Traverse(loads, loads.Binding,
            a.Relationship<Load, Customer>(x => x.CustomerId, id: new("CustomerLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var carrier = a.Traverse(customer, loads.Binding,
            a.Relationship<Load, Carrier>(x => x.CarrierId, id: new("CarrierLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var equipment = a.Traverse(carrier, loads.Binding,
            a.Relationship<Load, Equipment>(x => x.EquipmentId, id: new("EquipmentLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var equipmentType = a.Traverse(equipment, equipment.Binding,
            a.Relationship<Equipment, EquipmentType>(x => x.TypeId, id: new("EquipmentTypeLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var preferences = a.Traverse(equipmentType, customer.Binding,
            a.Relationship<Customer, Preferences>(x => x.Id, id: new("PreferencesLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var profile = a.Traverse(preferences, carrier.Binding,
            a.Relationship<Carrier, Profile>(x => x.Id, id: new("ProfileLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var stop = a.TraverseInverse(profile.Node, loads.Binding,
            a.Relationship<Stop, Load>(x => x.LoadId, id: new("StopLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var facility = a.Traverse(stop, stop.Binding,
            a.Relationship<Stop, Facility>(x => x.FacilityId, id: new("FacilityLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var shipment = a.TraverseInverse(facility.Node, loads.Binding,
            a.Relationship<Shipment, Load>(x => x.LoadId, id: new("ShipmentLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var trackingEvent = a.TraverseInverse(shipment.Node, loads.Binding,
            a.Relationship<TrackingEvent, Load>(x => x.LoadId, id: new("TrackingEventLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        var dispatchNote = a.TraverseInverse(trackingEvent.Node, loads.Binding,
            a.Relationship<DispatchNote, Load>(x => x.LoadId, id: new("DispatchNoteLink")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        return a.SingleOrDefault<Document>().From(dispatchNote, loads, l => l.Id)
            .Identity(r => r.Id)
            .Field(r => r.Customer, customer, x => x.Name)
            .Field(r => r.Carrier, carrier, x => x.Name)
            .Field(r => r.EquipmentType, equipmentType, x => x.Name)
            .Field(r => r.Preferences, preferences, x => x.Name)
            .Field(r => r.Profile, profile, x => x.Name)
            .Collection(r => r.Stops, stop, x => x.Id, i => i.Id,
                child => child.Field(i => i.Name, facility, x => x.Name))
            .Collection(r => r.Shipments, shipment, x => x.Id, i => i.Id,
                child => child.Field(i => i.Name, shipment, x => x.Name))
            .Collection(r => r.Events, trackingEvent, x => x.Id, i => i.Id,
                child => child.Field(i => i.Name, trackingEvent, x => x.Name))
            .Collection(r => r.Notes, dispatchNote, x => x.Id, i => i.Id,
                child => child.Field(i => i.Name, dispatchNote, x => x.Name))
            .BuildRelation(new("Search"));
    }

    [Theory]
    [InlineData(false, 1, true, false)]
    [InlineData(true, 1, true, false)]
    [InlineData(true, 3, true, false)]
    [InlineData(true, 4, false, false)]
    [InlineData(true, 4, true, true)]
    public async Task SnapshotPositionsPreserveSharedLeavesAndInterleavedOwners(
        bool typed, int concurrency, bool sharedSecondBatch, bool deferLeaves)
    {
        var sources = new RootedPageSources()
            .Bind<Customer>((_, _) => Task.FromResult<Customer[]>([new("c", "Alice")]))
            .Bind<Carrier>((_, _) => Task.FromResult<Carrier[]>([new("r", "Truck")]))
            .Bind<Equipment>((_, _) => Task.FromResult<Equipment[]>([new("e", "t")]))
            .Bind<EquipmentType>((_, _) => Task.FromResult<EquipmentType[]>([new("t", "Van")]))
            .Bind<Preferences>((_, _) => Task.FromResult<Preferences[]>([new("c", "Morning")]))
            .Bind<Profile>((_, _) => Task.FromResult<Profile[]>([new("r", "Local")]))
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([new("3", "b", "f"), new("1", "a", "f"), new("2", "b", "g")]))
            .Bind<Facility>((_, _) => Task.FromResult<Facility[]>([new("g", "West"), new("f", "East")]))
            .Bind<Shipment>((_, _) => Task.FromResult<Shipment[]>([new("4", "b", "Mail"), new("5", "a", "Box")]))
            .Bind<TrackingEvent>((_, _) => Task.FromResult<TrackingEvent[]>([]))
            .Bind<DispatchNote>((_, _) => Task.FromResult<DispatchNote[]>([]));
        var individual = sources.Readers.ToDictionary();
        var batches = new List<Type[]>();
        RootedPageSources.Read combined = async (limit, requests, token) =>
        {
            batches.Add(requests.Select(r => r.Type).ToArray());
            var results = await Task.WhenAll(requests.Select(r => individual[r.Type](limit, [r], token)));
            return results.Select(r => r.Single()).ToArray();
        };
        foreach (var type in individual.Keys)
            if (type != typeof(Facility) && type != typeof(Preferences) && type != typeof(Profile)
                && (type != typeof(EquipmentType) || sharedSecondBatch))
                sources.Readers[type] = combined;
        var relation = Search();
        relation.ProbeTypedPages = typed;
        Assert.True(relation.SupportsTypedPages);
        var page = await relation.ReadPageAsync<Load>([new("b", "c", "r", "e"), new("a", "c", "r", "e")],
            sources, new(2, 3, 100, ConcurrentReads: concurrency));
        Assert.Equal(sharedSecondBatch ? 2 : 1, batches.Count);
        Assert.Contains(typeof(Stop), batches[0]);
        foreach (var leaf in new[] { typeof(Shipment), typeof(DispatchNote), typeof(TrackingEvent) })
            Assert.Contains(leaf, batches[deferLeaves ? 1 : 0]);
        Assert.Equal(["a", "b"], page.Rows.Select(row => row.Id));
        Assert.All(page.Rows, row => Assert.Equal(("Alice", "Truck", "Van", "Morning", "Local"),
            (row.Customer, row.Carrier, row.EquipmentType, row.Preferences, row.Profile)));
        Assert.Equal(new Item("1", "East"), Assert.Single(page.Rows[0].Stops));
        Assert.Equal([new Item("2", "West"), new Item("3", "East")], page.Rows[1].Stops);
        Assert.Equal(["Box", "Mail"], page.Rows.Select(row => Assert.Single(row.Shipments).Name));
        Assert.Equal(["a", "b"], page.Dependencies.Where(d => d.Key == "f").Select(d => d.Root).Order());
    }

    [Fact]
    public async Task TwelveInputsShareOneRootPageWithIndependentChildCollections()
    {
        // Both reads must have started before either can return. No timing comparison is needed.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<T[]> Read<T>(T row)
        {
            if (Interlocked.Increment(ref calls) == 2)
                started.SetResult();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return [row];
        }
        var sources = new RootedPageSources()
            .Bind<Customer>((_, _) => Read(new Customer("c", "Alice")))
            .Bind<Carrier>((_, _) => Read(new Carrier("r", "Truck")))
            .Bind<Equipment>((_, _) => Task.FromResult<Equipment[]>([new("e", "t")]))
            .Bind<EquipmentType>((_, _) => Task.FromResult<EquipmentType[]>([new("t", "Van")]))
            .Bind<Preferences>((_, _) => Task.FromResult<Preferences[]>([new("c", "Morning")]))
            .Bind<Profile>((_, _) => Task.FromResult<Profile[]>([new("r", "Local")]))
            .Bind<Stop>((_, _) => Task.FromResult<Stop[]>([new("1", "a", "f"), new("2", "a", "g")]))
            .Bind<Facility>((_, _) => Task.FromResult<Facility[]>([new("f", "East"), new("g", "West")]))
            .Bind<Shipment>((_, _) => Task.FromResult<Shipment[]>([new("3", "a", "Cargo"), new("4", "a", "Mail")]))
            .Bind<TrackingEvent>((_, _) => Task.FromResult<TrackingEvent[]>([new("5", "a", "Arrival")]))
            .Bind<DispatchNote>((_, _) => Task.FromResult<DispatchNote[]>([new("6", "a", "Fragile")]));
        var routes = Search();
        var page = await routes.ReadPageAsync<Load>([new("a", "c", "r", "e"), new("b", "c", null, null)], sources,
            new(Roots: 2, SourceRows: 2, Dependencies: 100, ConcurrentReads: 7));
        var first = page.Rows[0];
        Assert.Equal(("Alice", "Truck", "Van", "Morning", "Local"),
            (first.Customer, first.Carrier, first.EquipmentType, first.Preferences, first.Profile));
        Assert.Equal([new Item("1", "East"), new Item("2", "West")], first.Stops);
        Assert.Equal([new Item("3", "Cargo"), new Item("4", "Mail")], first.Shipments);
        Assert.Equal(new Item("5", "Arrival"), Assert.Single(first.Events));
        Assert.Equal(new Item("6", "Fragile"), Assert.Single(first.Notes));
        var second = page.Rows[1];
        Assert.Null(second.EquipmentType);
        Assert.Null(second.Profile);
        Assert.Empty(second.Stops);
        Assert.Contains(new("b", routes.TraversalInput<Preferences>(), "c"), page.Dependencies);
        Assert.Contains(new("a", routes.TraversalInput<EquipmentType>(), "t"), page.Dependencies);
    }
}
