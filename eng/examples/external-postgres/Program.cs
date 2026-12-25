using System.Text.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

#region GroupBy
var query = RelationQuery.Expression();
var site = query.Parameter<int>("site");
var meters = query.Source<Meter>().Where(m => m.Site == site.Value);
// A meter qualifies when every reported channel has a rule covering its total.
var channelTotals = meters.Join(query.Source<Reading>(), (m, r) => m.Id == r.MeterId)
    .Select((m, r) => new { MeterId = m.Id, m.Site, r.Channel, r.Units })
    .GroupBy(r => new { r.MeterId, r.Site, r.Channel })
    .Select(g => new ChannelTotal(g.Key.MeterId, g.Key.Site, g.Key.Channel, g.Sum(r => r.Units)));

// Both key parts must match. Readings are nonnegative, so -1 rejects even zero units.
var qualified = channelTotals.LeftJoin(query.Source<ChannelRule>(),
        (t, rule) => t.Site == rule.Site && t.Channel == rule.Channel)
    .Select((t, rule) => new ChannelCheck(t.MeterId, t.Units <= (rule == null ? -1m : rule.Maximum)))
    .GroupBy(c => c.MeterId)
    .Where(g => g.All(c => c.Covered))
    .Select(g => new QualifiedMeter(g.Key))
    .BuildArrayQuery(new("meter/qualified"), new("QualifiedMeters"), site);
#endregion GroupBy

#region ReadTable
var tables = PostgresPersistenceBindings.Define(new("telemetry"), db =>
{
    db.ReadTable<Meter>("meter", t => t.Identity(m => m.Id));
    // A nonnegative int32 key bounds row count. Each reading holds at most nine digits.
    var units = new PostgresRelationQueryColumnOptions(
        numericDomain: new(9, 0, "numeric(9,0)", "reading.units"),
        decimalAggregates: new(PostgresRelationQueryDecimalAggregateGuarantee.SumIntermediateRange,
            "at most 2^31 rows of nine digits", "reading.id and reading.units"));
    var channel = new PostgresRelationQueryColumnOptions(
        textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));
    db.ReadTable<Reading>("reading", t => t.Identity(r => r.Id)
        .Column(r => r.Channel, channel).Column(r => r.Units, units));
    db.ReadTable<ChannelRule>("channel_rule", t => t.Identity(r => new { r.Site, r.Channel })
        .Column(r => r.Channel, channel)
        .Column(r => r.Maximum, new(numericDomain: new(9, 0, "numeric(9,0)", "channel_rule.maximum"))));
});
#endregion ReadTable

#region ReadAsync
await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("METER_DATABASE")
    ?? throw new InvalidOperationException("Set METER_DATABASE to the writer's database connection string."));
var reader = tables.Bind(database, authority: "telemetry").Query(qualified, maximumRows: 100, maximumBytes: 65536);
var rows = await reader.ReadAsync(int.Parse(args.Single()));
Console.WriteLine(JsonSerializer.Serialize(rows.OrderBy(r => r.MeterId)));
#endregion ReadAsync

record Meter(int Id, int Site);
record Reading(int Id, int MeterId, string Channel, decimal Units);
record ChannelRule(int Site, string Channel, decimal Maximum);
record ChannelTotal(int MeterId, int Site, string Channel, decimal Units);
record ChannelCheck(int MeterId, bool Covered);
record QualifiedMeter(int MeterId);
