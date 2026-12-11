using System.Text.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

var query = RelationQuery.Expression();
var site = query.Parameter<int>("site");
var meters = query.Source<Meter>().Where(m => m.Site == site.Value);
var totals = meters.Join(query.Source<Reading>(), (m, r) => m.Id == r.MeterId)
    .Select((m, r) => new { MeterId = m.Id, r.Units })
    .GroupBy(r => r.MeterId)
    .Select(g => new Total(g.Key, g.Sum(r => r.Units)))
    .BuildArrayQuery(new("meter/totals"), new("MeterTotals"), site);

var tables = PostgresPersistenceBindings.Define(new("telemetry"), db =>
{
    db.ReadTable<Meter>("meter", t => t.Identity(m => m.Id));
    // A nonnegative int32 key bounds row count. Each reading holds at most nine digits.
    var units = new PostgresRelationQueryColumnOptions(
        numericDomain: new(9, 0, "numeric(9,0)", "reading.units"),
        decimalAggregates: new(PostgresRelationQueryDecimalAggregateGuarantee.SumIntermediateRange,
            "at most 2^31 rows of nine digits", "reading.id and reading.units"));
    db.ReadTable<Reading>("reading", t => t.Identity(r => r.Id).Column(r => r.Units, units));
});

await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("METER_DATABASE")
    ?? throw new InvalidOperationException("Set METER_DATABASE to the writer's database connection string."));
var reader = tables.Bind(database, authority: "telemetry").Query(totals, maximumRows: 100, maximumBytes: 65536);
var rows = await reader.ReadAsync(int.Parse(args.Single()));
Console.WriteLine(JsonSerializer.Serialize(rows.OrderBy(r => r.MeterId)));

record Meter(int Id, int Site);
record Reading(int Id, int MeterId, decimal Units);
record Total(int MeterId, decimal Units);
