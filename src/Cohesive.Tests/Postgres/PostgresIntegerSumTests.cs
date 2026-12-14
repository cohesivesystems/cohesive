using Cohesive.Adapters.Postgres;
using Cohesive.Authoring;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresIntegerSumTests
{
    sealed record Line(int Id, int Ticket, int Sku, int Quantity, int Expected);
    sealed record Stock(int Sku, int Units);
    sealed record Ready(int Ticket);
    sealed record Amount(int Ticket, long Total);
    sealed record Narrow(int Ticket, int Total);
    sealed record Balance(int Id, int Ticket, long Value);

    static readonly Line[] Lines =
    [
        new(1, 10, 1, 2, 6), new(2, 10, 1, 3, 6), new(3, 10, 2, 1, 6),
        new(4, 20, 1, 4, 6), new(5, 20, 1, 2, 6), // sum exceeds stock
        new(6, 30, 2, 1, 2), // covered, wrong total
        new(7, 40, 3, 1, 1), // missing stock
        new(8, 50, 1, int.MaxValue, 1), new(9, 50, 1, 1, 1)
    ];
    static readonly Stock[] Stocks = [new(1, 5), new(2, 1)];

    static RelationQuery<Unit, Ready[]> Eligible()
    {
        var q = RelationQuery.Expression();
        return q.Source<Line>()
            .GroupBy(l => new { l.Ticket, l.Sku, l.Expected })
            .Select(g => new { g.Key.Ticket, g.Key.Sku, g.Key.Expected, Required = g.Sum(l => (long)l.Quantity) })
            .LeftJoin(q.Source<Stock>(), (d, s) => d.Sku == s.Sku)
            .Select((d, s) => new { d.Ticket, d.Expected, d.Required, Available = s == null ? 0 : s.Units })
            .GroupBy(d => new { d.Ticket, d.Expected })
            .Where(g => g.Sum(d => d.Required) == g.Key.Expected && g.All(d => d.Required <= d.Available))
            .Select(g => new Ready(g.Key.Ticket))
            .BuildArrayQuery(new("eligible"), new("Eligible"));
    }

    static RelationQuery<Unit, Ready[]> ExplicitCoverage()
    {
        var q = RelationQuery.Expression();
        return q.Source<Line>()
            .GroupBy(l => new { l.Ticket, l.Sku, l.Expected })
            .Select(g => new { g.Key.Ticket, g.Key.Sku, g.Key.Expected, Required = g.Sum(l => (long)l.Quantity) })
            .LeftJoin(q.Source<Stock>(), (d, s) => d.Sku == s.Sku)
            .Select((d, s) => new { d.Ticket, d.Expected, d.Required,
                Covered = d.Required <= (s == null ? 0L : (long)s.Units) })
            .GroupBy(d => new { d.Ticket, d.Expected })
            .Where(g => g.Sum(d => d.Required) == g.Key.Expected && g.All(d => d.Covered))
            .Select(g => new Ready(g.Key.Ticket))
            .BuildArrayQuery(new("coverage"), new("Coverage"));
    }

    static RelationQuery<Unit, Amount[]> StockedTickets()
    {
        var q = RelationQuery.Expression();
        return q.Source<Line>()
            .GroupBy(l => new { l.Ticket, l.Sku })
            .Select(g => new { g.Key.Ticket, g.Key.Sku, Required = g.Sum(l => (long)l.Quantity) })
            .LeftJoin(q.Source<Stock>(), (d, s) => d.Sku == s.Sku)
            .Select((d, s) => new { d.Ticket, d.Required, Covered = d.Required <= (s == null ? 0L : (long)s.Units) })
            .GroupBy(d => d.Ticket)
            .Where(g => g.All(d => d.Covered))
            .Select(g => new Amount(g.Key, g.Sum(d => d.Required)))
            .BuildArrayQuery(new("stocked"), new("Stocked"));
    }

    static RelationQuery<Unit, Amount[]> Widened() => RelationQuery.Expression().Source<Stock>()
        .Select(s => new Amount(s.Sku, checked((long)s.Units)))
        .BuildArrayQuery(new("wide"), new("Wide"));

    static RelationQuery<Unit, Amount[]> Totals() => RelationQuery.Expression().Source<Line>()
        .GroupBy(l => new { l.Ticket, l.Sku })
        .Select(g => new { g.Key.Ticket, g.Key.Sku, Units = g.Sum(l => (long)l.Quantity) })
        .GroupBy(l => l.Ticket)
        .Select(g => new Amount(g.Key, g.Sum(l => l.Units)))
        .BuildArrayQuery(new("totals"), new("Totals"));

    static RelationQuery<Unit, Narrow[]> NarrowTotals() => RelationQuery.Expression().Source<Line>()
        .GroupBy(l => l.Ticket).Select(g => new Narrow(g.Key, g.Sum(l => l.Quantity)))
        .BuildArrayQuery(new("narrow"), new("Narrow"));

    static RelationQuery<Unit, Amount[]> Balances() => RelationQuery.Expression().Source<Balance>()
        .GroupBy(l => l.Ticket).Select(g => new Amount(g.Key, g.Sum(l => l.Value)))
        .BuildArrayQuery(new("balances"), new("Balances"));

    static readonly Amount[] Expected = [new(10, 6), new(20, 6), new(30, 1), new(40, 1), new(50, 2147483648L)];

    [Fact]
    public void WidenAndRegroupInMemory()
    {
        var clr = new ClrAuthoringContext();
        Assert.Equal(Expected, Totals().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id), 20).OrderBy(t => t.Ticket));
        Assert.Equal([new Amount(1, int.MinValue), new Amount(2, int.MaxValue)], Widened().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Stock>(), new Stock[] { new(1, int.MinValue), new(2, int.MaxValue) }, b => b.Sku), 20)
            .OrderBy(t => t.Ticket));
        Assert.Equal([new Amount(10, 6), new Amount(30, 1)], StockedTickets().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id).BindRows(clr.Shape<Stock>(), Stocks, b => b.Sku), 20)
            .OrderBy(t => t.Ticket));
        Assert.Equal([new Ready(10)], ExplicitCoverage().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id).BindRows(clr.Shape<Stock>(), Stocks, b => b.Sku), 20));
        Assert.Equal([new Ready(10)], Eligible().EvaluateInMemory(default, s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id)
            .BindRows(clr.Shape<Stock>(), Stocks, stock => stock.Sku), 20));
    }

    [Fact]
    public void IntegerBoundsInMemory()
    {
        var clr = new ClrAuthoringContext();
        var narrow = Assert.Throws<InvalidOperationException>(() => NarrowTotals().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Line>(), Lines, l => l.Id), 20));
        Assert.Contains("Int32", narrow.Message);
        Balance[] values = [new(1, 1, long.MaxValue), new(2, 1, 1), new(3, 1, -1)];
        Assert.Equal([new Amount(1, long.MaxValue)], Balances().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Balance>(), values, b => b.Id), 20));
        var wide = Assert.Throws<InvalidOperationException>(() => Balances().EvaluateInMemory(default,
            s => s.BindRows(clr.Shape<Balance>(), values[..2], b => b.Id), 20));
        Assert.Contains("Int64", wide.Message);
    }

    [Fact]
    public void IntermediateOverflowCannotCancelAcrossGroups()
    {
        var query = RelationQuery.Expression().Source<Balance>()
            .GroupBy(b => b.Ticket).Select(g => new { g.Key, Total = g.Sum(b => b.Value) })
            .GroupBy(b => b.Key > 0).Select(g => new { g.Key, Total = g.Sum(b => b.Total) })
            .BuildArrayQuery(new("rollup"), new("Rollup"));
        Balance[] values = [new(1, 1, long.MinValue), new(2, 1, -1), new(3, 2, 1)];
        var failure = Assert.Throws<InvalidOperationException>(() => query.EvaluateInMemory(default,
            s => s.BindRows(new ClrAuthoringContext().Shape<Balance>(), values, b => b.Id), 20));
        Assert.Contains("Int64", failure.Message);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task WidenRegroupAndCheckBoundsInPostgres()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "sums_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.lines(id int primary key, ticket int not null, sku int not null, quantity int not null, expected int not null);
            CREATE TABLE {schema}.stock(sku int primary key, units int not null);
            CREATE TABLE {schema}.balances(id int primary key, ticket int not null, value bigint not null);
            INSERT INTO {schema}.lines VALUES (1,10,1,2,6),(2,10,1,3,6),(3,10,2,1,6),(4,20,1,4,6),(5,20,1,2,6),
                (6,30,2,1,2),(7,40,3,1,1),(8,50,1,2147483647,1),(9,50,1,1,1);
            INSERT INTO {schema}.stock VALUES (1,5),(2,1);
            INSERT INTO {schema}.balances VALUES (1,1,9223372036854775807),(2,1,1),(3,1,-1);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var bindings = PostgresPersistenceBindings.Define(new("test"), t =>
            {
                t.ReadTable<Line>("lines", m => m.Identity(l => l.Id), schema);
                t.ReadTable<Stock>("stock", m => m.Identity(s => s.Sku), schema);
                t.ReadTable<Balance>("balances", m => m.Identity(b => b.Id), schema);
            }).Bind(db, "test");
            Assert.Equal(Expected, (await bindings.Query(Totals(), 20, 1024).ReadAsync()).OrderBy(t => t.Ticket));
            Assert.Equal([new Ready(10)], await bindings.Query(Eligible(), 20, 1024).ReadAsync());
            Assert.Equal([new Ready(10)], await bindings.Query(ExplicitCoverage(), 20, 1024).ReadAsync());
            Assert.Equal([new Amount(10, 6), new Amount(30, 1)],
                (await bindings.Query(StockedTickets(), 20, 1024).ReadAsync()).OrderBy(t => t.Ticket));
            await using var bounds = db.CreateCommand($"UPDATE {schema}.stock SET units=CASE WHEN sku=1 THEN -2147483648 ELSE 2147483647 END");
            await bounds.ExecuteNonQueryAsync();
            Assert.Equal([new Amount(1, int.MinValue), new Amount(2, int.MaxValue)],
                (await bindings.Query(Widened(), 20, 1024).ReadAsync()).OrderBy(t => t.Ticket));
            var balances = bindings.Query(Balances(), 20, 1024);
            Assert.Equal([new Amount(1, long.MaxValue)], await balances.ReadAsync());
            await using var remove = db.CreateCommand($"DELETE FROM {schema}.balances WHERE id=3");
            await remove.ExecuteNonQueryAsync();
            var wide = await Assert.ThrowsAsync<PostgresException>(async () => await balances.ReadAsync());
            Assert.Equal(PostgresErrorCodes.NumericValueOutOfRange, wide.SqlState);
            var narrow = await Assert.ThrowsAsync<PostgresException>(async () =>
                await bindings.Query(NarrowTotals(), 20, 1024).ReadAsync());
            Assert.Equal(PostgresErrorCodes.NumericValueOutOfRange, narrow.SqlState);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
