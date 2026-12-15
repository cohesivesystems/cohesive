using Cohesive.Adapters.Sql;
using Cohesive.Adapters.Postgres;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Cohesive.Relations.Physical;
using Cohesive.Relations.Realization;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresRankedCandidateTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void OnlyDirectCandidateOutputsUseCorrelatedEligibility(bool projectConstant, bool correlated)
    {
        var statement = Compile("public", projectConstant);
        Assert.Equal(correlated, statement.Text.Contains("ranked_candidate", StringComparison.Ordinal));
        Assert.Contains("LIMIT", statement.Text);
        // The terminal projection now shares the page order. Only the
        // general eligibility path also orders the candidate input.
        Assert.Equal(correlated ? 1 : 2, statement.Text.Split("ORDER BY").Length - 1);
        Assert.True(statement.Text.LastIndexOf("ORDER BY", StringComparison.Ordinal)
            < statement.Text.LastIndexOf("LIMIT", StringComparison.Ordinal));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task MissingStockAndCombinedLineDemandAreTestedBeforeTakingThePage()
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(
            Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        const string schema = "ranked_candidate_test";
        await using var setup = connection.CreateCommand();
        setup.CommandText = $"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.pick_orders(id text PRIMARY KEY, location text, priority int, warehouse_status text, held boolean);
            CREATE TABLE {schema}.replay_lines(id text PRIMARY KEY, order_id text, sku text, quantity numeric);
            CREATE TABLE {schema}.replay_stock(id text PRIMARY KEY, location text, sku text, units numeric);
            INSERT INTO {schema}.pick_orders SELECT i::text, 'L00', i, 'Packed', false FROM generate_series(1,55) i;
            INSERT INTO {schema}.replay_lines SELECT i::text, i::text, 'a', 2 FROM generate_series(1,54) i;
            INSERT INTO {schema}.replay_lines VALUES ('extra','54','a',2), ('missing','53','absent',1);
            INSERT INTO {schema}.replay_stock VALUES ('s','L00','a',3);
            """;
        await setup.ExecuteNonQueryAsync();
        foreach (var projectConstant in new[] { false, true })
        {
            var statement = Compile(schema, projectConstant);
            await using var command = connection.CreateCommand();
            command.CommandText = statement.Text;
            foreach (var parameter in statement.Parameters)
                command.Parameters.AddWithValue(parameter.Value!);
            await using var reader = await command.ExecuteReaderAsync();
            var priorities = new List<int>();
            while (await reader.ReadAsync())
                priorities.Add(reader.GetInt32(reader.GetOrdinal("Priority")));
            Assert.Equal(Enumerable.Range(3, 50).Reverse(), priorities);
        }
    }

    static SqlStatement Compile(string schema, bool projectConstant)
    {
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var orders = q.Source<WarehouseOrder>();
        var lines = q.Source<ReservationLine>();
        var stocks = q.Source<LocationStock>();
        var candidates = orders.Where(o => o.Location == location.Value && o.Status == "Packed" && !o.Held);
        var joined = candidates.Join(lines, (o, r) => o.Id == r.OrderId)
            .Select((o, r) => new Line(o.Id, o.Priority, o.Location, r.Sku, r.Quantity));
        var demand = q.Aggregate<ProjectQueryNode, Demand>(joined.Node, g => g
            .Group(d => d.OrderId, (Line r) => r.OrderId, joined.Binding)
            .Group(d => d.Priority, (Line r) => r.Priority, joined.Binding)
            .Group(d => d.Location, (Line r) => r.Location, joined.Binding)
            .Group(d => d.Sku, (Line r) => r.Sku, joined.Binding)
            .Value(d => d.Required, AggregateOperator.Sum, (Line r) => r.Quantity, joined.Binding));
        var checkedDemand = demand.LeftJoin(stocks, (d, s) => d.Location == s.Location && d.Sku == s.Sku && d.Required <= s.Units)
            .Select((d, s) => new Checked(d.OrderId, d.Priority, s.Id));
        var totals = q.Aggregate<ProjectQueryNode, Totals>(checkedDemand.Node, g => g
            .Group(t => t.OrderId, (Checked d) => d.OrderId, checkedDemand.Binding)
            .Group(t => t.Priority, (Checked d) => d.Priority, checkedDemand.Binding)
            .Count(t => t.Groups)
            .Count(t => t.Covered, (Checked d) => d.Match, checkedDemand.Binding));
        var eligible = totals.Where(t => t.Covered == t.Groups).Select(projectConstant
            ? (System.Linq.Expressions.Expression<Func<Totals, Pick>>)(t => new Pick(t.OrderId, t.Priority, 1))
            : t => new Pick(t.OrderId, t.Priority, t.Priority));
        var ordered = q.Structural.Order(eligible.Node, [
            new(eligible.Binding.Structural.Field(nameof(Pick.Priority)), QuerySortDirection.Descending),
            new(eligible.Binding.Structural.Field(nameof(Pick.OrderId)))]);
        var query = q.Structural.BuildQuery(new("warehouse/pick-list"), new("PickList"),
            [q.Structural.Aggregation(q.Page(ordered, new OffsetPageDefinition(50)))]);
        var compiled = RelationQueryStaticCompiler.Compile(new(query.CreateDocument(), q.ShapeDocuments));
        var plan = compiled.Plan ?? throw new InvalidOperationException(string.Join("\n", compiled.Diagnostics));
        var native = RelationQueryRealizationCompiler.Compile(plan, PostgresRelationQueryTargetProfile.Default,
            PostgresRelationQueryTargetProfile.Policy, RelationQueryResultObservability.NotRequested);
        var placement = RelationQueryPlacement.For(plan);
        var source = placement.Source("warehouse", PostgresRelationQuerySourceTargetProfile.Default, new("orders"));
        var o = placement.PlaceSource(source, q.Clr.Shape<WarehouseOrder>()).Identity(o => o.Id).FieldsBySemanticPath();
        var r = placement.PlaceSource(source, q.Clr.Shape<ReservationLine>()).Identity(r => r.Id).FieldsBySemanticPath();
        var s = placement.PlaceSource(source, q.Clr.Shape<LocationStock>()).Identity(s => s.Id).FieldsBySemanticPath();
        var placed = placement.Build().RequireValue();
        var text = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));
        var key = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal, PostgresRelationQueryTextOrderingSemantics.Ordinal,
                new("pick_ascii_id", "frozen ASCII order identities")), ordering: PostgresRelationQueryOrderingCapability.Exact | PostgresRelationQueryOrderingCapability.StableUnique);
        var number = new PostgresRelationQueryColumnOptions(numericDomain: new(28, 0, "pick_units", "int32 source units"),
            decimalAggregates: new(PostgresRelationQueryDecimalAggregateGuarantee.SumIntermediateRange,
                "positive int32 lines in bounded snapshots", "pick-list replay"));
        var storage = PostgresRelationQueryBinding.For(placed, explicitAuthority: "warehouse/replay").Database(new("orders"))
            .Table(placed.GetInput(o), "pick_orders", t => t.Schema(schema).ColumnsExplicitly()
                .Identity(o => o.Id, "id", key).Column(o => o.Id, "id", key)
                .Column(o => o.Priority, "priority", new(ordering: PostgresRelationQueryOrderingCapability.Exact))
                .Column(o => o.Location, "location", text).Column(o => o.Status, "warehouse_status", text).Column(o => o.Held, "held"))
            .Table(placed.GetInput(r), "replay_lines", t => t.Schema(schema).ColumnsExplicitly()
                .Identity(r => r.Id, "id", text).Column(r => r.OrderId, "order_id", text)
                .Column(r => r.Sku, "sku", text).Column(r => r.Quantity, "quantity", number))
            .Table(placed.GetInput(s), "replay_stock", t => t.Schema(schema).ColumnsExplicitly()
                .Identity(s => s.Id, "id", text).Column(s => s.Id, "id", text).Column(s => s.Location, "location", text)
                .Column(s => s.Sku, "sku", text).Column(s => s.Units, "units", number))
            .Build().RequireValue();
        var result = new PostgresRelationQueryCompiler().Compile(new RelationQueryBoundRealizationRequest(plan, native, placed.Placement), storage);
        if (!result.IsSuccessful) throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        return result.Artifacts.Single().Bind(new Dictionary<QueryParameterId, ObservationValue>
        {
            [location.Id] = ObservationValue.FromString("L00")
        });
    }

    record WarehouseOrder(string Id, string Location, int Priority, string Status, bool Held);
    record ReservationLine(string Id, string OrderId, string Sku, decimal Quantity);
    record LocationStock(string Id, string Location, string Sku, decimal Units);
    record Line(string OrderId, int Priority, string Location, string Sku, decimal Quantity);
    record Demand(string OrderId, int Priority, string Location, string Sku, decimal Required);
    record Checked(string OrderId, int Priority, string? Match);
    record Totals(string OrderId, int Priority, long Groups, long Covered);
    record Pick(string OrderId, int Priority, int Extra);
}
