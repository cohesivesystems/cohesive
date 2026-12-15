using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Model;
using Cohesive.Relations.Diagnostics;
using Cohesive.Relations.Execution;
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
        Load[] loads = [new("z", "c", null)];
        var rows = await mapping.MapAsync(evaluator, loads);
        var outcome = await mapping.EvaluateAsync(evaluator, loads, load => load.Id);
        var physical = outcome.PhysicalExecution!;
        var request = new RelationQueryExecutionRequest(physical.Request.Plan, physical.Evidence!, policy);
        var reference = RelationQueryInMemoryInterpreter.Default.Execute(request);
        var indexed = new RelationQueryInMemoryInterpreter { ReuseValidatedEvidence = true }.Execute(request);
        Assert.Equal(reference.Diagnostics.ToArray(), indexed.Diagnostics.ToArray());
        Assert.Equal(JsonSerializer.Serialize(reference.RequirementGapAnalysis.Decisions),
            JsonSerializer.Serialize(indexed.RequirementGapAnalysis.Decisions));
        var referenceRow = Assert.Single(reference.Relation!.Rows);
        var indexedRow = Assert.Single(indexed.Relation!.Rows);
        Assert.Equal(referenceRow.Value, indexedRow.Value);
        Assert.Equal(referenceRow.InputOccurrences.ToArray(), indexedRow.InputOccurrences.ToArray());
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
        var list = customers.ToList();
        var evaluator = mapping.CreateInMemoryEvaluator(s => s.Bind(equipment).Bind(list));
        list.Clear();
        equipment[0] = new("e", "Changed");
        Load[] loads = [new("z", "c", "e")];
        Assert.Empty(await mapping.MapAsync(evaluator, Array.Empty<Load>()));
        Assert.Equal(new Result("z", "Ada", "Truck"), Assert.Single(await mapping.MapAsync(evaluator, loads)));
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

    public sealed record Stop(string Id, string LoadId, int Sequence);
    public sealed record Item(string Id, int Sequence);
    public sealed record Route(string Id, string Customer, IReadOnlyList<Item> Stops);

    static RootedRelation<Route> Routes(RelationQueryExpressionAuthoring? author = null, bool ordered = false)
    {
        author ??= RelationQuery.Expression();
        var loads = author.Source<Load>();
        var customers = author.Traverse<Load, Customer>(loads, load => load.CustomerId,
            requirement: QueryInputRequirement.Required, relationshipId: new("Load.Customer"));
        var parent = author.Relationship<Stop, Load>(stop => stop.LoadId, id: new("Stop.Load"));
        var stops = author.TraverseInverse(customers.Node, loads.Binding, parent,
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        return author.SingleOrDefault<Route>().From(stops, loads, load => load.Id)
            .Identity(result => result.Id)
            .Field(result => result.Customer, customers, customer => customer.Name)
            .Collection(result => result.Stops, stops, stop => stop.Id, item => item.Id,
                child =>
                {
                    child.Field(item => item.Sequence, stops, stop => stop.Sequence);
                    if (ordered) child.OrderBy(item => item.Sequence);
                })
            .BuildRelation(new("Route"));
    }

    [Fact]
    public async Task InverseLookupRetainsLocalIdsAndEmptyOwners()
    {
        var routes = Routes();
        Load[] roots = [new("b", "c", null), new("a", "c", null), new("empty", "c", null)];
        Stop[] stops = [new("1", "b", 5), new("1", "a", 4), new("2", "a", 3), new("3", "outside", 9)];
        var outcome = await routes.EvaluateInMemoryAsync(roots, sources =>
            sources.Bind(new[] { new Customer("c", "Ada") }).BindChildren(stops));
        Assert.True(outcome.IsSuccessful, string.Join(Environment.NewLine, outcome.Diagnostics.Select(d => d.Message)
            .Concat(outcome.PhysicalPlanning?.Diagnostics.Select(d => d.Message) ?? [])
            .Concat(outcome.PhysicalExecution?.Diagnostics.Select(d => d.Message) ?? [])
            .Concat(outcome.Result?.Diagnostics.Select(d => d.Message) ?? [])));
        var result = routes.Materialize(outcome);
        Assert.Equal(new[] { "a", "b", "empty" }, result.Select(row => row.Id));
        Assert.All(result, row => Assert.Equal("Ada", row.Customer));
        Assert.Equal(new Item[] { new("1", 4), new("2", 3) }, result[0].Stops);
        Assert.Equal(new Item("1", 5), Assert.Single(result[1].Stops));
        Assert.Empty(result[2].Stops);
        Assert.Throws<ArgumentException>(() => Routes().Materialize(outcome));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreparedProjectionMatchesInterpreterWithOptionalChildrenAndRequiredGaps(bool hasCustomer)
    {
        var routes = Routes();
        Load[] roots = [new("a", "c", null), new("b", "c", null)];
        Customer[] customers = hasCustomer ? [new("c", "Ada")] : [];
        Stop[] stops = [new("1", "a", 7), new("2", "a", 5)];
        var outcome = await routes.EvaluateInMemoryAsync(roots, s => s.Bind(customers).BindChildren(stops));
        var execution = outcome.PhysicalExecution!;
        var expected = RelationQueryInMemoryInterpreter.Default.Execute(new(
            execution.Request.Plan, execution.Evidence!, execution.Request.RequirementGapPolicy));
        var actual = outcome.Result!;
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Diagnostics.ToArray(), actual.Diagnostics.ToArray());
        Assert.Equal(expected.RequirementGapAnalysis.Gaps.Select(g => g.Id), actual.RequirementGapAnalysis.Gaps.Select(g => g.Id));
        Assert.Equal(JsonSerializer.Serialize(expected.RequirementGapAnalysis.Decisions),
            JsonSerializer.Serialize(actual.RequirementGapAnalysis.Decisions));
        if (expected.Relation is null)
        {
            Assert.False(hasCustomer);
            Assert.Null(actual.Relation);
            return;
        }
        Assert.Equal(expected.Relation.Rows.Length, actual.Relation!.Rows.Length);
        if (hasCustomer)
            Assert.NotEmpty(actual.Relation.Rows);
        foreach (var (reference, row) in expected.Relation.Rows.Zip(actual.Relation.Rows))
        {
            Assert.Equal(reference.Value, row.Value);
            Assert.Equal(reference.Identity, row.Identity);
            Assert.Equal(reference.Root, row.Root);
            Assert.Equal(reference.InputOccurrences.ToArray(), row.InputOccurrences.ToArray());
            Assert.Equal(reference.UnresolvedGaps.ToArray(), row.UnresolvedGaps.ToArray());
            if (hasCustomer && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled)
                Assert.IsAssignableFrom<IOrdinalObservationFieldReader>(row.Value.Fields);
        }
    }

    [Fact]
    public async Task ReusedIndexMatchesReferenceWithOmittedFieldsAndPartialEvidence()
    {
        var routes = Routes();
        Load[] roots = [new("a", "c", null)];
        var outcome = await routes.EvaluateInMemoryAsync(roots,
            s => s.Bind(new[] { new Customer("c", "Ada") }).BindChildren(Array.Empty<Stop>()));
        var execution = outcome.PhysicalExecution!;
        var plan = execution.Request.Plan;
        var complete = execution.Evidence!;
        var partial = new RelationQueryRuntimeEvidence(complete.Evaluation, plan,
            RelationQueryEvidenceCompleteness.Partial, complete.Sources, [], complete.Traversals);
        var request = new RelationQueryExecutionRequest(plan, partial, execution.Request.RequirementGapPolicy);
        var reference = RelationQueryInMemoryInterpreter.Default.Execute(request);
        var actual = new RelationQueryInMemoryInterpreter { ReuseValidatedEvidence = true }.Execute(request);
        Assert.False(actual.RequirementGapAnalysis.IsConclusive);
        Assert.Equal(reference.Status, actual.Status);
        Assert.Equal(reference.Diagnostics.ToArray(), actual.Diagnostics.ToArray());
        Assert.Equal(reference.RequirementGapAnalysis.Gaps.Select(g => g.Id), actual.RequirementGapAnalysis.Gaps.Select(g => g.Id));
        Assert.Equal(reference.Relation?.Rows.Select(r => r.Value), actual.Relation?.Rows.Select(r => r.Value));
    }

    [Fact]
    public async Task DirectMappingRetainsFrozenInputsCanonicalOrderAndOneDetailedEvaluation()
    {
        var routes = Routes();
        Load[] loads = [new("z", "c", null), new("a", "c", null)];
        Customer[] customers = [new("c", "Ada")];
        Stop[] stops = [new("two", "z", 2), new("one", "z", 1), new("one", "a", 7)];
        var configured = 0;
        var mapped = await routes.MapInMemoryAsync(loads, sources =>
        {
            configured++;
            sources.WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
                .Bind(customers).BindChildren(stops);
        });
        Assert.True(mapped.UsedDirectMapping);
        Assert.True(mapped.IsSuccessful);
        loads[0] = new("replaced", "other", null);
        customers[0] = new("other", "Eve");
        stops[0] = new("different", "z", 99);
        var detailed = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(mapped.GetEvaluationAsync)));
        Assert.Equal(1, configured);
        Assert.All(detailed, item => Assert.Same(detailed[0], item));
        Assert.Equal(mapped.Evaluation, detailed[0].Evaluation.Evaluation);
        Assert.True(detailed[0].IsSuccessful);
        Assert.Equal(new[] { "a", "z" }, mapped.Rows.Select(r => r.Id));
        Assert.Equal(new[] { "one", "two" }, mapped.Rows[1].Stops.Select(r => r.Id));
        Assert.Equal(JsonSerializer.Serialize(routes.Materialize(detailed[0])), JsonSerializer.Serialize(mapped.Rows));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 65)]
    [InlineData(true, 65)]
    public async Task OrderedDtosUseInputAndNumericChildOrderOnBothPaths(bool direct, int count)
    {
        var routes = Routes(ordered: true);
        Load[] roots = [new("z", "c", null), new("empty", "c", null), new("a", "c", null)];
        var stops = Enumerable.Range(0, count).Reverse().Select(i =>
            new Stop($"s{i}", "z", i == 0 ? int.MaxValue : i == 1 ? int.MinValue : i % 3))
            .Append(new Stop("s0", "a", -1)).ToArray();
        void Configure(RelationQueryInMemorySources sources)
        {
            if (direct) sources.WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull);
            sources.Bind(new[] { new Customer("c", "Ada") }).BindChildren(stops);
        }

        var mapped = await routes.MapInInputOrderAsync(roots, Configure);
        Assert.True(mapped.IsSuccessful);
        Assert.Equal(direct, mapped.UsedDirectMapping);
        Assert.Equal(roots.Select(root => root.Id), mapped.Rows.Select(route => route.Id));
        var expected = stops.Where(stop => stop.LoadId == "z").OrderBy(stop => stop.Sequence)
            .ThenBy(stop => stop.Id, StringComparer.Ordinal).Select(stop => new Item(stop.Id, stop.Sequence));
        Assert.Equal(expected, mapped.Rows[0].Stops);
        Assert.Empty(mapped.Rows[1].Stops);
        Assert.Equal(new Item("s0", -1), Assert.Single(mapped.Rows[2].Stops));

        var inputOnly = await Routes().MapInInputOrderAsync(roots, Configure);
        var byId = stops.Where(stop => stop.LoadId == "z").Select(stop => stop.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(roots.Select(root => root.Id), inputOnly.Rows.Select(route => route.Id));
        Assert.Equal(byId, inputOnly.Rows[0].Stops.Select(stop => stop.Id));
        roots[0] = new("replaced", "c", null);
        stops[0] = new("changed", "z", 0);
        var detailed = await mapped.GetEvaluationAsync();
        Assert.Equal(mapped.Evaluation, detailed.Evaluation.Evaluation);
        var canonical = routes.Materialize(detailed);
        Assert.Equal(new[] { "a", "empty", "z" }, canonical.Select(route => route.Id));
        Assert.Equal(mapped.Rows[0].Stops, canonical[2].Stops);
    }

    [Fact]
    public async Task CompiledReadsUseFieldNamesWhenTheAdmittedLayoutHasDifferentOrdinals()
    {
        var routes = Routes();
        var load = new Load("load", "customer", null);
        RelationQueryInMemorySources? bound = null;
        var reference = await routes.MapInMemoryAsync(new[] { load }, sources =>
        {
            bound = sources;
            sources.WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
                .Bind(new[] { new Customer("customer", "Ada") }).BindChildren(new[] { new Stop("stop", "load", 4) });
        });
        Assert.True(reference.UsedDirectMapping);
        Assert.NotNull(bound);
        var shape = bound.RootShape;
        var canonical = ObservationLayout.Create(shape);
        var reordered = ObservationLayout.Create(shape, canonical.FieldIdentities.Reverse());
        var named = Observation.Create(shape, ObservationValue.FromObject(load));
        var slots = reordered.FieldIdentities.Select(name => named.Value.GetProperty(name)).ToArray();
        var alternate = Observation.Create(shape, reordered, slots.AsSpan());
        var kernel = RootedMappingKernel<Route>.For(routes.Plan)!;
        foreach (var root in new[] { alternate, named })
        {
            Assert.True(kernel.TryMap([(load.Id, root)], bound, 100, default,
                _ => throw new InvalidOperationException("Expected typed DTO construction."), out var rows));
            var row = Assert.Single(rows);
            Assert.Equal(load.Id, row.Id);
            Assert.Equal("Ada", row.Customer);
            Assert.Equal(new Item("stop", 4), Assert.Single(row.Stops));
        }
    }

    sealed class RenamedRoute
    {
        [JsonPropertyName(nameof(Route.Id))]
        public required string LoadKey { get; init; }
        public string? Customer { get; init; }
        public IReadOnlyList<Item> Stops { get; init; } = [];
    }

    sealed record CustomRoute(string Id, [property: JsonIgnore] string Customer, IReadOnlyList<Item> Stops);

    sealed class CustomReaderAttribute() : JsonConverterAttribute(typeof(JsonStringEnumConverter));

    sealed record CustomMemberRoute(string Id, [property: CustomReader] string Customer, IReadOnlyList<Item> Stops);

    [Fact]
    public void TypedConstructionChecksScalarSlotsAndPreservesJsonNamesAndOwnedCollections()
    {
        var routes = Routes();
        Assert.True(RootedMappingKernel<Route>.For(routes.Plan)!.UsesTypedConstruction);
        var assembly = ((RelationDefinition)routes.Plan.Definition).Assembly!;
        var graph = routes.Plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == assembly.Shape.GraphId).Graph;
        var shape = graph.GetShape(assembly.Shape.ShapeId);
        string[] parentNames = [nameof(Route.Customer), nameof(Route.Id)];
        string[] childNames = [nameof(Item.Sequence), nameof(Item.Id)];
        var kernel = RootedDtoProjection<RenamedRoute>.Prepare(graph, shape, nameof(Route.Stops), parentNames, childNames);
        Assert.NotNull(kernel);
        ObservationValue[] parent = [ObservationValue.FromString("Ada"), ObservationValue.FromString("L")];
        ObservationValue[] child = [ObservationValue.FromInt64(2), ObservationValue.FromString("S")];
        Assert.True(kernel.AcceptParent(parent));
        Assert.True(kernel.AcceptChild(child));
        Assert.False(kernel.AcceptParent([ObservationValue.Null, parent[1]]));
        Assert.False(kernel.AcceptParent([ObservationValue.Undefined, parent[1]]));
        Assert.True(kernel.AcceptChild([ObservationValue.FromInt64(int.MinValue), child[1]]));
        Assert.True(kernel.AcceptChild([ObservationValue.FromInt64(int.MaxValue), child[1]]));
        Assert.False(kernel.AcceptChild([ObservationValue.FromInt64((long)int.MinValue - 1), child[1]]));
        Assert.False(kernel.AcceptChild([ObservationValue.FromInt64((long)int.MaxValue + 1), child[1]]));
        Assert.False(kernel.AcceptChild([ObservationValue.FromInt64(long.MaxValue), child[1]]));
        Assert.False(kernel.AcceptChild([ObservationValue.FromString("2"), child[1]]));
        Assert.False(kernel.AcceptChild([child[0], ObservationValue.FromString("\uD800")]));
        Assert.True(kernel.AcceptChild([child[0], ObservationValue.FromString("🚚")]));
        var first = kernel.Construct(parent, [child]);
        Assert.Equal("L", first.LoadKey);
        Assert.Equal([new Item("S", 2)], first.Stops);
        Assert.NotSame(first.Stops, kernel.Construct(parent, [child]).Stops);
        Assert.Null(RootedDtoProjection<CustomMemberRoute>.Prepare(graph, shape, nameof(Route.Stops), parentNames, childNames));
        Assert.Null(RootedDtoProjection<CustomRoute>.Prepare(graph, shape, nameof(Route.Stops), parentNames, childNames));
        Assert.Null(RootedDtoProjection<Route>.Prepare(graph, shape with { Constraints = [new RequiredConstraint()] },
            nameof(Route.Stops), parentNames, childNames));
    }

    [Fact]
    public async Task DirectMappingPreservesFailureBudgetsCancellationAndCustomPolicyCalls()
    {
        var routes = Routes();
        Customer[] customers = [new("c", "Ada")];
        Stop[] stops = [new("1", "a", 1)];
        Load[] roots = [new("a", "missing", null)];
        var calls = 0;
        var custom = new RelationRequirementGapPolicy(new("tests/custom-rooted"),
            RelationRequirementGapPolicySource.Explicit, (gap, impact) =>
            {
                calls++;
                return RelationRequirementGapPolicy.OptionalNull.Decide(gap, impact);
            });
        foreach (var policy in new[] { RelationRequirementGapPolicy.OptionalNull, custom })
        {
            var mapped = await routes.MapInMemoryAsync(roots, s =>
                s.WithRequirementGapPolicy(policy).Bind(customers).BindChildren(stops));
            Assert.False(mapped.UsedDirectMapping);
            Assert.False(mapped.IsSuccessful);
            Assert.Empty(mapped.Rows);
            var count = calls;
            var detailed = await mapped.GetEvaluationAsync();
            Assert.Same(detailed, await mapped.GetEvaluationAsync());
            Assert.Contains(detailed.Result!.RequirementGapAnalysis.Gaps, g => g.Occurrence?.ObservationIdentity == "a");
            Assert.Equal(count, calls);
        }
        Assert.True(calls > 0);
        roots[0] = new("a", "c", null);
        void Configure(RelationQueryInMemorySources s) =>
            s.WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull).Bind(customers).BindChildren(stops);
        var bounded = await routes.MapInMemoryAsync(roots, Configure, maximumRows: 1);
        var reference = await routes.EvaluateInMemoryAsync(roots, Configure, maximumRows: 1);
        Assert.False(bounded.UsedDirectMapping);
        Assert.Equal(reference.Status, (await bounded.GetEvaluationAsync()).Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            routes.MapInMemoryAsync(roots, Configure, cancellationToken: new CancellationToken(true)).AsTask());
    }

    [Fact]
    public async Task ConcurrentSnapshotsShareOnlyPlanning()
    {
        var routes = Routes();
        Load[] roots = [new("a", "c", null)];
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => Task.Run(async () =>
        {
            Customer[] customers = [new("c", $"Customer {index}")];
            Stop[] stops = [new("1", "a", index)];
            var policy = new RelationRequirementGapPolicy(new($"test/snapshot-{index}"),
                RelationRequirementGapPolicySource.Explicit, RelationRequirementGapPolicy.Conventional.Decide);
            var outcome = await routes.EvaluateInMemoryAsync(roots, sources =>
                sources.WithRequirementGapPolicy(policy).Bind(customers).BindChildren(stops));
            Assert.Same(policy, outcome.PhysicalExecution!.Request.RequirementGapPolicy);
            var row = Assert.Single(routes.Materialize(outcome));
            Assert.Equal($"Customer {index}", row.Customer);
            Assert.Equal(index, Assert.Single(row.Stops).Sequence);
            return outcome;
        })));
        Assert.All(outcomes, outcome => Assert.Same(outcomes[0].PhysicalPlanning, outcome.PhysicalPlanning));
    }

    [Fact]
    public async Task CachedDefaultsRetainValidationAndAllowLateExplicitBindings()
    {
        var author = RelationQuery.Expression();
        var routes = Routes(author);
        Load[] roots = [new("a", "c", null)];
        Customer[] customers = [new("c", "Ada")];
        Stop[] stops = [new("1", "a", 1)];
        var first = await routes.EvaluateInMemoryAsync(roots, s => s.Bind(customers).BindChildren(stops));
        var again = await routes.EvaluateInMemoryAsync(roots, s => s.BindChildren(stops).Bind(customers));
        Assert.Same(first.PhysicalPlanning, again.PhysicalPlanning);
        await Assert.ThrowsAsync<ArgumentException>(() => routes.EvaluateInMemoryAsync(roots,
            s => s.Bind(customers).BindChildren(stops.Concat(stops))).AsTask());

        var early = await routes.EvaluateInMemoryAsync(roots, s => s
            .Root(author.Clr.Shape<Load>(), row => row.Id).BindChildren(stops).Bind(customers));
        var late = await routes.EvaluateInMemoryAsync(roots, s => s
            .BindChildren(stops).Root(author.Clr.Shape<Load>(), row => row.Id).Bind(customers));
        Assert.Equal(early.Placement!.Fingerprint, late.Placement!.Fingerprint);
        Assert.True(early.IsSuccessful);
        Assert.True(late.IsSuccessful);
        Assert.Equal(1, Assert.Single(Assert.Single(routes.Materialize(late)).Stops).Sequence);
    }

    [Fact]
    public async Task RowLimitsAndIdentityConventionsSelectFreshPlans()
    {
        var author = RelationQuery.Expression();
        var routes = Routes(author);
        Load[] roots = [new("a", "c", null)];
        Customer[] customers = [new("c", "Ada")];
        Stop[] stops = [new("1", "a", 1)];
        var first = await routes.EvaluateInMemoryAsync(roots, s => s.Bind(customers).BindChildren(stops));
        var limited = await routes.EvaluateInMemoryAsync(roots, s => s.Bind(customers).BindChildren(stops), 8);
        Assert.NotSame(first.PhysicalPlanning, limited.PhysicalPlanning);
        Assert.Equal(8, limited.PhysicalPlanning!.Plan!.Policy.MaximumLocalRows);
        var global = await routes.EvaluateInMemoryAsync(roots, s => s.Bind(customers).Bind(stops), 8);
        Assert.NotEqual(limited.Placement!.Fingerprint, global.Placement!.Fingerprint);
        var explicitRoot = await routes.EvaluateInMemoryAsync(roots, s => s
            .Root(author.Clr.Shape<Load>(), row => row.CustomerId)
            .Bind(customers).Bind(stops), 8);
        Assert.NotEqual(global.Placement.Fingerprint, explicitRoot.Placement!.Fingerprint);
        Assert.Equal("c", Assert.Single(Assert.Single(explicitRoot.PhysicalExecution!.Evidence!.Sources)
            .Occurrences).ObservationIdentity);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task MappingRejectsDuplicateChildEvenOutsideTheRootBatch(int distinctCount)
    {
        var stops = Enumerable.Range(0, distinctCount).Select(i => new Stop($"s{i}", "other", i))
            .Append(new Stop("s0", "other", -1));
        await Assert.ThrowsAsync<ArgumentException>(() => Routes().MapInMemoryAsync(Array.Empty<Load>(),
            sources => sources.BindChildren(stops)).AsTask());
    }

    [Fact]
    public async Task IndexedChildrenRetainCanonicalEvidenceIdentitiesAndAdmissionOrder()
    {
        var routes = Routes(ordered: true);
        Load[] roots = [new("a", "c", null), new("a:", "c", null)];
        Stop[] stops = [new(":x", "a", 4), new("x", "a:", 1), new("x", "a", 2)];
        RelationQueryInMemorySources? bound = null;
        var enumerations = 0;
        IEnumerable<Stop> ReadStops()
        {
            enumerations++;
            foreach (var stop in stops) yield return stop;
        }

        var mapped = await routes.MapInInputOrderAsync(roots, sources =>
        {
            bound = sources;
            sources.WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull)
                .Bind(new[] { new Customer("c", "Ada") }).BindChildren(ReadStops());
        });
        Assert.True(mapped.UsedDirectMapping);
        Assert.Equal(new[] { new Item("x", 2), new Item(":x", 4) }, mapped.Rows[0].Stops);
        Assert.Equal(new Item("x", 1), Assert.Single(mapped.Rows[1].Stops));
        stops[0] = new("changed", "other", 99);
        var inverse = routes.Plan.InputContract.Traversals.Single(t => t.Input.Direction == RelationshipTraversalDirection.Inverse);
        Assert.Equal(new[] { "1:a:x", "2:a:x", "1:ax" }, bound!.Snapshot(inverse.Input.Id).Select(row => row.Id));
        var detailed = routes.Materialize(await mapped.GetEvaluationAsync());
        Assert.Equal(mapped.Rows[0].Stops, detailed[0].Stops);
        Assert.Equal(new Item("x", 1), Assert.Single(detailed[1].Stops));
        Assert.Equal(1, enumerations);
    }

    [Fact]
    public async Task DuplicateChildWithinOwnerIsRejected()
    {
        var routes = Routes();
        Stop[] duplicate = [new("1", "a", 1), new("1", "a", 2)];
        await Assert.ThrowsAsync<ArgumentException>(() => routes.EvaluateInMemoryAsync(Array.Empty<Load>(),
            sources => sources.BindChildren(duplicate)).AsTask());
    }

    [Fact]
    public async Task InverseLookupHonorsLimitsCancellationAndGlobalIds()
    {
        var routes = Routes();
        Load[] roots = [new("a", "c", null)];
        Customer[] customers = [new("c", "Ada")];
        Stop[] stops = [new("1", "a", 1), new("2", "a", 2)];
        var outcome = await routes.EvaluateInMemoryAsync(roots, s => s.Bind(customers).Bind(stops));
        Assert.Equal(2, Assert.Single(routes.Materialize(outcome)).Stops.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => routes.EvaluateInMemoryAsync(roots,
            s => s.Bind(customers).BindChildren(stops), maximumRows: 1).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => routes.EvaluateInMemoryAsync(roots,
            s => s.Bind(customers).BindChildren(stops), cancellationToken: new(canceled: true)).AsTask());
        var empty = await routes.EvaluateInMemoryAsync(Array.Empty<Load>(), s => s.Bind(customers).BindChildren(stops));
        Assert.Empty(routes.Materialize(empty));
    }
}
