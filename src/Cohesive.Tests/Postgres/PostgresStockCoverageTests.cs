using Cohesive.Authoring;
using Cohesive.Model;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresStockCoverageTests
{
    sealed record Line(int Id, int Ticket, int Location, int Sku, decimal Quantity);
    sealed record Stock(int Location, int Sku, int Units);
    sealed record Ticket(int Id, decimal Units, bool Covered);

    sealed record Note(int Location, int Sku, string? Label);
    sealed record Label(int Id, string? Value);

    sealed class RequiredColumns : IClrShapeMetadataProvider
    {
        public ClrShapeMetadata GetMetadata(ClrShapeMetadataContext context) =>
            context.Property?.Name is nameof(Note.Label) or nameof(Label.Value)
                ? new() { Presence = FieldPresence.Required, Nullability = FieldNullability.Nullable }
                : ClrShapeMetadata.Empty;
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task MissingRowAndMatchedNullPayloadAreDistinct()
    {
        var clr = new ClrAuthoringContext(new("checks", "1", [new RequiredColumns()]));
        var q = RelationQuery.Expression(clr);
        var query = q.Source<Line>().LeftJoin(q.Source<Note>(), (l, n) => l.Location == n.Location && l.Sku == n.Sku)
            .Select((l, n) => new Label(l.Id, n == null ? "absent" : n.Label))
            .BuildArrayQuery(new("labels"), new("Labels"));
        Note[] notes = [new(7, 1, null)];
        Label[] expected = [new(1, null), new(2, null), new(3, "absent")];
        var memory = query.EvaluateInMemory(default, s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id)
            .BindRows(clr.Shape<Note>(), notes, n => new { n.Location, n.Sku }), 20);
        Assert.Equal(expected, memory.OrderBy(l => l.Id));
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "nullable_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.lines(id int primary key, location int not null, sku int not null);
            CREATE TABLE {schema}.notes(location int, sku int, label text, primary key(location,sku));
            INSERT INTO {schema}.lines VALUES (1,7,1),(2,7,1),(3,7,2);
            INSERT INTO {schema}.notes VALUES (7,1,NULL);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var mappings = PostgresPersistenceBindings.Define(new("test"), t =>
            {
                t.ReadTable(clr.Shape<Line>(), "lines", m => m.Identity(l => l.Id), schema);
                t.ReadTable(clr.Shape<Note>(), "notes", m => m.Identity(n => new { n.Location, n.Sku }), schema);
            });
            var rows = await mappings.Bind(db, "test").Query(query, 20, 1024).ReadAsync();
            Assert.Equal(expected, rows.OrderBy(l => l.Id));
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void RejectsMalformedKeysAndDuplicateTuples()
    {
        var clr = new ClrAuthoringContext();
        var shape = clr.Shape<Note>();
        Assert.Throws<ArgumentException>(() => shape.KeyFields(n => new { n.Location, n.Label }));
        Assert.Throws<ArgumentException>(() => shape.KeyFields(n => new { n.Sku, Again = n.Sku }));
        Assert.Throws<ArgumentException>(() => shape.KeyFields(n => new { n.Location, Sku = n.Sku + 1 }));
        var query = Coverage();
        Assert.Throws<ArgumentException>(() => query.EvaluateInMemory(default, s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id)
            .BindRows(clr.Shape<Stock>(), new[] { Stocks[0], Stocks[0] with { Units = 99 } }, x => new { x.Location, x.Sku }), 20));
    }

    static readonly Line[] Lines = [new(1, 6, 7, 1, 2), new(2, 6, 7, 1, 3), new(3, 6, 7, 2, 1)];
    static readonly Stock[] Stocks = [new(7, 1, 4), new(8, 1, 100), new(8, 2, 100)];

    static RelationQuery<Cohesive.Prelude.Unit, Ticket[]> Coverage()
    {
        var q = RelationQuery.Expression();
        var lines = q.Source<Line>();
        var demand = lines.GroupBy(l => new { l.Ticket, l.Location, l.Sku })
            .Select(g => new { g.Key.Ticket, g.Key.Location, g.Key.Sku, Required = g.Sum(l => l.Quantity) });
        var checkedDemand = demand.LeftJoin(q.Source<Stock>(), (d, s) => d.Location == s.Location && d.Sku == s.Sku)
            .Select((d, s) => new { d.Ticket, d.Location, d.Sku, d.Required, Available = s == null ? 0 : s.Units });
        // Sum original quantities once and apply the coverage decision to every line of that SKU.
        return checkedDemand.Join(lines, (d, l) => d.Ticket == l.Ticket && d.Location == l.Location && d.Sku == l.Sku)
            .Select((d, l) => new { l.Ticket, l.Quantity, Covered = d.Required <= d.Available })
            .GroupBy(l => l.Ticket)
            .Select(g => new Ticket(g.Key, g.Sum(l => l.Quantity), g.All(l => l.Covered)))
            .Where(t => t.Units == t.Id)
            .BuildArrayQuery(new("tickets"), new("Tickets"));
    }

    [Fact]
    public void GroupedCoverageInMemory()
    {
        var query = Coverage();
        foreach (var (stock, covered) in Scenarios())
            Assert.Equal([new Ticket(6, 6, covered)], query.EvaluateInMemory(default, rows => rows
                .BindRows(new ClrAuthoringContext().Shape<Line>(), Lines.Append(new Line(4, 9, 7, 1, 1)), l => l.Id)
                .BindRows(new ClrAuthoringContext().Shape<Stock>(), stock, s => new { s.Location, s.Sku }), 20));
    }

    static IEnumerable<(Stock[] Stock, bool Covered)> Scenarios()
    {
        yield return (Stocks, false);
        yield return ([Stocks[0] with { Units = 5 }, .. Stocks.Skip(1)], false);
        yield return ([Stocks[0] with { Units = 5 }, .. Stocks.Skip(1), new(7, 2, 1)], true);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task GroupedCoverageInPostgres()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "coverage_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.line(id int primary key CHECK(id >= 0), ticket int not null, location int not null, sku int not null, quantity numeric(9,0) not null);
            CREATE TABLE {schema}.stock(site int not null, sku int not null, units integer not null, primary key(site,sku));
            INSERT INTO {schema}.line VALUES (1,6,7,1,2),(2,6,7,1,3),(3,6,7,2,1),(4,9,7,1,1);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var number = new PostgresRelationQueryColumnOptions(numericDomain: new(9,0,"numeric(9,0)","writer DDL"));
            var quantity = new PostgresRelationQueryColumnOptions(numericDomain: number.NumericDomain,
                decimalAggregates: new(PostgresRelationQueryDecimalAggregateGuarantee.SumIntermediateRange,
                    "at most 2^31 rows of nine digits", "line key and quantity"));
            var mappings = PostgresPersistenceBindings.Define(new("test"), db =>
            {
                db.ReadTable<Line>("line", t => t.Identity(x => x.Id).Column(x => x.Quantity, quantity), schema);
                db.ReadTable<Stock>("stock", t => t.Identity(x => new { x.Location, x.Sku }).Column(x => x.Location, column: "site"), schema);
            });
            var reader = mappings.Bind(db,"test").Query(Coverage(), 20, 1024);
            string[] updates = [$"INSERT INTO {schema}.stock VALUES(7,1,4),(8,1,100),(8,2,100)",
                $"UPDATE {schema}.stock SET units=5 WHERE site=7 AND sku=1", $"INSERT INTO {schema}.stock VALUES(7,2,1)"];
            foreach (var (update, scenario) in updates.Zip(Scenarios()))
            {
                await using var command = db.CreateCommand(update);
                await command.ExecuteNonQueryAsync();
                Assert.Equal([new Ticket(6,6,scenario.Covered)], await reader.ReadAsync());
            }
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
