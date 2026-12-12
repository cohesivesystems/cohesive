using Cohesive.Adapters.Postgres;
using Cohesive.Authoring;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresReadConventionTests
{
    sealed record SiteMeter(string MeterId, string Site, int Reading);
    sealed record SiteRule(string Site, string MeterId, int Maximum);
    sealed record Match(string Id, int Reading);

    static readonly PostgresRelationQueryColumnOptions Ordinal =
        new(textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));

    static PostgresReadTableBuilder<SiteMeter> Meter() => new(new ClrAuthoringContext().Shape<SiteMeter>());

    [Fact]
    public void ScalarKeyAndColumnCanBeDeclaredInEitherOrder()
    {
        var rows = new[]
        {
            Meter().Identity(m => m.MeterId).Column(m => m.MeterId, Ordinal, "code"),
            Meter().Column(m => m.MeterId, Ordinal).Identity(m => m.MeterId, column: "code"),
            Meter().Identity(m => m.MeterId, Ordinal).Column(m => m.MeterId, column: "code")
        };
        foreach (var row in rows)
        {
            var mapping = row.Build("meter", "public");
            Assert.Equal(new PostgresReadColumn("code", Ordinal), mapping.Columns[mapping.Key.Single()]);
        }
    }

    [Fact]
    public void ConflictsAndDuplicatesFailDuringRegistration()
    {
        Assert.Throws<ArgumentException>(() => Meter().Identity(m => m.MeterId, column: "a")
            .Column(m => m.MeterId, column: "b").Build("meter", "public"));
        Assert.Throws<ArgumentException>(() => Meter().Column(m => m.MeterId, new())
            .Identity(m => m.MeterId, Ordinal).Build("meter", "public"));
        Assert.Throws<ArgumentException>(() => Meter().Column(m => m.Site).Column(m => m.Site));
        Assert.Throws<ArgumentException>(() => Meter().Identity(m => m.Site).Identity(m => m.MeterId));
    }

    [Fact]
    public void DefaultsAreLocalTextOnlyAndRespectOverrides()
    {
        var tables = new PostgresReadTables("other");
        tables.Table<SiteMeter>().Identity(m => m.MeterId).Column(m => m.Site, new(), column: "location");
        var explicitText = new PostgresRelationQueryColumnOptions(textSemantics: new("POSIX", PostgresRelationQueryTextEqualitySemantics.Ordinal));
        tables.Table<SiteRule>("limits", "shared").Identity(r => new { r.Site, r.MeterId })
            .Column(r => r.Site, explicitText, "location");
        tables.UseOrdinalTextEquality();
        var rows = tables.Build().Values;
        var meters = rows.Single(m => m.Name == "site_meter");
        Assert.Equal("other", meters.Schema);
        Assert.Equal(2, meters.Columns.Count);
        Assert.All(meters.Columns.Values, c => Assert.Equal(Ordinal, c.Options));
        Assert.Equal("location", meters.Columns[FieldPath.FromField("Site")].Name);
        var rules = rows.Single(m => m.Name == "limits");
        Assert.Equal("shared", rules.Schema);
        Assert.Equal(explicitText, rules.Columns[rules.Key[0]].Options);
        Assert.Equal(Ordinal, rules.Columns[rules.Key[1]].Options);
        Assert.Null(Meter().Identity(m => m.MeterId).Build("meter", "public").Columns.Single().Value.Options);
    }

    [Fact]
    public void FailedGroupDoesNotPublishPartialMappings()
    {
        var bindings = PostgresPersistenceBindings.Define(new("test"), db =>
        {
            Assert.Throws<ArgumentException>(() => db.ReadTables(t =>
            {
                t.Table<SiteMeter>().Identity(m => m.MeterId);
                t.Table<SiteRule>();
            }));
            db.ReadTable<SiteMeter>("meters", t => t.Identity(m => m.MeterId));
        });
        Assert.Throws<InvalidOperationException>(() => bindings.ReadTables(_ => { }));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ScopedDefaultsCompileAndReadExternalTables()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "meters_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.site_meter(code text PRIMARY KEY, site text NOT NULL, reading int NOT NULL);
            CREATE TABLE {schema}.site_rule(site text, meter_id text, maximum int NOT NULL, PRIMARY KEY(site, meter_id));
            INSERT INTO {schema}.site_meter VALUES ('A','X',3),('a','X',2);
            INSERT INTO {schema}.site_rule VALUES ('X','A',4),('Y','a',5);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var q = RelationQuery.Expression();
            var query = q.Source<SiteMeter>().Join(q.Source<SiteRule>(),
                    (m,r) => m.Site == r.Site && m.MeterId == r.MeterId)
                .Select((m,r) => new Match(m.MeterId, m.Reading))
                .BuildArrayQuery(new("matches"), new("Matches"));
            var bindings = PostgresPersistenceBindings.Define(new("test"), db => db.ReadTables(t =>
            {
                t.UseOrdinalTextEquality();
                t.Table<SiteMeter>().Identity(m => m.MeterId).Column(m => m.MeterId, column: "code");
                t.Table<SiteRule>().Identity(r => new { r.Site, r.MeterId });
            }, schema));
            var rows = await bindings.Bind(db, "test").Query(query, 20, 1024).ReadAsync();
            Assert.Equal(new Match("A", 3), Assert.Single(rows));
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
